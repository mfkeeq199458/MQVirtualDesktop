using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace MQVirtualDesktop;

/// <summary>管理区域分配、作业对象与关闭。调度器和生命周期共用 Gate，禁止停止期间新建区域。</summary>
static partial class Layers
{
    public static Rectangle Display { get; private set; } = Measure();
    public static Rectangle Work { get; private set; } = WorkingArea();
    static List<Rectangle> Slots = LayOutTiles(Display, Work);
    public static bool Rotation { get; private set; }
    static bool resizing;
    internal static bool DesktopControl { get; private set; }
    internal static T StartAllowed<T>(bool auto, Func<T> start)
    {
        lock (Gate)
        {
            if (auto && !DesktopControl) Idle();
            else if (!auto && !DesktopControl) throw new InvalidOperationException(L.Get("Unavailable"));
            if (resizing || _ending || InputDesktopName() != "Default") throw new InvalidOperationException(L.Get("Unavailable"));
            return start();
        }
    }
    internal static void SetDesktopControl(bool enabled)
    {
        lock (Gate)
        {
            if (enabled)
            {
                Idle();
                if (resizing || SessionLink.CleanupOnly || InputDesktopName() != "Default")
                    throw new InvalidOperationException(L.Get("Unavailable"));
            }
            DesktopControl = enabled;
        }
    }
    static int resizeRevision;
    static (Rectangle Display, Rectangle Work, uint Dpi)? sample;
    static uint configuredDpi = Dpi;
    public static int LayoutVersion { get; private set; }
    public static bool Resizing { get { lock (Gate) return resizing; } }

