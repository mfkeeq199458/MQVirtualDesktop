using System.Text.Json.Nodes;

namespace MQVirtualDesktop;

static partial class Layers
{
    static Size baseScreen;
    static Rectangle baseWork;
    static long nextShrink;
    static Change? adaptiveChange;
    sealed record Change(int Revision, Size Target, long Until, Dictionary<nint, (string Key, Guid Instance)> Windows)
    {
        public TaskCompletionSource<bool> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Sent, Expired;
        public long SampleAt;
    }

    internal static Size TargetSize(Size basis, int count)
    {
        if (count is < 0 or > 4 || !DesktopOptions.Valid(basis.Width, basis.Height))
            throw new InvalidOperationException(L.Get("ScaleFailed"));
        var size = new Size(basis.Width * (count > 1 ? 2 : 1), basis.Height * (count > 2 ? 2 : 1));
        return DesktopOptions.Valid(size.Width, size.Height) ? size : throw new InvalidOperationException(L.Get("ScaleFailed"));
    }

    // 每格保留初始任务栏边距。扩展后左上区域和已分配窗口不随总尺寸移动。
    internal static List<Rectangle> AdaptiveTiles(Size basis, Rectangle first, Rectangle screen, Rectangle work)
    {
        if (basis.Width <= 0 || basis.Height <= 0 || first.Width <= 0 || first.Height <= 0 ||
            !new Rectangle(Point.Empty, basis).Contains(first) || !screen.Contains(work) ||
            screen.Size != basis && screen.Size != new Size(basis.Width * 2, basis.Height) &&
            screen.Size != new Size(basis.Width * 2, basis.Height * 2))
            throw new InvalidOperationException(L.Get("ScaleFailed"));
        var tiles = new List<Rectangle>();
        for (int y = 0; y < screen.Height; y += basis.Height)
        for (int x = 0; x < screen.Width; x += basis.Width)
        {
            var tile = first;
            tile.Offset(x, y);
            if (!work.Contains(tile)) throw new InvalidOperationException(L.Get("ScaleFailed"));
            tiles.Add(tile);
        }
        return tiles;
    }

    internal static bool Scaling { get { lock (Gate) return adaptiveChange != null; } }

    internal static bool NeedsGrowth
    {
        get { lock (Gate) return Common.State.Adaptive && !Rotation && All.Count == Slots.Count && All.Count < 4; }
    }

    static Dictionary<nint, (string Key, Guid Instance)> Windows()
    {
        var windows = new Dictionary<nint, (string Key, Guid Instance)>();
        foreach (var layer in All.Values)
        {
            if (!Containment.WithinBounds(layer)) throw new InvalidOperationException(L.Get("ScaleFailed"));
            foreach (var h in DesktopWindows.AppWindows(layer, true)) windows.Add(h, (layer.Key, Containment.Instance(h)));
        }
        return windows;
    }

    // Router 已停止接纳新操作，现有输入、预览和人工接管都已退出。
    internal static Task<bool> BeginAdaptive(bool shrink)
    {
        lock (Gate)
        {
            if (!Common.State.Adaptive || Rotation || DesktopControl || resizing || _ending || _busy ||
                Waiting.Count != 0 || VirtualWorkspace.PendingCount != 0 || SessionLink.CleanupOnly ||
                (shrink ? All.Count != 0 || Slots.Count <= 1 : !NeedsGrowth) ||
                (Display, Work, configuredDpi) != ReadGeometry())
                throw new InvalidOperationException(L.Get("ScaleBusy"));
            var target = TargetSize(baseScreen, shrink ? 0 : All.Count + 1);
            var change = new Change(checked(++resizeRevision), target, Environment.TickCount64 + 10000, Windows());
            adaptiveChange = change;
            sample = null;
            resizing = true;
            LayoutVersion++;
            foreach (var layer in All.Values)
            {
                layer.Frames.Clear();
                layer.Observations.Clear();
            }
            return change.Done.Task;
        }
    }

    internal static void OfferChange(JsonObject reply, bool hostIdle = true, long? tick = null)
    {
        lock (Gate)
        {
            if (!Common.State.Adaptive || Rotation || SessionLink.CleanupOnly) return;
            if (!resizing && !DesktopControl && All.Count == 0 && Slots.Count > 1 && Environment.TickCount64 >= nextShrink)
            {
                nextShrink = Environment.TickCount64 + 5000;
                if (SessionShutdown.ClearForShrink())
                {
                    try { _ = BeginAdaptive(true); }
                    catch (InvalidOperationException) { return; }
                }
            }
            if (adaptiveChange is not { } change) return;
            long now = tick ?? Environment.TickCount64;
            if (change.Expired || now >= change.Until)
            {
                change.Done.TrySetResult(false);
                if (!change.Sent)
                {
                    adaptiveChange = null;
                    resizing = false;
                    return;
                }
                // 不重发尺寸指令。仅在宿主已结束调整后，以两个独立心跳确认原尺寸或目标尺寸。
                if (!change.Expired || !hostIdle) sample = null;
                change.Expired = true;
                if (!hostIdle || InputDesktopName() != "Default") return;
                var current = ReadGeometry();
                if (sample != current)
                {
                    sample = current;
                    change.SampleAt = now;
                }
                else if (now - change.SampleAt >= 200)
                    CompleteAdaptive(change, current, current.Display.Size == Display.Size);
                return;
            }
            if (change.Sent) return;
            change.Sent = true;
            reply["scaleRevision"] = change.Revision;
            reply["scaleWidth"] = change.Target.Width;
            reply["scaleHeight"] = change.Target.Height;
        }
    }

    internal static bool MatchesScale(Size expected, Rectangle screen, Rectangle work, uint dpi,
        (Rectangle Display, Rectangle Work, uint Dpi)? first, uint originalDpi) =>
        first == (screen, work, dpi) && dpi == originalDpi && screen.Size == expected;

    internal static bool CheckAdaptive(int revision, bool finish, bool rollback)
    {
        lock (Gate)
        {
            if (!resizing || adaptiveChange is not { } change || change.Revision != revision || change.Expired ||
                Environment.TickCount64 >= change.Until || InputDesktopName() != "Default")
                throw new InvalidOperationException(L.Get("DisplayChanged"));
            var measured = ReadGeometry();
            if (!finish) { sample = measured; return true; }
            return CompleteAdaptive(change, measured, rollback);
        }
    }

    static bool CompleteAdaptive(Change change, (Rectangle Display, Rectangle Work, uint Dpi) measured, bool rollback)
    {
        try
        {
            if (!MatchesScale(rollback ? Display.Size : change.Target, measured.Display, measured.Work,
                measured.Dpi, sample, configuredDpi)) return false;
            var tiles = AdaptiveTiles(baseScreen, baseWork, measured.Display, measured.Work);
            var windows = Windows();
            if (All.Values.Any(l => l.Slot >= tiles.Count || tiles[l.Slot] != l.Tile) ||
                change.Windows.Any(p => !windows.TryGetValue(p.Key, out var id) || id != p.Value)) return false;
        }
        catch (InvalidOperationException) { return false; }
        Configure(false, false, measured);
        sample = null;
        adaptiveChange = null;
        resizing = false;
        change.Done.TrySetResult(!rollback);
        return true;
    }
}
