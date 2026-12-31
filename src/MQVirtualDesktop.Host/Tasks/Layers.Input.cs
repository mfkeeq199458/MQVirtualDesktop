using System.Runtime.InteropServices;
using static MQVirtualDesktop.DesktopWindows;

namespace MQVirtualDesktop;

/// <summary>获得输入权后切换剪贴板与焦点。操作失败也必须释放输入权。</summary>
static partial class Layers
{
    [ThreadStatic] static Layer? visiting;
    static string? takeoverKey;

    // 目标线程丢失时不能把 0 传给 GetGUIThreadInfo，否则会改查当时的前台线程。
    static bool WindowInput(nint window, out GUITHREADINFO info)
    {
        info = new GUITHREADINFO { cbSize = Marshal.SizeOf<GUITHREADINFO>() };
        var id = GetWindowThreadProcessId(window, out _);
        // 控制台报告命令线程，实际键盘队列属于宿主。查询前后都必须是同一个前台控制台。
        if (id != 0 && ClassOf(window) == "ConsoleWindowClass" && GetForegroundWindow() == window)
            return GetGUIThreadInfo(0, ref info) && info.hwndActive == window && info.hwndFocus == window &&
                GetForegroundWindow() == window && id == GetWindowThreadProcessId(window, out _);
        return id != 0 && GetGUIThreadInfo(id, ref info) && id == GetWindowThreadProcessId(window, out _);
    }

    internal static nint FocusOf(nint window) => WindowInput(window, out var info) ? info.hwndFocus : 0;

    static uint ConsoleThread(Layer layer, nint window)
    {
        var target = WindowAccess.Identify(window, layer).Target;
        using var host = System.Diagnostics.Process.GetProcessById(target.ProviderPid);
        foreach (System.Diagnostics.ProcessThread thread in host.Threads)
        {
            var info = new GUITHREADINFO { cbSize = Marshal.SizeOf<GUITHREADINFO>() };
            if (GetGUIThreadInfo((uint)thread.Id, ref info) && info.hwndActive == window && info.hwndFocus == window)
                return (uint)thread.Id;
        }
        throw new InvalidOperationException(L.Get("FocusLost"));
    }

    public static void LockDesktop(string key)
    {
        if (!Rotation) return;
        lock (Gate)
        {
            if (takeoverKey != null || _busy) throw new InvalidOperationException(L.Get("Busy"));
            takeoverKey = key;
        }
    }

    public static void UnlockDesktop(string key)
    {
        lock (Gate)
        {
            if (takeoverKey == key) takeoverKey = null;
            Monitor.PulseAll(Gate);
        }
    }

    static bool SelectDesktop(Layer target, Action guard)
    {
        var start = System.Diagnostics.Stopwatch.StartNew();
        bool switched;
        try { switched = VirtualWorkspace.Select(target, guard); }
        catch (COMException ex) { throw new WorkspaceChangedException($"select_0x{ex.HResult:X8}"); }
        // 轮转观察本身可能改变前景。归属同步失败不能报告已经可以输入。
        bool arrived = Activate(target, guard);
        guard();
        if (switched) target.SwitchReadyMs = start.ElapsedMilliseconds;
        return arrived;
    }

    // 轮转只在单次观察、提交和即时复核期间占用桌面。轮询的两次采样间交还队列。
    public static T Visit<T>(Layer target, Action guard, Func<T> operation, bool user = false)
    {
        if (!Rotation || visiting == target) return operation();
        Enter(target.Key, guard: guard, manual: user);
        try
        {
            visiting = target;
            target.Run(() => SelectDesktop(target, guard));
            guard();
            var result = operation();
            // 最后一轮校验可能刚好遇到超时或暂停。此时调用方拿不到已采集的位图。
            try { guard(); return result; }
            catch { (result as IDisposable)?.Dispose(); throw; }
        }
        finally { visiting = null; Exit(target); }
    }

    public static T Run<T>(Layer target, Action guard, Func<T> operation, bool typing = false, bool manual = false)
    {
        bool enter = visiting != target;
        if (enter) Enter(target.Key, guard: guard, manual: manual);
        try
        {
            guard();
            if (!Containment.WithinBounds(target)) throw new AreaConflictException();
            return target.Run(() =>
            {
                guard();
                bool selected = Rotation && enter;
                bool arrived = selected && SelectDesktop(target, guard);
                if (!manual) SensitivePolicy.Check(target, guard);
                if (!selected) arrived = Activate(target, guard);
                guard();
                RestoreFocus(target, arrived, guard);
                guard();
                VirtualWorkspace.Require(target);
                var foreground = GetForegroundWindow();
                var rootInstance = foreground == 0 ? Guid.Empty : Containment.Instance(foreground);
                (Guid Window, string? Element)? originalFocus = null;
                (nint Window, Guid Instance)? pressing = null;
                nint layout = 0;
                uint? consoleThread = null;
                Input.KeyGuard = () =>
                {
                    guard();
                    if (GetForegroundWindow() != foreground || !InTile(target, foreground) ||
                        !WindowInput(foreground, out var info) ||
                        info.hwndFocus == 0 || !StartedByLayer(target, info.hwndFocus) || GetAncestor(info.hwndFocus, 2) != foreground)
                        throw new InvalidOperationException(L.Get("FocusLost"));
                    var instance = Containment.Instance(info.hwndFocus);
                    var element = SensitivePolicy.Focus(target, info.hwndFocus, guard, typing, manual);
                    guard();
                    pressing = (info.hwndFocus, instance);
                    // 文本须始终进入同一个控件。Tab、自动跳转和菜单会改变同一窗口内的焦点。
                    if (!typing) return;
                    var current = (instance, element);
                    if ((info.flags & 0x1e) != 0 || IsHungAppWindow(foreground) ||
                        originalFocus is { } old && old != current)
                        throw new InvalidOperationException(L.Get("FocusLost"));
                    if (info.hwndFocus == foreground && ClassOf(foreground) == "ConsoleWindowClass")
                        consoleThread ??= ConsoleThread(target, foreground);
                    var currentLayout = Input.CheckIme(info.hwndFocus, consoleThread);
                    if (layout != 0 && currentLayout != layout) throw new InvalidOperationException(L.Get("ImeBusy"));
                    layout = currentLayout;
                    originalFocus = current;
                };
                Input.Submitting = () =>
                {
                    // UIA 检查和延迟剪贴板读取都可能耗时。发送前再核实同一前景及焦点实例。
                    guard();
                    if (pressing is { } key && (GetForegroundWindow() != foreground || !InTile(target, foreground) ||
                        Containment.Instance(foreground) != rootInstance || FocusOf(foreground) != key.Window ||
                        GetAncestor(key.Window, 2) != foreground || !StartedByLayer(target, key.Window) ||
                        Containment.Instance(key.Window) != key.Instance))
                        throw new InvalidOperationException(L.Get("FocusLost"));
                    pressing = null;
                    target.Actions.Sending();
                };
                try { return operation(); }
                finally
                {
                    Input.KeyGuard = Input.Submitting = null;
                    LayerClipboard.CheckRelease(target);
                    LockSetForegroundWindow(1);
                    if (GetCursorPos(out var now) && target.Tile.Contains(now)) target.Pointer = now;
                    var last = GetForegroundWindow();
                    if (InTile(target, last)) target.LastForeground = last;
                }
            });
        }
        finally { if (enter) Exit(target); }
    }

