using System.Runtime.InteropServices;

namespace MQVirtualDesktop;

public sealed partial class HostForm
{
    bool controlling, controlHeld, fullScreen;
    readonly ToolStrip toolbar = new() { Visible = false, GripStyle = ToolStripGripStyle.Hidden, Padding = new Padding(8, 5, 8, 5) };
    readonly ToolStripButton full = new();
    Rectangle normalBounds;
    nint normalStyle;

    void Open(string arguments)
    {
        if (ending || _closing) return;
        if (arguments.StartsWith("manage", StringComparison.Ordinal)) handoffUntil = Environment.TickCount64 + 5000;
        try { System.Diagnostics.Process.Start(Application.ExecutablePath, arguments)?.Dispose(); }
        catch (Exception ex) { MessageBox.Show(ex.Message, Text); }
    }

    void OpenSignOut(object? sender, EventArgs e) => Open("emergency-signout");

    void ConfigureToolbar()
    {
        toolbar.Items.Add(L.Get("Apps"), null, (_, _) => Open("manage apps"));
        toolbar.Items.Add(L.Get("ForAI"), null, (_, _) => { HideControl(true); Open("manage ai"); });
        toolbar.Items.Add(L.Get("Mode"), null, (_, _) => { HideControl(true); Open("manage mode"); });
        full.Text = L.Get("DeskFull");
        full.Click += (_, _) => ToggleFull();
        toolbar.Items.Add(full);
        toolbar.Items.Add(L.Get("Settings"), null, (_, _) => Open("manage settings"));
        toolbar.Items.Add(L.Get("SignOut"), null, OpenSignOut).Alignment = ToolStripItemAlignment.Right;
        Controls.Add(toolbar);
        _rdp.BringToFront();
    }

    void ToggleFull()
    {
        if (!fullScreen)
        {
            normalBounds = Bounds;
            normalStyle = DesktopWindows.GetWindowLongPtr(Handle, -16);
        }
        fullScreen = !fullScreen;
        var bounds = fullScreen ? Screen.FromHandle(Handle).Bounds : normalBounds;
        SetStyle(Handle, -16, fullScreen ? normalStyle & ~0xCF0000 : normalStyle);
        SetWindowPos(Handle, 0, bounds.X, bounds.Y, bounds.Width, bounds.Height, SWP_FRAMECHANGED);
        full.Text = L.Get(fullScreen ? "ExitFull" : "DeskFull");
        _rdp.Focus();
    }
    const int WS_EX_APPWINDOW = 0x40000, GWL_EXSTYLE = -20, GWLP_HWNDPARENT = -8;
    const uint SWP_FRAMECHANGED = 0x20, SWP_SHOWWINDOW = 0x40, SWP_NOACTIVATE = 0x10, SWP_NOZORDER = 4;
    nint backgroundOwner;
    [DllImport("user32.dll")] static extern bool EnableWindow(nint window, bool enable);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] static extern nint SetStyle(nint window, int index, nint value);
    [DllImport("user32.dll")] static extern bool ShowWindow(nint window, int command);
    [DllImport("user32.dll")] static extern bool SetWindowPos(nint window, nint after, int x, int y, int w, int h, uint flags);

    internal static long ControlStyle(long style, bool enable) => enable
        ? (style & ~(WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW)) | WS_EX_APPWINDOW
        : (style & ~WS_EX_APPWINDOW) | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW;

    // 不重建承载 ActiveX 的 HWND。切换任务栏样式前先隐藏，交还时恢复离屏窗口的原所有者。
    void PresentControl(bool enable, Rectangle bounds)
    {
        var window = Handle;
        if (enable) backgroundOwner = DesktopWindows.GetWindow(window, 4);
        else EnableWindow(window, false);
        ShowWindow(window, 0);
        SetStyle(window, GWLP_HWNDPARENT, enable ? 0 : backgroundOwner);
        long style = DesktopWindows.GetWindowLongPtr(window, GWL_EXSTYLE).ToInt64();
        SetStyle(window, GWL_EXSTYLE, (nint)ControlStyle(style, enable));
        if (enable) EnableWindow(window, true);
        bool shown = SetWindowPos(window, 0, bounds.X, bounds.Y, bounds.Width, bounds.Height,
            SWP_FRAMECHANGED | SWP_SHOWWINDOW | (enable ? 0 : SWP_NOACTIVATE | SWP_NOZORDER));
        if (!enable) return;
        if (!shown || !DesktopWindows.IsWindowVisible(window) || DesktopWindows.IsIconic(window) ||
            DesktopWindows.GetWindow(window, 4) != 0 || !Screen.AllScreens.Any(s => s.WorkingArea.IntersectsWith(Bounds)) ||
            !DesktopWindows.IsWindowVisible(_rdp.Handle))
            throw new InvalidOperationException(L.Get("ControlNotVisible"));
    }

    // 仅显示本轮 RDP 控件。输入由控件处理，不向父桌面注入键鼠。
    void ShowControl()
    {
        if (lifetime.Closing || !_loggedIn || lost || locked || ending || reconnecting || Common.State.CleanupOnly ||
            resize != null || !LocalSession.Unlocked(parent)) throw new InvalidOperationException(L.Get("Unavailable"));
        VerifyOriginal();
        if (controlling)
        {
            if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
            Activate();
            _rdp.Focus();
            return;
        }
        Isolation();
        try
        {
            if (!controlHeld) AgentCall("host_control");
            controlHeld = true;
            controlling = true;
            if (!LocalSession.Unlocked(parent)) throw new InvalidOperationException(L.Get("ParentLocked"));
            var area = Screen.FromPoint(Cursor.Position).WorkingArea;
            int w = actualWidth > 0 ? actualWidth : _width, h = actualHeight > 0 ? actualHeight : _height;
            double scale = Math.Min(1, Math.Min((area.Width - 48d) / w, (area.Height - 88d) / h));
            Text = L.Format("ControlTitle", Common.State.BoundChild!);
            toolbar.Visible = true;
            var style = DesktopWindows.GetWindowLongPtr(Handle, -16);
            SetStyle(Handle, -16, style | 0x60000);
            ClientSize = new Size((int)(w * scale), (int)(h * scale) + toolbar.Height);
            PresentControl(true, new Rectangle(area.Left + (area.Width - Width) / 2,
                area.Top + (area.Height - Height) / 2, Width, Height));
            Isolation();
            Activate();
            _rdp.Focus();
            SessionLog.Write("control-open", Common.State.BoundChild);
        }
        catch
        {
            if (controlling) HideControl(true);
            else if (!lost) Try(() => AgentCall("host_release"));
            throw;
        }
    }

    void HideControl(bool release)
    {
        if (!controlHeld) return;
        if (controlling) HideWindow();
        if (!release) return;
        controlHeld = false;
        try
        {
            Isolation();
            AgentCall("host_release");
            if (!exiting && lifetime.Blocker == "manual_control") lifetime.Retry();
        }
        catch { LoseDisplay(L.Get("LinkLost")); }
    }

    void HideWindow()
    {
        if (WindowState != FormWindowState.Normal) WindowState = FormWindowState.Normal;
        if (fullScreen) ToggleFull();
        toolbar.Visible = false;
        controlling = false;
        PresentControl(false, new Rectangle(Offscreen, Size));
        Text = L.Get("TrayTitle");
        SessionLog.Write("control-close", Common.State.BoundChild);
    }
}
