using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using static MQVirtualDesktop.DesktopWindows;

namespace MQVirtualDesktop;

sealed class AreaConflictException() : InvalidOperationException(L.Get("OutsideArea"));

/// <summary>仅约束所属作业内的窗口。</summary>
static class Containment
{
    static readonly ConcurrentDictionary<IntPtr, (long Since, int Moves)> Moves = new();
    static WinEventProc? _callback;
    static readonly ConcurrentDictionary<nint, Guid> Instances = new();
    public static Guid Instance(nint window) => Instances.GetOrAdd(window, _ => Guid.NewGuid());

    public static bool Start()
    {
        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        new Thread(() => Loop(ready)) { IsBackground = true, Name = "containment" }.Start();
        return ready.Task.Wait(5000) && ready.Task.Result;
    }

    // 只查窗口自身会漏掉跨任务的所有者。约束移动时也不能触碰这种弹窗。
    public static bool InAnyJob(IntPtr window, out string? key)
    {
        if (!ProcessJob(window, out key)) return false;
        return SameOwners(window, key!);
    }

    internal static bool SameOwners(nint window, string key)
    {
        // GW_OWNER 只沿顶层所有者链回溯。过深或成环时拒绝整个窗口。
        for (int depth = 0; depth < 32; depth++)
        {
            var owner = GetWindow(window, 4);
            if (owner == 0) return true;
            if (owner == window || !ProcessJob(owner, out var other) || other != key) return false;
            window = owner;
        }
        return false;
    }

    static bool ProcessJob(IntPtr window, out string? key)
    {
        key = null;
        if (GetWindowThreadProcessId(window, out var pid) == 0 || pid <= 0) return false;
        var process = OpenProcess(0x1000, false, (uint)pid); // PROCESS_QUERY_LIMITED_INFORMATION
        if (process == IntPtr.Zero) return false;
        try
        {
            foreach (var (k, entry) in Layers.Tiles)
                if (IsProcessInJob(process, entry.Job, out var inJob) && inJob) { key = k; return true; }
        }
        finally { CloseHandle(process); }
        return false;
    }

    // 管理器区分启动 PID 和当前可见窗口的 PID。仅返回本次核实的区域，不读取窗口标题。
    public static Dictionary<string, SortedSet<uint>>? WindowOwners()
    {
        var owners = new Dictionary<string, SortedSet<uint>>();
        bool ok = EnumWindows((window, _) =>
        {
            try
            {
                if (!IsWindowVisible(window) || IsIconic(window) || !InAnyJob(window, out var key) ||
                    key == null || !Layers.Tiles.TryGetValue(key, out var entry) ||
                    !VisibleIn(window, entry.Tile)) return true;
                if (GetWindowThreadProcessId(window, out var pid) == 0 || pid <= 0 ||
                    !InAnyJob(window, out var current) || key != current) return false;
                if (!owners.TryGetValue(key, out var pids)) owners[key] = pids = [];
                pids.Add((uint)pid);
                return true;
            }
            catch { return false; }
        }, 0);
        return ok ? owners : null;
    }

    // 在接收下一条操作前核实约束是否已生效，防止越界窗口继续接收输入。
    public static bool WithinBounds(Layer layer) => EnumWindows((window, _) =>
    {
        try
        {
            if (!IsWindowVisible(window) || IsIconic(window) || !ProcessJob(window, out var key) || key != layer.Key)
                return true;
            if (!SameOwners(window, layer.Key)) return false;
            var frame = FrameOf(window);
            return frame.Width <= 0 || frame.Height <= 0 || layer.Tile.Contains(frame);
        }
        catch { return false; }
    }, 0);

