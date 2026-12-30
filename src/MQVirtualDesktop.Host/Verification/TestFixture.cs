namespace MQVirtualDesktop;

/// <summary>专用于测试子会话。F9 打开模态框，F10 模拟无响应，第二实例无窗口退出。</summary>
static class TestFixture
{
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern short GetAsyncKeyState(int key);

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    static extern nint CreateWindowEx(int ex, string className, string title, int style, int x, int y, int width, int height,
        nint parent, nint menu, nint instance, nint data);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool DestroyWindow(nint hwnd);

    static string PageEvent(int pid) => $@"Local\MQVirtualDesktop-TestPage-{pid}";

    // 子会话内的测试列表收到第一次末页读取信号后才加载新数据。正式会话不打开此事件。
    internal static void PageRead(int pid)
    {
        if (!Common.Testing || !EventWaitHandle.TryOpenExisting(PageEvent(pid), out var ready)) return;
        using (ready) ready.Set();
    }

    // 仅检查子会话内本测试涉及的修饰键和鼠标按钮是否释放。
    public static (bool Released, bool CtrlDragging) InputState()
    {
        bool left = GetAsyncKeyState(1) < 0, ctrl = GetAsyncKeyState(17) < 0;
        bool released = !left && !ctrl && GetAsyncKeyState(2) >= 0 && GetAsyncKeyState(4) >= 0
            && GetAsyncKeyState(16) >= 0 && GetAsyncKeyState(18) >= 0;
        return (released, left && ctrl);
    }

