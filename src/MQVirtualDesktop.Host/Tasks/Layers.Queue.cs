using System.Runtime.InteropServices;
using static MQVirtualDesktop.DesktopWindows;

namespace MQVirtualDesktop;

/// <summary>按申请顺序授予输入权。菜单打开时暂留焦点，释放任务可跳过菜单等待。</summary>
static partial class Layers
{
    const int MaxHoldMs = 20_000;

    internal sealed record Waiter(string Key, bool IgnoreHold, bool Manual = false, bool Message = false)
    {
        public long Since { get; } = Environment.TickCount64;
    }

    static bool manualLast;

    // 人工最多连续优先一次。菜单持有期间允许不会移动焦点的消息，鼠标捕获则不放行。
    internal static Waiter? Choose(IEnumerable<Waiter> waiting, bool lastManual, string? holder, bool captured)
    {
        Waiter? manual = null, automatic = null;
        foreach (var waiter in waiting)
        {
            if (waiter.Message && captured || !waiter.IgnoreHold && holder != null && waiter.Key != holder && !waiter.Message)
                continue;
            if (waiter.Manual) manual ??= waiter;
            else automatic ??= waiter;
        }
        return lastManual ? automatic ?? manual : manual ?? automatic;
    }

    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);

    internal static bool Captured()
    {
        if (GetAsyncKeyState(1) < 0 || GetAsyncKeyState(2) < 0 || GetAsyncKeyState(4) < 0 ||
            GetAsyncKeyState(16) < 0 || GetAsyncKeyState(17) < 0 || GetAsyncKeyState(18) < 0) return true;
        var info = new GUITHREADINFO { cbSize = Marshal.SizeOf<GUITHREADINFO>() };
        return !GetGUIThreadInfo(0, ref info) || info.hwndCapture != 0 || (info.flags & 2) != 0;
    }

    static readonly LinkedList<Waiter> Waiting = new();

    static bool _busy;
    static string? inputOwner;
    static long inputSince;
    static string? _holder;
    static long _holdStart;
    // 已超时的区域要等其他区域获得输入权后才能再次保留焦点。
    static string? _released;

    static void Enter(string key, bool ignoreHold = false, Action? guard = null, bool manual = false, bool message = false)
    {
        lock (Gate)
        {
            if (resizing) throw new InvalidOperationException(L.Get("ScaleBusy"));
            var node = Waiting.AddLast(new Waiter(key, ignoreHold, manual, message));
            try
            {
                while (true)
                {
                    guard?.Invoke();
                    if (Rotation && takeoverKey != null && takeoverKey != key)
                        throw new InvalidOperationException(L.Get("TakeoverLocked"));
                    if (!_busy)
                    {
                        RefreshMenuHold(key);
                        var first = Choose(Waiting, manualLast, _holder, Waiting.Any(w => w.Message) && Captured());
                        if (ReferenceEquals(first, node.Value))
                        {
                            // 在授予输入权前记录失去的菜单。排队线程取消时也不能漏掉。
                            if (!message && _active is { } last && last.Key != key && last.Key == _released && last.LostMenu is null)
                                last.LostMenu = MenuArea(last);
                            break;
                        }
                    }
                    Monitor.Wait(Gate, 200);
                }
            }
            catch (Exception ex)
            {
                if (All.TryGetValue(key, out var waiting))
                    waiting.LastWaitFailure = ex is TimeoutException ? _holder != null ? "menu" : _busy ? "occupied" :
                        message ? "capture" : "timeout" : "cancelled";
                throw;
            }
            finally
            {
                if (All.TryGetValue(key, out var waiting))
                    waiting.MaxWaitMs = Math.Max(waiting.MaxWaitMs, Environment.TickCount64 - node.Value.Since);
                Waiting.Remove(node);
                Monitor.PulseAll(Gate);
            }
            manualLast = manual;
            _busy = true;
            inputOwner = key;
            inputSince = Environment.TickCount64;
        }
    }

    // 仅在 Gate 内调用。菜单可能在上次点击完成后才出现。
    static void RefreshMenuHold(string key)
    {
        if (_holder == null)
        {
            if (_active is not { } active || active.Key == key || active.Key == _released ||
                !All.ContainsKey(active.Key) || !HasTransientUi(active)) return;
            _holder = active.Key;
            _holdStart = Environment.TickCount64;
        }
        else if (!All.TryGetValue(_holder, out var layer) || !HasTransientUi(layer)) _holder = null;
        else if (Environment.TickCount64 - _holdStart >= MaxHoldMs)
        {
            _released = _holder;
            _holder = null;
        }
    }

    static void Exit(Layer? layer)
    {
        lock (Gate)
        {
            _busy = false;
            inputOwner = null;
            if (layer is not null && All.ContainsKey(layer.Key))
            {
                if (layer.Key != _released && HasTransientUi(layer))
                {
                    if (_holder != layer.Key) { _holder = layer.Key; _holdStart = Environment.TickCount64; }
                }
                else if (_holder == layer.Key) _holder = null;
            }
            Monitor.PulseAll(Gate);
        }
    }

    // 持锁时直接查询窗口，避免等待区域线程造成死锁。
    static bool VisibleForLease(Layer layer, nint window) =>
        window != 0 && IsWindowVisible(window) && !IsIconic(window) &&
        FrameOf(window).IntersectsWith(layer.Tile) && StartedByLayer(layer, window) &&
        (DwmGetWindowAttribute(window, 14, out int cloaked, sizeof(int)) != 0 || cloaked == 0);

    static bool HasTransientUi(Layer layer)
    {
        var foreground = GetForegroundWindow();
        if (VisibleForLease(layer, foreground))
        {
            if (WindowInput(foreground, out var info))
            {
                // 菜单、窗口拖动或缩放期间保留焦点。
                if ((info.flags & 0x1E) != 0) return true;
                // 下拉框、自定义菜单或拖动可能持有鼠标捕获。
                if (info.hwndCapture != IntPtr.Zero) return true;
            }
        }
        var found = false;
        EnumWindows((window, _) =>
        {
            if (!VisibleForLease(layer, window)) return true;
            if (ClassOf(window) is "#32768" or "ComboLBox" or "DropDown" or "Xaml_WindowedPopupClass") { found = true; return false; }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    // 一次性读取被其他任务关闭的菜单区域。空矩形表示原位置未知。
    public static Rectangle? TakeLostMenu(string key)
    {
        lock (Gate)
        {
            if (!All.TryGetValue(key, out var layer) || layer.LostMenu is not { } area) return null;
            layer.LostMenu = null;
            return area;
        }
    }

    static Rectangle MenuArea(Layer layer)
    {
        var area = Rectangle.Empty;
        EnumWindows((window, _) =>
        {
            if (!VisibleForLease(layer, window)) return true;
            var frame = FrameOf(window);
            // 排除输入法浮窗等不接收焦点的覆盖层。
            if ((GetWindowLongPtr(window, -20).ToInt64() & 0x08000000) != 0) return true;
            var cls = ClassOf(window);
            var menu = cls is "#32768" or "ComboLBox" or "DropDown" or "Xaml_WindowedPopupClass"
                || (GetWindow(window, 4) != IntPtr.Zero && (GetWindowLongPtr(window, -16).ToInt64() & 0x00C00000) != 0x00C00000
                    && cls is not ("tooltips_class32" or "TF_FloatingLangBar_WndTitle"));
            if (menu) area = area.IsEmpty ? frame : Rectangle.Union(area, frame);
            return true;
        }, IntPtr.Zero);
        return area;
    }

    public static System.Text.Json.Nodes.JsonObject QueueDetails(Layer layer)
    {
        lock (Gate)
        {
            var waiting = Waiting.FirstOrDefault(w => w.Key == layer.Key);
            return new()
            {
                ["waitingMs"] = waiting == null ? 0 : Environment.TickCount64 - waiting.Since,
                ["longestMs"] = layer.MaxWaitMs, ["lastFailure"] = layer.LastWaitFailure,
                ["holder"] = All.TryGetValue(inputOwner ?? _holder ?? "", out var owner) ? owner.Slot + 1 : null,
                ["reason"] = waiting == null ? null : _busy ? "occupied" : waiting.Message && Captured() ? "capture" :
                    _holder != null ? "menu" : "queue"
            };
        }
    }

    public static (long HoldMs, int Queue) InputStatus(string key)
    {
        lock (Gate)
        {
            int position = 0;
            foreach (var waiter in Waiting)
            {
                position++;
                if (waiter.Key == key) return (0, position);
            }
            return (inputOwner == key ? Environment.TickCount64 - inputSince : 0, 0);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct GUITHREADINFO
    {
        public int cbSize, flags;
        public IntPtr hwndActive, hwndFocus, hwndCapture, hwndMenuOwner, hwndMoveSize, hwndCaret;
        public int left, top, right, bottom;
    }

    [DllImport("user32.dll")] static extern bool GetGUIThreadInfo(uint thread, ref GUITHREADINFO info);
}
