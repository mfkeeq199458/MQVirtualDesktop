using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Input;
using System.Windows.Shell;
using System.Windows.Threading;
using Microsoft.Win32;
using InputKey = System.Windows.Input.Key;

namespace MQVirtualDesktop;

sealed partial class Picture : DeskWindow
{
    readonly PreviewRate rate = new();
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(67) };
    readonly string launch;
    readonly int connection;
    PreviewImage? previous;
    bool fetching, closed, busy;
    int? observedVersion;
    AgentClient? reading;
    int generation;
    string? monitor;
    readonly PreviewZoom zoom;
    bool pinned;
    bool closeOnExit;
    Rectangle restoreBounds;
    bool wasMaximized;
    double captionHeight;
    public string Key { get; }
    internal Rectangle SavedBounds { get; private set; }

    public Picture(string key, string caption, string launch, int connection, string? monitor, bool pinned = true,
        int slot = 1, Rectangle saved = default, PreviewZoom.Position? initialZoom = null)
    {
        Key = key;
        this.launch = launch;
        this.connection = connection;
        this.pinned = pinned;
        closeOnExit = monitor != null;
        InitializeComponent();
        WindowPresence.Track(this, launch);
        zoom = new PreviewZoom(Viewport, View, Percent, Toggle);
        if (initialZoom is { } position) zoom.Restore(position);
        Topmost = pinned;
        ShowActivated = !pinned;
        WindowControls.Visibility = pinned ? Visibility.Collapsed : Visibility.Visible;
        PinClose.Visibility = pinned ? Visibility.Visible : Visibility.Collapsed;
        if (!pinned) { Width = 960; Height = 620; }
        SetCaption(caption);
        ContentRendered += (_, _) =>
        {
            if (closed || timer.IsEnabled) return;
            SystemEvents.DisplaySettingsChanged += Changed;
            if (monitor != null) Expand(monitor, activate: false);
            else
            {
                var bounds = saved.IsEmpty ? BoundsOfWindow() : saved;
                if (!bounds.IsEmpty)
                {
                    var work = Screen.FromRectangle(bounds).WorkingArea;
                    var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this);
                    var minimum = new System.Drawing.Size((int)Math.Ceiling(MinWidth * dpi.DpiScaleX),
                        (int)Math.Ceiling(MinHeight * dpi.DpiScaleY));
                    MoveTo(saved.IsEmpty ? Cascade(bounds, work, slot, minimum) : Clamp(bounds, work));
                }
            }
            if (closed) return;
            timer.Start();
            Refresh(this, EventArgs.Empty);
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == InputKey.Escape)
            {
                if (!e.IsRepeat)
                {
                    if (this.monitor != null) ExitFullScreen();
                    else Close();
                }
            }
            else if (e.Key == InputKey.F11 && Keyboard.Modifiers == ModifierKeys.None)
            {
                if (!e.IsRepeat) Toggle();
            }
            else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key is InputKey.D0 or InputKey.NumPad0) zoom.Reset();
            else return;
            e.Handled = true;
        };
        timer.Tick += Refresh;
        LocationChanged += (_, _) => RememberBounds();
        SizeChanged += (_, _) => RememberBounds();
        IsVisibleChanged += (_, _) => { if (!IsVisible) Clear(); };
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized) Clear();
            else Refresh(this, EventArgs.Empty);
        };
        Closed += (_, _) =>
        {
            closed = true;
            timer.Stop();
            SystemEvents.DisplaySettingsChanged -= Changed;
            Clear();
        };
    }

    void SetCaption(string caption)
    {
        var title = caption + "   ·   " + L.Get("ReadOnly");
        if (Title != title) Title = Subject.Text = title;
    }

    internal void Observe(string caption, int version, bool suspended, bool running = false)
    {
        bool wake = running && !busy;
        busy = running;
        SetCaption(caption);
        // 首帧返回前 previous 仍为空，也要作废旧版本的在途请求。
        if (suspended || observedVersion is int last && last != version ||
            previous != null && previous.Version != version) Clear();
        observedVersion = version;
        if (wake && !suspended && timer.IsEnabled) Refresh(this, EventArgs.Empty);
    }

    void Clear()
    {
        generation++;
        reading?.Dispose();
        reading = null;
        previous = null;
        rate.Reset();
        View.Source = null;
        zoom.Reset();
        Hint.Text = L.Get("WaitingPreview");
        Status.Text = "";
        Hint.Visibility = Visibility.Visible;
    }

    // 先确认任务身份与公开状态，再决定等候布局还是采集。身份不明时不能沿用旧图。
    internal static int? ReadyVersion(JsonObject status, string key, string launch, int connection)
    {
        int version = PreviewImage.PublicVersion(status, key, launch, connection) ?? throw new IOException();
        return (bool?)status["resizing"] == true || (bool?)status["scaling"] == true ? null : version;
    }

    async void Refresh(object? sender, EventArgs e)
    {
        if (closed || fetching || !IsVisible || WindowState == WindowState.Minimized) return;
        fetching = true;
        long started = Environment.TickCount64;
        int current = generation;
        var client = reading ??= new AgentClient(launch, connection);
        bool Current() => !closed && current == generation && IsVisible && WindowState != WindowState.Minimized;
        Task<int?> Check() => Task.Run(() => ReadyVersion(client.Call(new() { ["op"] = "ping" }), Key, launch, connection));
        try
        {
            var version = await Check();
            if (!Current()) return;
            if (version == null || previous != null && previous.Version != version)
            {
                Clear();
                return;
            }
            var prior = previous;
            PreviewImage? image;
            string kind;
            try { (image, kind) = await Task.Run(() => PreviewImage.Read(client, Key, "detail", prior)); }
            catch (IOException)
            {
                // 仅在确认布局调整或版本变化时等待新帧，其他读取异常直接关闭。
                if (!Current()) return;
                var latest = await Check();
                if (!Current()) return;
                if (latest == version) throw;
                Clear();
                return;
            }
            if (!Current()) return;
            var status = await Task.Run(() => client.Call(new() { ["op"] = "ping" }));
            if (!Current()) return;
            var after = ReadyVersion(status, Key, launch, connection);
            // 管理器最小化后，独立预览仍根据自己的状态回包恢复或降低刷新率。
            busy = (bool?)status["tasks"]?.AsArray().FirstOrDefault(t => (string?)t?["key"] == Key)?["busy"] == true;
            if (after != version) { Clear(); return; }
            if (image != null && (image.Version != version || image.Connection != connection)) throw new IOException();
            if (!rate.Accept(kind))
            {
                Clear();
                Hint.Text = L.Get("CaptureFailed");
                return;
            }
            if (image == null)
            {
                timer.Interval = TimeSpan.FromMilliseconds(kind == "inactive" ? 500 : 150);
                Status.Text = L.Get(kind == "inactive" ? "Inactive" : kind == "retry" ? "FramePaused" : "Running") + "  " + Manager.At(previous);
                Hint.Text = L.Get(kind == "inactive" ? "InactiveFrame" : kind == "retry" ? "WaitingPreview" : "WaitingForIdle");
                return;
            }
            bool changed = previous?.Id != image.Id || previous.Cursor != image.Cursor;
            timer.Interval = rate.Next(changed || busy, Environment.TickCount64 - started);
            if (changed) View.Source = image.WithPointer();
            previous = image;
            Hint.Visibility = Visibility.Collapsed;
            Status.Text = L.Get(kind == "unchanged" ? "Still" : "ReadOnly") + "  " + Manager.At(image);
        }
        catch { if (Current()) { Clear(); Close(); } }
        finally { fetching = false; }
    }

    internal static Rectangle Clamp(Rectangle bounds, Rectangle work)
    {
        int width = Math.Min(bounds.Width, work.Width), height = Math.Min(bounds.Height, work.Height);
        return new(Math.Clamp(bounds.X, work.X, work.Right - width), Math.Clamp(bounds.Y, work.Y, work.Bottom - height), width, height);
    }

    internal static Rectangle Cascade(Rectangle bounds, Rectangle work, int slot, System.Drawing.Size minimum)
    {
        var area = Clamp(bounds, work);
        area.Width = Math.Min(area.Width, Math.Max(minimum.Width, work.Width - 3 * Math.Min(48, work.Width / 24)));
        area.Height = Math.Min(area.Height, Math.Max(minimum.Height, work.Height - 3 * Math.Min(40, work.Height / 24)));
        int index = Math.Clamp(slot - 1, 0, 3);
        int dx = Math.Min(48, (work.Width - area.Width) / 3);
        int dy = Math.Min(40, (work.Height - area.Height) / 3);
        area.X = work.X + (work.Width - area.Width - 3 * dx) / 2 + index * dx;
        area.Y = work.Y + (work.Height - area.Height - 3 * dy) / 2 + index * dy;
        return area;
    }

    Rectangle BoundsOfWindow()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        return hwnd != 0 && DesktopWindows.GetWindowRect(hwnd, out var rect) &&
            rect.Right > rect.Left && rect.Bottom > rect.Top
            ? Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom) : Rectangle.Empty;
    }

    void RememberBounds()
    {
        if (closed || closeOnExit || monitor != null || !IsVisible || WindowState != WindowState.Normal) return;
        var bounds = BoundsOfWindow();
        if (!bounds.IsEmpty) SavedBounds = bounds;
    }

    void Changed(object? sender, EventArgs e)
    {
        if (!Dispatcher.HasShutdownStarted) Dispatcher.BeginInvoke(Place);
    }

    void ToggleView(object sender, RoutedEventArgs e) => Toggle();

    void Toggle()
    {
        if (monitor != null) ExitFullScreen();
        else Expand(Screen.FromHandle(new WindowInteropHelper(this).Handle).DeviceName);
    }

    internal void Expand(string device, bool activate = true)
    {
        if (closed) return;
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        if (monitor == null)
        {
            wasMaximized = WindowState == WindowState.Maximized;
            WindowState = WindowState.Normal;
            // 还原时包含可调整大小的透明边缘，避免反复切换导致窗口逐次缩小。
            restoreBounds = BoundsOfWindow();
            if (restoreBounds.IsEmpty) { if (closeOnExit) Close(); return; }
            monitor = device;
            var chrome = WindowChrome.GetWindowChrome(this);
            captionHeight = chrome.CaptionHeight;
            chrome.CaptionHeight = 0;
            TitleBar.Visibility = Visibility.Collapsed;
            FullControls.Visibility = Visibility.Visible;
            Main.BorderThickness = new Thickness(0);
            ResizeMode = ResizeMode.NoResize;
            pinned = Topmost;
            Topmost = true;
        }
        monitor = device;
        Place();
        if (activate && !closed) Activate();
    }

    void ExitFullScreen(bool displayLost = false)
    {
        if (closeOnExit && !displayLost) { Close(); return; }
        closeOnExit = false;
        monitor = null;
        Topmost = pinned;
        ResizeMode = ResizeMode.CanResize;
        WindowChrome.GetWindowChrome(this).CaptionHeight = captionHeight;
        Main.ClearValue(System.Windows.Controls.Border.BorderThicknessProperty);
        TitleBar.Visibility = Visibility.Visible;
        FullControls.Visibility = Visibility.Collapsed;
        var work = Screen.FromRectangle(restoreBounds).WorkingArea;
        MoveTo(Clamp(restoreBounds, work));
        if (!closed && wasMaximized) WindowState = WindowState.Maximized;
    }

    void Place()
    {
        if (closed) return;
        if (monitor != null)
        {
            var display = Screen.AllScreens.FirstOrDefault(s => s.DeviceName == monitor);
            if (display == null) ExitFullScreen(displayLost: true);
            else MoveTo(display.Bounds);
        }
        else if (WindowState == WindowState.Normal)
        {
            var bounds = BoundsOfWindow();
            if (!bounds.IsEmpty) MoveTo(Clamp(bounds, Screen.FromRectangle(bounds).WorkingArea));
        }
    }

    void MoveTo(Rectangle bounds)
    {
        if (!DesktopWindows.SetWindowPos(new WindowInteropHelper(this).Handle, 0, bounds.Left, bounds.Top,
            bounds.Width, bounds.Height, 0x0014)) { Close(); return; } // 保留所在层级，不抢焦点。
        RememberBounds();
    }
}