    // 仅隔离测试使用，窗口标题只显示已收到的事件数量。
    sealed class Pad(Form form) : Control
    {
        int left, middle, horizontal, drags;
        bool tracing;
        Point start, end;
        void UpdateCounts() => form.Text = $"Pad L{left} M{middle} H{horizontal} D{drags}";

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x20E) { horizontal++; UpdateCounts(); return; }
            base.WndProc(ref m);
        }
        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            Focus();
            if (e.Button == MouseButtons.Left) { left++; start = end = e.Location; tracing = true; }
            if (e.Button == MouseButtons.Middle) middle++;
            UpdateCounts();
        }
        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (tracing && e.Button.HasFlag(MouseButtons.Left)) { end = e.Location; Invalidate(); }
        }
        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (tracing && end != start) drags++;
            tracing = false;
            UpdateCounts();
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            e.Graphics.DrawLine(Pens.RoyalBlue, start, end);
        }
    }

    // 只在压力测试显式启用，按编辑框实收的滚轮事件计数。
    sealed class EventCounter(Form owner) : NativeWindow, IDisposable
    {
        int wheel;
        public void Attach(TextBox editor)
        {
            AssignHandle(editor.Handle);
            Report();
        }
        void Report() => owner.Text = $"Stress W{wheel}";
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x20A) { wheel++; Report(); } // WM_MOUSEWHEEL
            base.WndProc(ref m);
        }
        public void Dispose() { if (Handle != 0) ReleaseHandle(); }
    }

    sealed record TestOwner(nint Handle) : IWin32Window;

    public static int Run(bool second, bool rotation = false)
    {
        using var singleton = new Mutex(false, @"Local\MQVirtualDesktop-TestFixture", out var created);
        using var page = new EventWaitHandle(false, EventResetMode.AutoReset, PageEvent(Environment.ProcessId));
        using var append = new System.Windows.Forms.Timer { Interval = 40 };
        using var forwarded = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\MQVirtualDesktop-TestForward");
        if (second)
        {
            if (created) return 3;
            forwarded.Set();
            return 0;
        }
        using var form = new Form
        {
            Text = L.Get("FixtureTitle"), Width = 720, Height = 420, KeyPreview = true,
            Controls = { new TextBox { Multiline = true, Dock = DockStyle.Fill, Name = "editor" } }
        };
        // 只有隔离测试窗口共享句柄。F8 构造不同作业间的所有者冲突。
        using var owners = System.IO.MemoryMappedFiles.MemoryMappedFile.CreateOrOpen(@"Local\MQVirtualDesktop-TestOwners", 16);
        using var slot = owners.CreateViewAccessor();
        if (created)
        {
            slot.Write(0, form.Handle.ToInt64());
            slot.Write(8, Environment.ProcessId);
        }
        var button = new Button { Name = "counter", Text = "Count 0", Dock = DockStyle.Bottom, Height = 38, TabStop = false };
        int count = 0;
        using var counter = new System.Windows.Forms.Timer { Interval = 200 };
        if (rotation)
        {
            int pid = Environment.ProcessId, frames = 0;
            var marker = new Label { Dock = DockStyle.Top, Height = 38, TextAlign = ContentAlignment.MiddleCenter,
                BackColor = Color.FromArgb(30, pid >> 8 & 255, pid & 255), ForeColor = Color.White };
            form.Controls.Add(marker);
            counter.Tick += (_, _) => marker.Text = $"Task {pid} • {++frames}";
            counter.Start();
        }
        bool delayResponse = false, confirmOnClick = false;
        button.Click += (_, _) =>
        {
            button.Text = "Count " + ++count;
            if (confirmOnClick) { confirmOnClick = false; form.Text = "MQVirtualDesktop Login"; }
            if (delayResponse) { delayResponse = false; Thread.Sleep(2200); }
        };
        form.Controls.Add(button);
        using var poll = new System.Windows.Forms.Timer { Interval = 100 };
        if (created)
        {
            poll.Tick += (_, _) =>
            {
                if (forwarded.WaitOne(0)) form.Text = "MQVirtualDesktop Forwarded";
            };
            poll.Start();
        }
        bool jump = false, confirmOnEdit = false;
        var ordinary = (TextBox)form.Controls["editor"]!;
        using var events = new EventCounter(form);
        using var menu = new ContextMenuStrip { AutoClose = false };
        menu.Items.Add("Sample item");
        menu.Opened += (_, _) => form.Text = "MQVD dropdown";
        menu.Closed += (_, _) => form.Text = L.Get("FixtureTitle");
        void Sensitive()
        {
            var entry = new TextBox { Name = "protectedBox", Text = "MQVD-fictitious-only",
                UseSystemPasswordChar = true, Dock = DockStyle.Top };
            form.Controls.Add(entry);
            entry.Focus();
        }
        void Confirm()
        {
            var popup = new Panel { Name = "ContentDialog", Dock = DockStyle.Top, Height = 76 };
            popup.Controls.Add(new Button { Text = "确认覆盖" });
            form.Controls.Add(popup);
            popup.BringToFront();
        }
        ordinary.TextChanged += (_, _) =>
        {
            if (jump) { jump = false; Sensitive(); }
            if (confirmOnEdit) { confirmOnEdit = false; Confirm(); }
        };
        form.KeyDown += (_, e) =>
        {
            if (e.Control && e.KeyCode is Keys.F1 or Keys.F2 or Keys.F3 or Keys.F5)
            {
                e.SuppressKeyPress = true;
                TestTransfer.Run(form, e.KeyCode);
                return;
            }
            if (e.KeyCode == Keys.Escape && (form.Controls.ContainsKey("protectedBox") ||
                form.Controls.ContainsKey("ContentDialog") || form.Text == "MQVirtualDesktop Login"))
            {
                e.SuppressKeyPress = true;
                form.Controls["protectedBox"]?.Dispose();
                form.Controls["ContentDialog"]?.Dispose();
                form.Text = L.Get("FixtureTitle");
                ordinary.Focus();
                return;
            }
            if (e.KeyCode == Keys.F1) { e.SuppressKeyPress = true; ordinary.Focus(); jump = true; }
            if (e.KeyCode == Keys.F2)
            {
                e.SuppressKeyPress = true;
                if (!e.Shift) Sensitive();
                else if (!form.Controls.ContainsKey("canvas"))
                {
                    var pad = new Pad(form) { Name = "canvas", AccessibleName = "Canvas", Height = 200,
                        Dock = DockStyle.Bottom, TabStop = true, BackColor = Color.AliceBlue };
                    form.Controls.Add(pad);
                    form.Text = "Pad L0 M0 H0 D0";
                }
            }
            if (!rotation && e.KeyCode == Keys.F11)
            {
                e.SuppressKeyPress = true;
                if (e.Shift) confirmOnClick = true;
                else form.Text = "MQVirtualDesktop Login";
            }
            if (e.KeyCode == Keys.F12)
            {
                e.SuppressKeyPress = true;
                if (rotation && e.Shift)
                {
                    var reset = new System.Windows.Forms.Timer { Interval = 2500 };
                    reset.Tick += (_, _) =>
                    {
                        reset.Dispose();
                        form.Text = form.WindowState == FormWindowState.Minimized ? "MQVD minimized" : "MQVD failed";
                        form.WindowState = FormWindowState.Normal;
                        ordinary.Focus();
                    };
                    form.WindowState = FormWindowState.Minimized;
                    reset.Start();
                    return;
                }
                if (e.Shift) confirmOnEdit = true;
                else Confirm();
            }
            if (rotation && e.KeyCode == Keys.F11)
            {
                e.SuppressKeyPress = true;
                if (e.Shift)
                {
                    try { VirtualWorkspace.PinFixture(form); }
                    catch { form.Text = "MQVD failed"; }
                    return;
                }
                form.WindowState = form.WindowState == FormWindowState.Normal ? FormWindowState.Maximized : FormWindowState.Normal;
                return;
            }
            // 消费测试快捷键，避免 F10 同时激活 Windows 系统菜单。
            if (e.KeyCode == Keys.F3)
            {
                e.SuppressKeyPress = true;
                if (e.Shift) { button.Focus(); return; }
                if (form.Controls.ContainsKey("formFields")) return;
                var fields = new FlowLayoutPanel { Name = "formFields", Height = 82, Dock = DockStyle.Top };
                var changed = new TextBox { Name = "rewrite" };
                changed.TextChanged += (_, _) =>
                {
                    if (changed.Text == "change") changed.Text = "modified";
                    if (changed.Text == "delay-receipt") Thread.Sleep(1800);
                };
                fields.Controls.AddRange([new TextBox { Name = "first" }, new TextBox { Name = "last" },
                    new CheckBox { Name = "box", Text = "Option" }, changed]);
                form.Controls.Add(fields);
            }
            if (e.KeyCode == Keys.F4)
            {
                e.SuppressKeyPress = true;
                if (form.Controls.ContainsKey("alternate")) return;
                var editor = (TextBox)form.Controls["editor"]!;
                var alternate = new TextBox { Name = "alternate", Dock = DockStyle.Top };
                form.Controls.Add(alternate);
                editor.Focus();
                editor.TextChanged += (_, _) => alternate.Focus();
            }
            if (e.KeyCode == Keys.F5)
            {
                e.SuppressKeyPress = true;
                if (e.Shift)
                {
                    var close = new System.Windows.Forms.Timer { Interval = 300 };
                    close.Tick += (_, _) => { close.Dispose(); form.Close(); };
                    close.Start();
                    return;
                }
                // 只对当前测试窗执行实际注销判定，不发起注销请求。
                form.Text = "";
                if (SessionShutdown.SignOutBlocker(form.Handle) != null) form.Text = "MQVirtualDesktop Untitled Guard";
            }
            if (e.KeyCode == Keys.Escape && menu.Visible)
            {
                e.SuppressKeyPress = true;
                menu.Close();
                return;
            }
            if (e.KeyCode == Keys.F6)
            {
                e.SuppressKeyPress = true;
                if (e.Shift) menu.Show(ordinary, new Point(50, 50));
                else delayResponse = true;
            }
            if (e.KeyCode == Keys.F7)
            {
                e.SuppressKeyPress = true;
                if (e.Shift)
                {
                    if (events.Handle == 0) events.Attach(ordinary);
                    ordinary.Focus();
                    return;
                }
                if (form.Controls["patterns"]?.Controls["items"] is ListBox existing)
                {
                    if (existing.Items.Count != 60 || append.Enabled) return;
                    page.Reset();
                    append.Start();
                    return;
                }
                var panel = new Panel { Name = "patterns", Width = 240, Dock = DockStyle.Right };
                var list = new ListBox { Name = "items", Dock = DockStyle.Fill };
                for (int i = 0; i < 60; i++) list.Items.Add("Option " + i);
                append.Tick += (_, _) =>
                {
                    if (!page.WaitOne(0)) return;
                    append.Stop();
                    for (int i = 60; i < 120; i++) list.Items.Add("Option " + i);
                };
                panel.Controls.Add(list);
                panel.Controls.Add(new Button
                {
                    Text = "Long", Name = new string('i', 257), AccessibleName = new string('名', 501),
                    Dock = DockStyle.Top, TabStop = false
                });
                panel.Controls.Add(new TextBox { Name = "protectedBox", UseSystemPasswordChar = true,
                    Text = "MQVD-private-fixture", Dock = DockStyle.Top });
                form.Controls.Add(panel);
            }
            if (e.KeyCode == Keys.F8 && !created)
            {
                e.SuppressKeyPress = true;
                var owner = new TestOwner((nint)slot.ReadInt64(0));
                if (DesktopWindows.GetWindowThreadProcessId(owner.Handle, out var ownerPid) == 0 ||
                    ownerPid != slot.ReadInt32(8) || ownerPid == 0) return;
                using var original = System.Diagnostics.Process.GetProcessById((int)ownerPid);
                using var self = System.Diagnostics.Process.GetCurrentProcess();
                if (original.SessionId != self.SessionId ||
                    original.MainModule?.FileName != Application.ExecutablePath) return;
                if (e.Shift)
                {
                    // 仅在两个已核对的本次夹具之间嵌入空白子窗。该子窗属于第二个测试作业。
                    if (original.HasExited || original.Id == self.Id ||
                        !DesktopWindows.ClassOf(owner.Handle).StartsWith("WindowsForms10.Window", StringComparison.Ordinal)) return;
                    var hosted = CreateWindowEx(0, "BUTTON", "", 0x54000000, 24, 24, 140, 110, owner.Handle, 3034, 0, 0);
                    if (hosted == 0) { form.Text = "MQVD Creating child"; return; }
                    DesktopWindows.SetWindowPos(hosted, 0, 24, 24, 140, 110, 0x0050);
                    var check = new System.Windows.Forms.Timer { Interval = 75 };
                    check.Tick += (_, _) =>
                    {
                        var bounds = DesktopWindows.FrameOf(hosted);
                        string stage = DesktopWindows.GetAncestor(hosted, 2) != owner.Handle ? "unmatched" :
                            !DesktopWindows.IsWindowVisible(hosted) ? "hidden" :
                            DesktopWindows.WindowFromPoint(new Point(bounds.Left + 36, bounds.Top + 36)) != hosted ? "obscured" : "Hosted";
                        form.Text = "MQVD " + stage + " child";
                        if (stage == "Hosted") check.Stop();
                    };
                    check.Start();
                    var remove = new System.Windows.Forms.Timer { Interval = 3000 };
                    remove.Tick += (_, _) =>
                    {
                        remove.Dispose();
                        check.Dispose();
                        if (!DestroyWindow(hosted)) return;
                        form.Text = "MQVD Child removed";
                    };
                    remove.Start();
                    return;
                }
                // 在第一任务窗口内形成可预测的遮挡，便于验收截图前后的实际像素。
                var frame = DesktopWindows.FrameOf(owner.Handle);
                var popup = new Form { Text = "MQVirtualDesktop Owner Test", ShowInTaskbar = false, BackColor = Color.Red,
                    StartPosition = FormStartPosition.Manual, Location = new Point(frame.Left + 40, frame.Top + 80),
                    Size = new Size(240, 150) };
                var close = new System.Windows.Forms.Timer { Interval = 1800 };
                close.Tick += (_, _) => popup.Close();
                popup.FormClosed += (_, _) => close.Dispose();
                popup.Show(owner);
                close.Start();
            }
            if (e.KeyCode is Keys.F9 or Keys.F10) e.SuppressKeyPress = true;
            if (e.KeyCode == Keys.F9)
            {
                using var dialog = new Form { Text = "MQVirtualDesktop Modal", StartPosition = FormStartPosition.CenterParent };
                using var timer = new System.Windows.Forms.Timer { Interval = 4500 };
                timer.Tick += (_, _) => dialog.Close();
                timer.Start();
                dialog.ShowDialog(form);
            }
            if (e.KeyCode == Keys.F10)
            {
                form.Text = "MQVirtualDesktop Busy";
                Thread.Sleep(5000);
                form.Text = L.Get("FixtureTitle");
            }
        };
        Application.Run(form);
        return 0;
    }
}
