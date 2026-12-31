using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using static MQVirtualDesktop.DesktopWindows;

namespace MQVirtualDesktop;

static class WindowAccess
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern int GetWindowText(nint h, [Out] char[] title, int length);

    // 先检查完整标题，再按原有长度返回。读失败、超过检查上限或敏感时返回 null，空标题仍可用。
    internal static string? PublicTitle(nint h)
    {
        const int shown = 511;
        var buffer = new char[shown + 1];
        int count = GetWindowText(h, buffer, buffer.Length);
        if (count == shown)
        {
            // 恰好填满时无法区分完整标题和截断，多留一个字符检测超限。
            buffer = new char[SensitivePolicy.MaxDecisionChars + 2];
            count = GetWindowText(h, buffer, buffer.Length);
        }
        if (count < 0 || count > SensitivePolicy.MaxDecisionChars || count == 0 && Marshal.GetLastPInvokeError() != 0)
            return null;
        var title = new string(buffer, 0, count);
        return SensitivePolicy.Decision(title) ? null : AccessibilityReader.Clip(title, shown);
    }

    [DllImport("kernel32.dll")] static extern bool ProcessIdToSessionId(int pid, out int session);
    static readonly int CurrentSession = SessionOf(Environment.ProcessId);
    static int SessionOf(int pid) => ProcessIdToSessionId(pid, out int session) ? session :
        throw new InvalidOperationException(L.Get("WindowChanged"));

    // 逐级记录所有者。UIA 工作进程没有代理的作业句柄，只能复核进程和窗口身份。
    public static (WindowTarget Target, JsonObject Description) Identify(nint h, Layer layer)
    {
        int pid = RequirePid(h);
        using var process = Process.GetProcessById(pid);
        var owners = new List<OwnerIdentity>();
        for (nint owner = GetWindow(h, 4); owner != 0; owner = GetWindow(owner, 4))
        {
            if (owners.Count >= 31) throw new InvalidOperationException(L.Get("WindowChanged"));
            int ownerPid = RequirePid(owner);
            using var parent = Process.GetProcessById(ownerPid);
            owners.Add(new(owner, ownerPid, parent.StartTime.ToUniversalTime().Ticks, Containment.Instance(owner)));
        }
        var target = new WindowTarget(h, pid, process.StartTime.ToUniversalTime().Ticks,
            layer.Tile, layer.Key, Containment.Instance(h), owners.ToArray());
        // 控制台 HWND 报告命令进程，而 UIA 来自其父进程。只绑定同一作业内的系统宿主。
        if (ClassOf(h) == "ConsoleWindowClass")
        {
            var info = new nint[6];
            if (NtQueryInformationProcess(process.Handle, 0, info, nint.Size * info.Length, out _) == 0 &&
                info[5] > 0 && info[5] <= int.MaxValue)
            {
                using var parent = Process.GetProcessById((int)info[5]);
                if (IsProcessInJob(parent.Handle, layer.Job, out bool member) && member &&
                    parent.SessionId == CurrentSession && parent.StartTime <= process.StartTime &&
                    string.Equals(parent.MainModule?.FileName, Path.Combine(Environment.SystemDirectory, "conhost.exe"),
                        StringComparison.OrdinalIgnoreCase))
                    target = target with { ConsoleHost = new(parent.Id, parent.StartTime.ToUniversalTime().Ticks) };
            }
        }
        var item = Describe(target, inAgent: true);
        item["process"] = process.ProcessName;
        return (target, item);
    }

    [DllImport("ntdll.dll")]
    static extern int NtQueryInformationProcess(nint process, int kind, [Out] nint[] info, int size, out int returned);
    [DllImport("kernel32.dll")] static extern bool IsProcessInJob(nint process, nint job, out bool member);

    public static nint Verify(WindowTarget target, bool inAgent = false)
    {
        if (!VisibleIn((nint)target.Handle, target.Tile)) throw new InvalidOperationException(L.Get("WindowChanged"));
        return VerifyIdentity(target, inAgent);
    }

    internal static bool ShellHidden(int cloak, Rectangle frame, Rectangle tile) =>
        cloak == 2 && frame.Width > 0 && frame.Height > 0 && tile.Contains(frame);

    internal static void ReviewLocked(WindowTarget target, Layer layer, bool inactive)
    {
        if (target.Key != layer.Key || target.Tile != layer.Tile) throw new InvalidOperationException(L.Get("WindowChanged"));
        if (!inactive) { Verify(target, inAgent: true); return; }
        var h = VerifyIdentity(target, inAgent: true);
        if (!IsWindowVisible(h) || IsIconic(h) || DwmGetWindowAttribute(h, 14, out int cloak, sizeof(int)) != 0 ||
            !ShellHidden(cloak, FrameOf(h), layer.Tile)) throw new InvalidOperationException(L.Get("WindowChanged"));
    }

    static nint VerifyIdentity(WindowTarget target, bool inAgent)
    {
        nint h = (nint)target.Handle;
        int pid = RequirePid(h);
        if (pid != target.Pid) throw new InvalidOperationException(L.Get("WindowChanged"));
        using var p = Process.GetProcessById(pid);
        if (SessionOf(pid) != CurrentSession || p.StartTime.ToUniversalTime().Ticks != target.Started)
            throw new InvalidOperationException(L.Get("WindowChanged"));
        if (target.ProviderPid != pid)
        {
            using var provider = Process.GetProcessById(target.ProviderPid);
            if (ClassOf(h) != "ConsoleWindowClass" || provider.SessionId != CurrentSession ||
                provider.StartTime.ToUniversalTime().Ticks != target.ProviderStarted || provider.HasExited)
                throw new InvalidOperationException(L.Get("WindowChanged"));
        }
        var current = h;
        foreach (var owner in target.Owners)
        {
            current = GetWindow(current, 4);
            if (current == 0 || (long)current != owner.Handle ||
                inAgent && Containment.Instance(current) != owner.Instance)
                throw new InvalidOperationException(L.Get("WindowChanged"));
            int processId = RequirePid(current);
            using var process = Process.GetProcessById(processId);
            if (processId != owner.Pid || SessionOf(processId) != CurrentSession ||
                process.StartTime.ToUniversalTime().Ticks != owner.Started)
                throw new InvalidOperationException(L.Get("WindowChanged"));
        }
        if (GetWindow(current, 4) != 0 || inAgent && (Containment.Instance(h) != target.Instance ||
            !Containment.InAnyJob(h, out var job) || job != target.Key))
            throw new InvalidOperationException(L.Get("WindowChanged"));
        return h;
    }

    [DllImport("user32.dll")] static extern bool IsWindow(nint window);
    [DllImport("user32.dll")] static extern nint SendMessageTimeoutW(nint h, uint msg, nint w, nint l, uint flags, uint ms, out nuint result);
    public static bool Responsive(nint h, int remainingMs = 130) => remainingMs > 0 &&
        SendMessageTimeoutW(h, 0, 0, 0, 2 | 32, (uint)Math.Min(130, remainingMs), out _) != 0;

    public static bool Closed(WindowTarget target)
    {
        var h = (nint)target.Handle;
        if (!IsWindow(h) || Containment.Instance(h) != target.Instance) return true;
        try
        {
            int pid = RequirePid(h);
            if (pid != target.Pid) return true;
            using var p = Process.GetProcessById(pid);
            if (p.StartTime.ToUniversalTime().Ticks != target.Started) return true;
            if (!Containment.InAnyJob(h, out var key) || key != target.Key) throw new InvalidOperationException(L.Get("WindowChanged"));
            return false;
        }
        catch (Exception ex) when ((ex is InvalidOperationException or ArgumentException or System.ComponentModel.Win32Exception) &&
            (!IsWindow(h) || Containment.Instance(h) != target.Instance))
        { return true; }
    }

    public static void Actionable(WindowTarget target)
    {
        var h = Verify(target, inAgent: true);
        var popup = GetLastActivePopup(h);
        if (!IsWindowEnabled(h) || popup != 0 && popup != h && IsWindowVisible(popup) && !IsIconic(popup))
            throw new InvalidOperationException(L.Get("PopupChanged"));
    }

    public static JsonObject Describe(WindowTarget target, bool inAgent)
    {
        var h = Verify(target, inAgent);
        var title = PublicTitle(h);
        if (title == null && !inAgent) throw new InvalidOperationException(L.Get("Shielded"));
        string windowClass = ClassOf(h);
        var bounds = RectangleJson(FrameOf(h), target.Tile) ?? throw new InvalidOperationException(L.Get("WindowChanged"));
        Verify(target, inAgent);
        return new()
        {
            ["title"] = title, ["className"] = windowClass, ["pid"] = target.Pid, ["bounds"] = bounds,
            ["foreground"] = GetForegroundWindow() == h, ["enabled"] = IsWindowEnabled(h),
            ["ownedPopup"] = target.Owners.Length != 0
        };
    }

    // 仅在输入队列中操作已复核的窗口。使用异步定位，不能让卡住的应用阻塞整个队列。
    public static JsonObject Arrange(Layer layer, WindowTarget target, JsonObject request, Action guard)
    {
        if (target.Key != layer.Key || target.Tile != layer.Tile) throw new InvalidOperationException(L.Get("OutsideTask"));
        nint h = Verify(target, inAgent: true);
        var action = (string?)request["action"];
        var content = Containment.ContentArea(layer.Tile, ClassOf(h), Layers.Dpi);
        var desired = action == "set_bounds" ? RegionOf(layer.Tile, request) : content;
        if (!content.Contains(desired)) throw new ArgumentException(L.Get("OfficeFrame"));
        const uint noActivate = 0x10, noSize = 1, noMove = 2, noZOrder = 4, asyncPosition = 0x4000;
        guard();
        switch (action)
        {
            case "focus":
                if (!IsWindowEnabled(h)) throw new InvalidOperationException(L.Get("Disabled"));
                if (GetForegroundWindow() != h)
                {
                    Input.Nudge();
                    layer.Actions.Sending();
                    SetForegroundWindow(h);
                }
                break;
            case "raise":
                layer.Actions.Sending();
                if (!SetWindowPos(h, 0, 0, 0, 0, 0, noActivate | noSize | noMove | asyncPosition))
                    throw new InvalidOperationException(L.Get("WindowActionFailed"));
                break;
            case "fit":
            case "set_bounds":
                var frame = FrameOf(h);
                if (frame.IsEmpty || !GetWindowRect(h, out var outer))
                    throw new InvalidOperationException(L.Get("WindowChanged"));
                // 将可见边框还原成 Windows 实际使用的外框，避免隐形边缘越界。
                layer.Actions.Sending();
                if (!SetWindowPos(h, 0, desired.Left + outer.Left - frame.Left, desired.Top + outer.Top - frame.Top,
                    desired.Width + outer.Right - outer.Left - frame.Width, desired.Height + outer.Bottom - outer.Top - frame.Height,
                    noActivate | noZOrder | asyncPosition))
                    throw new InvalidOperationException(L.Get("WindowActionFailed"));
                break;
            default: throw new ArgumentException(L.Get("UnknownAction"));
        }

        long deadline = Environment.TickCount64 + 1200;
        do
        {
            guard();
            Verify(target, inAgent: true);
            bool confirmed = action switch
            {
                "focus" => GetForegroundWindow() == h,
                "raise" => AppWindows(layer, includeOwned: true).FirstOrDefault() == h,
                _ => FrameOf(h) == desired
            };
            if (confirmed)
            {
                var result = Describe(target, inAgent: true);
                result["performed"] = action;
                return result;
            }
            Thread.Sleep(40);
        } while (Environment.TickCount64 < deadline);
        throw new InvalidOperationException(L.Get("WindowActionFailed"));
    }

    // 普通控件保留原来的整数坐标。遮罩向外取整并多留两像素，防止高 DPI 下漏掉边缘。
    // 先用浮点数检查端点和跨度，拒绝非有限数和转成整数后会回绕的矩形。
    internal static Rectangle ControlBounds(System.Windows.Rect bounds, bool mask = false)
    {
        if (!(bounds.Width > 0 && bounds.Height > 0)) return Rectangle.Empty;
        double x = mask ? Math.Floor(bounds.Left) - 2 : Math.Truncate(bounds.X);
        double y = mask ? Math.Floor(bounds.Top) - 2 : Math.Truncate(bounds.Y);
        double right = mask ? Math.Ceiling(bounds.Right) + 2 : x + Math.Truncate(bounds.Width);
        double bottom = mask ? Math.Ceiling(bounds.Bottom) + 2 : y + Math.Truncate(bounds.Height);
        if (!(x >= int.MinValue && y >= int.MinValue && right <= int.MaxValue && bottom <= int.MaxValue &&
            right - x is > 0 and <= int.MaxValue && bottom - y is > 0 and <= int.MaxValue)) return Rectangle.Empty;
        return Rectangle.FromLTRB((int)x, (int)y, (int)right, (int)bottom);
    }

    public static JsonObject? RectangleJson(Rectangle r, Rectangle tile)
    {
        r.Intersect(tile);
        if (r.Width <= 0 || r.Height <= 0) return null;
        return new() { ["x"] = r.X - tile.X, ["y"] = r.Y - tile.Y, ["width"] = r.Width, ["height"] = r.Height };
    }
}