    public static bool Message(Layer layer, Action guard, Func<bool> operation)
    {
        // 物理按键、捕获和桌面切换与消息投递互斥，不转移前景或剪贴板。
        if (Rotation) return Visit(layer, guard, () => layer.Run(() =>
        {
            guard();
            if (Captured()) throw new InvalidOperationException(L.Get("Busy"));
            return operation();
        }));
        Enter(layer.Key, guard: guard, message: true);
        try
        {
            return layer.Run(() =>
            {
                guard();
                if (Captured() || !Containment.WithinBounds(layer)) throw new InvalidOperationException(L.Get("Busy"));
                return operation();
            });
        }
        finally { Exit(null); }
    }

    static void RestoreFocus(Layer target, bool arrived, Action guard)
    {
        var (pending, instance) = target.PendingFocus;
        target.PendingFocus = default;
        if (pending != 0 && Containment.Instance(pending) != instance) pending = 0;
        if (pending != 0 || !InTile(target, GetForegroundWindow()))
        {
            var want = pending != 0 && IsWindowVisible(pending) && InTile(target, pending)
                ? pending : AppWindows(target).FirstOrDefault();
            if (want == 0 && IsWindowVisible(target.LastForeground) && InTile(target, target.LastForeground))
                want = target.LastForeground;
            // 模态弹窗优先，但仍须属于当前任务且完整处于区域内。
            var dialog = want == 0 ? 0 : GetLastActivePopup(want);
            if (dialog != 0 && IsWindowVisible(dialog) && InTile(target, dialog)) want = dialog;
            if (want != 0 && GetForegroundWindow() != want && InTile(target, want))
            {
                guard();
                Input.Nudge();
                guard();
                SetForegroundWindow(want);
                Thread.Sleep(120);
            }
            LockSetForegroundWindow(1);
        }
        if ((arrived || pending != 0) && target.Pointer is { } left && target.Tile.Contains(left) &&
            StartedByLayer(target, WindowFromPoint(left)))
        {
            guard();
            Input.Move(left.X, left.Y);
        }
    }

    static bool InTile(Layer layer, nint window) =>
        window != 0 && StartedByLayer(layer, window) && VisibleIn(window, layer.Tile);

    [DllImport("user32.dll")] static extern bool IsHungAppWindow(nint window);

    internal static bool StartedByLayer(Layer layer, IntPtr window) =>
        Containment.InAnyJob(window, out var key) && key == layer.Key;

    // 重连时等待登录桌面退出，再切换剪贴板。
    public static System.Text.Json.Nodes.JsonObject Clipboard(Layer layer, string? text, Action guard) =>
        layer.Run(() => LayerClipboard.Access(ref _active, layer, text, guard));

    internal static void VerifyPaste(Layer layer, Action guard) =>
        LayerClipboard.VerifyPaste(ref _active, layer, guard);

    internal static void ReturnClipboard(Layer layer, Action guard) =>
        layer.Run(() => { LayerClipboard.Return(ref _active, layer, guard); return true; });

    static bool Activate(Layer layer, Action guard)
    {
        var until = Environment.TickCount64 + 8000;
        while (InputDesktopName() != "Default")
        {
            guard();
            if (Environment.TickCount64 > until)
                throw new InvalidOperationException(L.Get("DesktopBusy"));
            Thread.Sleep(250);
        }
        guard();
        if (_active == layer) return false;

        LayerClipboard.Switch(ref _active, layer, guard);
        _released = null;
        return true;
    }

    internal static string InputDesktopName()
    {
        var desktop = OpenInputDesktop(0, false, 0x0001);
        if (desktop == IntPtr.Zero) return "";
        try { return DesktopName(desktop); }
        finally { CloseDesktop(desktop); }
    }

    [DllImport("user32.dll", SetLastError = true)] static extern IntPtr OpenInputDesktop(int flags, bool inherit, uint access);

    [DllImport("user32.dll")] static extern bool LockSetForegroundWindow(uint code);
}
