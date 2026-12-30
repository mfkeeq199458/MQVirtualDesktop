using System.Runtime.InteropServices;

namespace MQVirtualDesktop;

/// <summary>共用的窗口查询。由调用方显式传入目标区域，避免工作线程切换后丢失范围。</summary>
static class DesktopWindows
{
    // 用减法检查边界，避免超大参数在计算 Right 或 Bottom 时发生整数回绕。
    public static Rectangle RegionOf(Rectangle tile, System.Text.Json.Nodes.JsonObject args)
    {
        int x = (int?)args["x"] ?? 0, y = (int?)args["y"] ?? 0;
        int w = (int?)args["width"] ?? tile.Width, h = (int?)args["height"] ?? tile.Height;
        if (x < 0 || y < 0 || w <= 0 || h <= 0 || x > tile.Width - w || y > tile.Height - h)
            throw new ArgumentException(L.Get("IncompleteRegion"));
        return new Rectangle(tile.Left + x, tile.Top + y, w, h);
    }

    // 获取失败时 Win32 不保证改写 PID。需要确认身份的调用方不能沿用原值。
    internal static int RequirePid(nint window) =>
        GetWindowThreadProcessId(window, out int pid) != 0 && pid > 0 ? pid :
            throw new InvalidOperationException(L.Get("WindowChanged"));

    public static string ClassOf(nint window)
    {
        var name = new char[256];
        int length = GetClassName(window, name, name.Length);
        return new string(name, 0, length);
    }

    internal static string DesktopName(nint desktop)
    {
        var name = new char[256];
        if (!GetUserObjectInformation(desktop, 2, name, name.Length * sizeof(char), out _)) return "";
        int end = Array.IndexOf(name, '\0');
        return end > 0 ? new string(name, 0, end) : "";
    }

    // DWM 可见边框不含用于缩放的透明边缘。窗口消失时返回空矩形。
    public static Rectangle FrameOf(nint window)
    {
        if (DwmGetWindowAttribute(window, 9, out RECT frame, Marshal.SizeOf<RECT>()) != 0 ||
            frame.Right <= frame.Left || frame.Bottom <= frame.Top)
        {
            if (!GetWindowRect(window, out frame) || frame.Right <= frame.Left || frame.Bottom <= frame.Top)
                return Rectangle.Empty;
        }
        return Rectangle.FromLTRB(frame.Left, frame.Top, frame.Right, frame.Bottom);
    }

    // 空矩形在原点可能被 Rectangle.Contains 判为区域内，不能作为有效输入目标。
    public static bool VisibleIn(nint window, Rectangle tile)
    {
        if (!IsWindowVisible(window) || IsIconic(window) ||
            DwmGetWindowAttribute(window, 14, out int cloaked, sizeof(int)) == 0 && cloaked != 0) return false;
        var frame = FrameOf(window);
        return frame.Width > 0 && frame.Height > 0 && tile.Contains(frame);
    }

    // 按前后顺序列出可激活的应用窗口。提升弹窗时也核对同任务的所有者窗口。
    public static List<nint> AppWindows(Layer layer, bool includeOwned = false)
    {
        var windows = new List<nint>();
        bool complete = EnumWindows((window, _) =>
        {
            if (!includeOwned && GetWindow(window, 4) != 0 ||
                (GetWindowLongPtr(window, -20).ToInt64() & (0x80 | 0x08000000 | 0x8)) != 0 ||
                !VisibleIn(window, layer.Tile) || !Layers.StartedByLayer(layer, window)) return true;
            windows.Add(window);
            return true;
        }, 0);
        if (!complete) throw new InvalidOperationException(L.Get("WindowChanged"));
        return windows;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct RECT { public int Left, Top, Right, Bottom; }

    internal delegate bool EnumProc(nint window, nint state);
    [DllImport("user32.dll")] internal static extern bool EnumWindows(EnumProc callback, nint state);
    [DllImport("user32.dll")] internal static extern bool EnumChildWindows(nint parent, EnumProc callback, nint state);
    [DllImport("user32.dll")] internal static extern bool CloseDesktop(nint desktop);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetUserObjectInformation(nint desktop, int index, [Out] char[] name, int size, out int bytes);
    [DllImport("user32.dll")] internal static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] internal static extern bool IsIconic(nint window);
    [DllImport("user32.dll")] internal static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] internal static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")] internal static extern bool IsWindowEnabled(nint window);
    [DllImport("user32.dll")] internal static extern nint GetLastActivePopup(nint window);
    [DllImport("user32.dll")] internal static extern nint WindowFromPoint(Point point);
    [DllImport("user32.dll")] internal static extern nint GetAncestor(nint window, uint flags);
    [DllImport("user32.dll")] internal static extern nint GetWindow(nint window, uint relation);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] internal static extern nint GetWindowLongPtr(nint window, int index);
    [DllImport("user32.dll")] internal static extern uint GetWindowThreadProcessId(nint window, out int pid);
    [DllImport("user32.dll")] internal static extern bool GetWindowRect(nint window, out RECT rect);
    [DllImport("user32.dll")] internal static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] internal static extern bool SetWindowPos(nint window, nint after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(nint window, [Out] char[] name, int length);
    [DllImport("dwmapi.dll")] internal static extern int DwmGetWindowAttribute(nint window, int attribute, out int value, int size);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(nint window, int attribute, out RECT value, int size);
    [DllImport("kernel32.dll")] internal static extern bool CloseHandle(nint handle);
}