    static void Loop(TaskCompletionSource<bool> ready)
    {
        _callback = OnEvent;
        const uint outOfContext = 0x0000, skipOwnProcess = 0x0002;
        foreach (var id in new[] { EventShow, EventLocationChange, EventMinimizeStart, EventDestroy })
            if (SetWinEventHook(id, id, IntPtr.Zero, _callback, 0, 0, outOfContext | skipOwnProcess) == 0)
            { ready.SetResult(false); return; }
        ready.SetResult(true);
        while (GetMessage(out var message, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(ref message);
            DispatchMessage(ref message);
        }
    }

    const uint EventShow = 0x8002, EventLocationChange = 0x800B, EventMinimizeStart = 0x0016, EventDestroy = 0x8001;

    static void OnEvent(IntPtr hook, uint eventType, IntPtr window, int objectId, int childId, uint thread, uint time)
    {
        if (objectId != 0 || childId != 0 || window == IntPtr.Zero) return;
        // 窗口销毁后清掉旧实例，防止句柄复用。
        if (eventType == EventDestroy)
        {
            Instances.TryRemove(window, out _);
            Moves.TryRemove(window, out _);
            return;
        }
        if (!Layers.Rotation) try { Check(window, eventType); } catch { }
    }

    static void Check(IntPtr window, uint eventType)
    {
        if (GetAncestor(window, 2) != window || !IsWindowVisible(window)) return;
        var cls = ClassOf(window);
        if (cls is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "Progman" or "WorkerW" or "tooltips_class32" or "#32768"
            or "NotifyIconOverflowWindow" or "TopLevelWindowForOverflowXamlIsland" or "Windows.UI.Core.CoreWindow" or "XamlExplorerHostIslandWindow"
            or "ForegroundStaging" or "MultitaskingViewFrame" or "TaskListThumbnailWnd" or "Xaml_WindowedPopupClass") return;
        var style = GetWindowLongPtr(window, -16).ToInt64();
        var ex = GetWindowLongPtr(window, -20).ToInt64();
        var captioned = (style & 0x00C00000) == 0x00C00000;
        var owned = GetWindow(window, 4) != IntPtr.Zero;
        if ((ex & 0x08000000) != 0) return; // 忽略不接收焦点的覆盖层
        if (!captioned && owned && cls != "#32770") return;     // 菜单和下拉框跟随所属窗口
        if (!captioned && (ex & 0x80) != 0) return; // 无标题工具窗口
        if (!InAnyJob(window, out var key) || key == null || !Layers.Tiles.TryGetValue(key, out var entry)) return;

        // 区域内没有独立任务栏，最小化后还原到本区。
        if (eventType == EventMinimizeStart || IsIconic(window)) { ShowWindowAsync(window, 4); return; }
        Contain(window, ContentArea(entry.Tile, cls, Layers.Dpi));
    }

    // Office 在主窗口外另建四条可见边框。给边框留出空间，仍逐窗核对作业、所有者和实际区域。
    internal static Rectangle ContentArea(Rectangle tile, string kind, uint dpi)
    {
        if (kind is not ("OpusApp" or "XLMAIN")) return tile;
        int margin = (int)Math.Ceiling(10 * (double)dpi / 96);
        return Math.Min(tile.Width, tile.Height) <= 2 * margin ? tile : Rectangle.Inflate(tile, -margin, -margin);
    }

    internal static bool Decoration(nint h) => ClassOf(h) == "MSO_BORDEREFFECT_WINDOW_CLASS" &&
        (GetWindowLongPtr(h, -20).ToInt64() & 0x80080) == 0x80080;

    /// <summary>移动窗口并按需缩小，最大化只铺满本区。</summary>
    static void Contain(IntPtr window, Rectangle tile)
    {
        var frame = FrameOf(window);
        if (frame.Width <= 0 || frame.Height <= 0 || !IsZoomed(window) && tile.Contains(frame)) return;

        // 限制反复复位的窗口，避免无限移动。
        var now = Environment.TickCount64;
        var record = Moves.AddOrUpdate(window, _ => (now, 1), (_, r) => now - r.Since > 10_000 ? (now, 1) : (r.Since, r.Moves + 1));
        if (record.Moves > 20) return;

        // 外框包含 DWM 可见边缘外的透明边框。
        if (!GetWindowRect(window, out var outer)) return;
        int left = frame.Left - outer.Left, top = frame.Top - outer.Top, right = outer.Right - frame.Right, bottom = outer.Bottom - frame.Bottom;

        if (IsZoomed(window))
        {
            // 将区域设为普通窗口位置，还原时不得抢走其他区域的焦点。
            var placement = new WINDOWPLACEMENT { length = Marshal.SizeOf<WINDOWPLACEMENT>() };
            if (!GetWindowPlacement(window, ref placement)) return;
            placement.flags = 0;
            placement.showCmd = 4; // SW_SHOWNOACTIVATE
            placement.rcNormalPosition = new RECT { Left = tile.Left - left, Top = tile.Top - top, Right = tile.Right + right, Bottom = tile.Bottom + bottom };
            SetWindowPlacement(window, ref placement);
            return;
        }

        // 将程序指定的屏幕位置解释为区域内坐标，超出时收回到最近的边缘。
        var target = new Rectangle(frame.X + tile.X, frame.Y + tile.Y, frame.Width, frame.Height);
        if (!tile.Contains(target))
        {
            int width = Math.Min(frame.Width, tile.Width), height = Math.Min(frame.Height, tile.Height);
            target = new Rectangle(Math.Clamp(frame.X, tile.Left, tile.Right - width),
                Math.Clamp(frame.Y, tile.Top, tile.Bottom - height), width, height);
        }

        var sameSize = target.Width == frame.Width && target.Height == frame.Height;
        SetWindowPos(window, IntPtr.Zero, target.X - left, target.Y - top, target.Width + left + right, target.Height + top + bottom,
            0x0004 | 0x0010 | (sameSize ? 0x0001u : 0)); // 保持层级和焦点
    }

    delegate void WinEventProc(IntPtr hook, uint eventType, IntPtr window, int objectId, int childId, uint thread, uint time);

    [StructLayout(LayoutKind.Sequential)]
    struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public Point pt; }

    [StructLayout(LayoutKind.Sequential)]
    struct WINDOWPLACEMENT { public int length, flags, showCmd; public Point ptMinPosition, ptMaxPosition; public RECT rcNormalPosition; }

    [DllImport("user32.dll")] static extern bool GetWindowPlacement(IntPtr window, ref WINDOWPLACEMENT placement);
    [DllImport("user32.dll")] static extern bool SetWindowPlacement(IntPtr window, ref WINDOWPLACEMENT placement);

    [DllImport("user32.dll")] static extern IntPtr SetWinEventHook(uint min, uint max, IntPtr module, WinEventProc callback, uint process, uint thread, uint flags);
    [DllImport("user32.dll")] static extern int GetMessage(out MSG message, IntPtr window, uint min, uint max);
    [DllImport("user32.dll")] static extern bool TranslateMessage(ref MSG message);
    [DllImport("user32.dll")] static extern IntPtr DispatchMessage(ref MSG message);
    [DllImport("user32.dll")] static extern bool IsZoomed(IntPtr window);
    [DllImport("user32.dll")] static extern bool ShowWindowAsync(IntPtr window, int command);
    [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] static extern bool IsProcessInJob(IntPtr process, IntPtr job, out bool result);
}