    [DllImport("user32.dll")] static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] static extern uint GetDpiForSystem();
    [DllImport("user32.dll")] static extern bool SystemParametersInfo(uint action, uint param, out RECT rect, uint flags);
    [StructLayout(LayoutKind.Sequential)] struct RECT { public int l, t, r, b; }
    public static uint Dpi => GetDpiForSystem();
    static Rectangle Measure() => new(0, 0, GetSystemMetrics(0), GetSystemMetrics(1));
    static Rectangle WorkingArea()
    {
        if (!SystemParametersInfo(48, 0, out var work, 0)) throw new InvalidOperationException(L.Get("DisplayChanged"));
        return Rectangle.FromLTRB(work.l, work.t, work.r, work.b);
    }
    public static void VerifyDisplay()
    {
        lock (Gate)
        {
            if (resizing || _ending || SessionLink.CleanupOnly || (Display, Work, configuredDpi) == ReadGeometry()) return;
            if (All.Count == 0 && VirtualWorkspace.PendingCount != 0) return;
            if (All.Count != 0 || _busy || Waiting.Count != 0)
                throw new InvalidOperationException(L.Get("DisplayChanged"));
            // 系统在调整期限外自行改变了空闲桌面。保留连接，只允许重新测量。
            sample = null;
            resizing = true;
        }
    }

    static void Idle()
    {
        if (DesktopControl) throw new InvalidOperationException(L.Get("ControlBusy"));
        if (VirtualWorkspace.PendingCount != 0) throw new InvalidOperationException(L.Get("PendingDesktops"));
        if (_ending || All.Count != 0 || _busy || Waiting.Count != 0)
            throw new InvalidOperationException(L.Get("LayoutBusy"));
    }

    static (Rectangle Display, Rectangle Work, uint Dpi) ReadGeometry() => (Measure(), WorkingArea(), Dpi);

    // 仅供本机管理器。与任务分配共用锁，保证复制像素时没有任务进入。
    internal static Bitmap CaptureIdleDesktop()
    {
        lock (Gate)
        {
            Idle();
            if (resizing || Display != Measure() || InputDesktopName() != "Default")
                throw new InvalidOperationException(L.Get("DisplayChanged"));
            var frame = new Bitmap(Display.Width, Display.Height, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
            try
            {
                using var graphics = Graphics.FromImage(frame);
                graphics.CopyFromScreen(Display.Location, Point.Empty, Display.Size);
                return frame;
            }
            catch { frame.Dispose(); throw; }
        }
    }

    public static void BeginResize(int revision, bool measureOnly = false)
    {
        lock (Gate)
        {
            Idle();
            if (adaptiveChange != null || revision <= resizeRevision || measureOnly && !resizing) throw new InvalidOperationException(L.Get("DisplayChanged"));
            resizeRevision = revision;
            sample = null;
            resizing = true;
        }
    }

    public static void SampleResize(int revision)
    {
        lock (Gate)
        {
            Idle();
            if (!resizing || revision != resizeRevision) throw new InvalidOperationException(L.Get("DisplayChanged"));
            sample = ReadGeometry();
        }
    }

    public static void FinishResize(int revision)
    {
        lock (Gate)
        {
            Idle();
            if (!resizing || revision != resizeRevision || sample is not { } measured || measured != ReadGeometry())
                throw new InvalidOperationException(L.Get("DisplayChanged"));
            bool unchanged = measured.Display == Display;
            var single = Canvas.For("single");
            Configure(!Common.State.Adaptive && (unchanged ? Exclusive : !Rotation && measured.Display.Size == new Size(single.Width, single.Height)),
                Rotation, measured);
            sample = null;
            resizing = false;
        }
    }

    public static bool Exclusive { get; private set; }
    public static int Capacity { get { lock (Gate) return Common.State.Adaptive ? 4 : Slots.Count; } }

    internal static (Rectangle Screen, Rectangle Work, uint Dpi, int Capacity, int Parallel, bool Exclusive, bool Rotation, bool Resizing) Layout()
    {
        lock (Gate) return (Display, Work, configuredDpi, Common.State.Adaptive ? 4 : Slots.Count,
            Common.State.Adaptive ? 4 : Exclusive || Rotation ? LayOutTiles(Display, Work).Count : Slots.Count, Exclusive, Rotation, resizing);
    }

    public static void SetLayout(bool exclusive, bool rotation = false)
    {
        lock (Gate)
        {
            Idle();
            if (Common.State.Adaptive && (exclusive || rotation && !baseScreen.IsEmpty && Display.Size != baseScreen)) throw new InvalidOperationException(L.Get("ScaleBusy"));
            if (resizing || rotation && exclusive) throw new InvalidOperationException(L.Get("LayoutBusy"));
            Configure(exclusive, rotation, ReadGeometry());
        }
    }

    static void Configure(bool exclusive, bool rotation, (Rectangle Display, Rectangle Work, uint Dpi) measured)
    {
        if (rotation && !VirtualWorkspace.Supported) throw new InvalidOperationException(L.Get("RotationUnsupported"));
        var (display, work, dpi) = measured;
        if (dpi == 0 || display.Width <= 0 || display.Height <= 0 || work.Width <= 0 || work.Height <= 0 ||
            !display.Contains(work)) throw new InvalidOperationException(L.Get("DisplayChanged"));
        Display = display;
        Work = work;
        configuredDpi = dpi;
        Exclusive = exclusive;
        Rotation = rotation;
        if (Common.State.Adaptive)
        {
            if (baseScreen.IsEmpty || resizing && All.Count == 0 && adaptiveChange == null)
            {
                baseScreen = display.Size;
                baseWork = work;
            }
            Slots = rotation ? Enumerable.Repeat(work, 4).ToList() : AdaptiveTiles(baseScreen, baseWork, display, work);
        }
        else Slots = exclusive ? [work] : rotation ? Enumerable.Repeat(work, 4).ToList() : LayOutTiles(display, work);
        LayoutVersion++;
    }

    internal static List<Rectangle> LayOutTiles(Rectangle screen, Rectangle work)
    {
        int w = Common.TileWidth, h = Common.TileHeight, gap = Common.TileGap;
        var columns = (screen.Width - gap) / (w + gap);
        var rows = (screen.Height - Common.TaskbarAllowance - gap) / (h + gap);
        if (columns < 1 || rows < 1) return [work];
        var tiles = new List<Rectangle>();
        for (var row = 0; row < rows; row++)
            for (var column = 0; column < columns; column++)
                tiles.Add(new Rectangle(screen.X + gap + column * (w + gap), screen.Y + gap + row * (h + gap), w, h));
        var usable = tiles.Where(t => work.Contains(t)).Take(Common.TileColumns * Common.TileRows).ToList();
        return usable.Count > 0 ? usable : [work];
    }

    // 窗口事件线程查询此表时不能等待调度锁。
    public static readonly ConcurrentDictionary<string, (Rectangle Tile, IntPtr Job)> Tiles = new();

    static readonly object Gate = new();
    static readonly Dictionary<string, Layer> All = [];
    static Layer? _active;

    static bool _ending;
    public static void BeginEnd()
    {
        lock (Gate)
        {
            if (DesktopControl) throw new InvalidOperationException(L.Get("ControlBusy"));
            if (_ending || resizing || _busy || Waiting.Count != 0 || All.Count != 0) throw new InvalidOperationException(L.Get("LogoffBlocked"));
            _ending = true;
        }
    }
    public static void CancelEnd() { lock (Gate) _ending = false; }

    internal static Layer Allocate()
    {
        lock (Gate)
        {
            if (DesktopControl) throw new InvalidOperationException(L.Get("ControlBusy"));
            if (_ending) throw new InvalidOperationException(L.Get("Stopping"));
            if (VirtualWorkspace.PendingCount != 0) throw new InvalidOperationException(L.Get("PendingDesktops"));
            VerifyDisplay();
            if (resizing) throw new InvalidOperationException(L.Get("DisplayChanged"));
            if (All.Count >= Slots.Count) throw new InvalidOperationException(L.Format("AllBusy", Slots.Count));
            var slot = Enumerable.Range(0, Slots.Count).First(n => All.Values.All(l => l.Slot != n));
            var layer = new Layer(slot, Slots[slot]);
            Tiles[layer.Key] = (layer.Tile, layer.Job);
            All.Add(layer.Key, layer);
            return layer;
        }
    }

    public static JsonArray List()
    {
        lock (Gate) return new JsonArray(All.Keys.Select(k => (JsonNode)k).ToArray());
    }

    // 不等待输入权或窗口枚举。与 All.Remove 同锁，不能对已回收的作业句柄执行终止。
    public static void TerminateNow(Layer layer)
    {
        bool Terminate()
        {
            lock (Gate)
            {
                if (!All.TryGetValue(layer.Key, out var current) || current != layer || !TerminateJobObject(layer.Job, 0))
                    throw new InvalidOperationException(L.Get("CloseFailed"));
                return true;
            }
        }
        LayerClipboard.EndOwner(layer, SessionLink.Connection, Terminate, immediate: true);
    }

    public static void Release(Layer layer, Action? guard = null, Action? recheck = null)
    {
        int generation = SessionLink.Connection;
        var key = layer.Key;
        bool used = layer.ProcessCreated;
        bool lease = used || layer.DesktopId != Guid.Empty;
        if (lease) Enter(key, ignoreHold: true, guard: guard);
        try
        {
            guard?.Invoke();
            recheck?.Invoke();
            bool Terminate()
            {
                lock (Gate)
                {
                    if (!All.TryGetValue(key, out var current) || current != layer) return false;
                    guard?.Invoke();
                    if (used && !TerminateJobObject(layer.Job, 0))
                        throw new InvalidOperationException(L.Get("CloseFailed"));
                    return true;
                }
            }
            bool terminated = used && _active == layer ? LayerClipboard.EndOwner(layer, generation, Terminate) : Terminate();
            if (!terminated) return;
            if (used && !SpinWait.SpinUntil(() => layer.ActiveProcesses == 0, 3000))
                throw new InvalidOperationException(L.Get("CloseFailed"));
            ReleaseResources(layer, generation, lease);
        }
        finally { if (lease) Exit(null); }
    }

    // 正常完成独立于强制结束。排队期间可能换代，拿到输入权后再查空作业；查询失败同样拒绝释放。
    internal static void ReleaseEmpty(Layer layer, Action guard)
    {
        int generation = SessionLink.Connection;
        Enter(layer.Key, guard: guard);
        try
        {
            lock (Gate)
            {
                guard();
                if (All.GetValueOrDefault(layer.Key) != layer || layer.ActiveProcesses != 0)
                    throw new InvalidOperationException(L.Get("CloseFailed"));
            }
            ReleaseResources(layer, generation, true);
        }
        finally { Exit(null); }
    }

    static void ReleaseResources(Layer layer, int generation, bool lease)
    {
        if (lease)
        {
            layer.Run(() =>
            {
                LayerClipboard.Release(ref _active, layer, generation);
                if (layer.DesktopId != Guid.Empty) VirtualWorkspace.Release(layer, generation);
                return true;
            });
        }
        lock (Gate)
        {
            var key = layer.Key;
            All.Remove(key);
            if (_holder == key) _holder = null;
            if (_released == key) _released = null;
            Tiles.TryRemove(key, out _);
        }
        layer.Dispose();
    }

    [DllImport("kernel32.dll")] static extern bool TerminateJobObject(IntPtr job, uint exitCode);
}
