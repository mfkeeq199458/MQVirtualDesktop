using System.Runtime.InteropServices;
using static MQVirtualDesktop.CloseReview;
using static MQVirtualDesktop.DesktopWindows;

namespace MQVirtualDesktop;

/// <summary>每个 Seat 一份，只有取得 Busy 的正常完成路径可访问。只记窗口和进程实例，不保存标题。</summary>
sealed class NormalClose
{
    Snapshot? original;
    readonly HashSet<Guid> submitted = [];
    public int Submitted => submitted.Count;

    // 弹出的新窗口即使没有所有者、看起来像主窗口，也可能是保存提示。重试只能缩小首次提交时的范围。
    internal bool Permits(Snapshot current) => original == null ||
        current.Processes.All(original.Processes.Contains) && current.Windows.All(original.Windows.Contains);

    internal bool Submit(Snapshot current, Top window, Func<bool> post)
    {
        if (!Permits(current) || !current.Windows.Contains(window) || submitted.Contains(window.Instance) || !post())
            return false;
        original ??= current;
        submitted.Add(window.Instance);
        return true;
    }

    internal static bool Candidate(string kind, string? title, long style, long extended) =>
        kind is not ("" or "#32770" or "Dialog" or "ConsoleWindowClass" or "CASCADIA_HOSTING_WINDOW_CLASS") &&
        !string.IsNullOrWhiteSpace(title) && title.Length < 511 && !title.Contains('*') && !title.Contains('●') &&
        !title.Contains("未保存") && !title.Contains("已修改") && !title.Contains("unsaved", StringComparison.OrdinalIgnoreCase) &&
        !title.Contains("modified", StringComparison.OrdinalIgnoreCase) &&
        (style & 0x00C80000) == 0x00C80000 && // 有标题和系统菜单的普通应用窗口
        (style & 0xC0000000) == 0 && (extended & (0x80 | 0x08000000 | 8)) == 0;

    static bool Ready(Layer layer, Top window)
    {
        var h = (nint)window.Handle;
        return window.Owner == 0 && VisibleIn(h, layer.Tile) && IsWindowEnabled(h) && GetLastActivePopup(h) == h &&
            Candidate(ClassOf(h), WindowAccess.PublicTitle(h), GetWindowLongPtr(h, -16), GetWindowLongPtr(h, -20)) &&
            GetWindow(h, 4) == 0 && RequirePid(h) == window.Pid && Containment.Instance(h) == window.Instance &&
            Layers.StartedByLayer(layer, h);
    }

    [DllImport("user32.dll")] static extern bool PostMessageW(nint window, uint message, nint wParam, nint lParam);

    // 在输入队列中逐窗提交。每次都先检查整组，再核对快照；遇到拒绝、超时或提示就交还控制权。
    public string? Request(Layer layer, Action guard, Func<Func<bool>, bool> commit)
    {
        while (true)
        {
            guard();
            VirtualWorkspace.Require(layer);
            var current = Capture(layer, checkForeign: true);
            if (!Permits(current)) return "window_changed";
            if (current.Processes.Length == 0) return null;
            var roots = current.Windows.Where(w => !Containment.Decoration((nint)w.Handle)).ToArray();
            if (roots.Length == 0) return "process_running";
            if (roots.Any(w => submitted.Contains(w.Instance) || !Ready(layer, w))) return "user_confirmation_required";
            if (SensitivePolicy.Check(layer, guard).Count != 0) return "private";
            var next = roots[0];
            var h = (nint)next.Handle;
            if (!WindowAccess.Responsive(h)) return "busy";
            VirtualWorkspace.Require(layer);
            if (!current.Matches(Capture(layer, checkForeign: true)) || !Ready(layer, next)) return "window_changed";
            if (!commit(() => Submit(current, next, () => Ready(layer, next) && PostMessageW(h, 0x0010, 0, 0))))
                return "close_failed";

            // 不向未响应的窗口再次投递 WM_CLOSE，也不对后续对话框发消息或模拟输入。
            long until = Environment.TickCount64 + 1300;
            while (IsWindowVisible(h) && Containment.Instance(h) == next.Instance)
            {
                guard();
                if (Environment.TickCount64 >= until) return "user_confirmation_required";
                Thread.Sleep(50);
            }
            if (roots.Length == 1) return null; // 最后一个窗口消失后，在输入队列外等待进程退出。
        }
    }
}
