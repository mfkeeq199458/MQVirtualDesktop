using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Button = System.Windows.Controls.Button;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using Brush = System.Windows.Media.Brush;

namespace MQVirtualDesktop;

sealed partial class Manager : DeskWindow
{
    static readonly TimeSpan StatusInterval = TimeSpan.FromMilliseconds(1500);
    readonly PreviewRate previewRate = new();
    static readonly TimeSpan IdleInterval = TimeSpan.FromMilliseconds(500);
    readonly DispatcherTimer timer = new() { Interval = StatusInterval };
    PreviewImage? lastPreview;
    AgentClient? previewPipe;
    readonly DispatcherTimer frameTimer = new() { Interval = IdleInterval };
    bool readingFrame, previewBusy;
    Task poll = Task.CompletedTask;
    string frameStatus = "ReadOnly";
    bool updatingList, changing, closed, openWhenReady, firstRun, signingOut;
    DesktopOptions options = new();
    readonly bool drawerOnly;
    long startingUntil, signingOutUntil;
    int signingOutAttempt;
    (int Session, long Started, string? Launch, int Generation)? connection;
    readonly PreviewZoom previewZoom;
    string? previewKey, lastWarning, connectionError;
    bool rotation, settingControls, cleanupBlocked;
    JsonObject? displayedHost;
    string? measuredCanvas;
    (string Launch, string Key, string Id)? reminder;
    int frameVersion;

    sealed record Row(string Key, int Slot, string? App, string? Request, bool Manual, bool Detached, bool Paused, bool Busy,
        string Summary, string Detail, string State, Brush Color, string? RequestId, bool Private, int Version,
        string QueueText, string History, bool OnDesktop, bool Hidden = false, bool ConnectionOnly = false, bool Ending = false, bool CleanupPending = false)
    {
        public Visibility TabVisibility => Hidden ? Visibility.Collapsed : Visibility.Visible;
        public string Tab => Slot + "   " + Name;
        public string TabState => OnDesktop ? State + " · " + L.Get("ActiveDesktop") : State;
        public string Title => L.Format("AreaName", Slot);
        public string Name => App ?? Title;
        public string Caption => App == null ? Title : Title + "  ·  " + App;
        public override string ToString() => Caption + "  ·  " + State;
    }

    public Manager(string? launch = null, string? taskKey = null, string? requestId = null, string? entry = null)
    {
        if (launch != null && taskKey != null && requestId != null)
        {
            reminder = (launch, taskKey, requestId);
            ShowActivated = false;
        }
        InitializeComponent();
        WindowPresence.Track(this);
        previewZoom = new PreviewZoom(PreviewViewport, FrameImage, PreviewPercent, ExpandTask);
        Rotate.IsEnabled = VirtualWorkspace.Supported;
        if (!Rotate.IsEnabled)
        {
            RotateHint.Text = L.Get("LayoutUnavailable");
            Rotate.ToolTip = L.Get("RotationUnsupported");
            ToolTipService.SetShowOnDisabled(Rotate, true);
        }
        drawerOnly = entry is "apps" or "settings";
        firstRun = entry == null;
        rotation = Rotate.IsEnabled;
        if (entry != null)
        {
            var saved = DesktopOptions.Read();
            options = saved ?? new();
            firstRun = saved == null || saved.SetupPending;
            rotation = options.Rotation && Rotate.IsEnabled;
            FirstAuto.IsChecked = options.AutoOpen;
            if (!Rotate.IsEnabled && options.Rotation) Notify(L.Get("ModeHelp"));
            openWhenReady = entry is "open" or "restore";
            ContentRendered += (_, _) =>
            {
                if (entry is "apps" or "settings") ShowOptions(entry == "apps" ? AppsButton : OptionButton, new());
                if (entry == "ai") CopyCommand(this, new());
                if (entry == "open" && !firstRun && saved?.AutoOpen == true && !HostState.IsAlive(Common.State.Read()) &&
                    Common.NoChild() && !Common.SeatReserved()) StartHost(StartButton, new());
            };
        }
        Display(null, null);
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible) ForgetImages(closePicture: false);
            else if (timer.IsEnabled) RefreshNow();
        };
        timer.Tick += RefreshNow;
        frameTimer.Tick += RefreshFrame;
        ContentRendered += (_, _) => { timer.Start(); RefreshNow(); };
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized) ForgetImages(closePicture: false);
            else RefreshNow();
        };
        Closed += (_, _) => { closed = true; timer.Stop(); Confirmation.Cancel(); ForgetImages(); };
    }

    void Shortcut(object sender, KeyEventArgs e)
    {
        if (Confirmation.Visibility == Visibility.Visible) return;
        if (e.Key == Key.Escape)
        {
            if (Activity.IsVisible) HideActivity(this, e);
            else if (OptionsDrawer.IsVisible) CloseDrawer(this, e);
            else Dismiss(this, e);
        }
        else if (e.Key == Key.F5) RefreshNow();
        else if (PreviewViewport.IsVisible && !OptionsDrawer.IsVisible && !Activity.IsVisible &&
            e.Key == Key.F11 && Keyboard.Modifiers == ModifierKeys.None && !e.IsRepeat) ExpandTask();
        else if (PreviewViewport.IsVisible && !OptionsDrawer.IsVisible && !Activity.IsVisible &&
            Keyboard.Modifiers == ModifierKeys.Control && e.Key is Key.D0 or Key.NumPad0) previewZoom.Reset();
        else if (e.Key == Key.Tab && !OptionsDrawer.IsVisible && !Activity.IsVisible &&
            Keyboard.Modifiers is ModifierKeys.Control or (ModifierKeys.Control | ModifierKeys.Shift))
            CycleTask(Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
        else if (Keyboard.Modifiers == ModifierKeys.Control && !changing && !OptionsDrawer.IsVisible && !Activity.IsVisible &&
            e.Key is >= Key.D1 and <= Key.D4 or >= Key.NumPad1 and <= Key.NumPad4)
        {
            int slot = e.Key - (e.Key >= Key.NumPad1 ? Key.NumPad0 : Key.D0);
            if (Tasks.Items.Cast<Row>().FirstOrDefault(r => r.Slot == slot) is not { } row) return;
            ChooseTask(row.Key);
        }
        else return;
        e.Handled = true;
    }

    void ShowOptions(object sender, RoutedEventArgs e)
    {
        StopPreview();
        SettingsNotice.Visibility = Visibility.Collapsed;
        OptionsDrawer.Visibility = Visibility.Visible;
        bool apps = sender == AppsButton;
        DrawerTitle.Text = L.Get(apps ? "Apps" : "Options");
        AppPanel.Visibility = apps ? Visibility.Visible : Visibility.Collapsed;
        GeneralPanel.Visibility = apps ? Visibility.Collapsed : Visibility.Visible;
        PreferencesScroll.ScrollToTop();
        if (apps) LoadAllowed();
        else
        {
            if (DesktopOptions.Read() is { } latest) options = options with { KeepAwake = latest.KeepAwake };
            KeepAwake.IsChecked = options.KeepAwake;
            AutoOpen.IsChecked = firstRun ? FirstAuto.IsChecked : options.AutoOpen;
            Resolution.SelectedIndex = options.Width > 0 ? 1 : 0;
            Canvas size;
            try { size = options.Initial(); }
            catch (InvalidOperationException) { size = Canvas.For("single"); }
            PixelWidth.Text = size.Width.ToString();
            PixelHeight.Text = size.Height.ToString();
            LanguageChoice.SelectedIndex = options.Language switch { "zh" => 1, "en" => 2, _ => 0 };
            VersionText.Text = L.Format("SoftwareVersion", FileVersionInfo.GetVersionInfo(typeof(Manager).Assembly.Location).ProductVersion);
        }
        Done.Focus();
    }

    void OpenLog(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!File.Exists(SessionLog.FileName)) throw new IOException(L.Get("NoLog"));
            Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "notepad.exe"))
                { ArgumentList = { SessionLog.FileName } })?.Dispose();
        }
        catch (Exception ex) { SettingsResult.Text = ex.Message; SettingsNotice.Visibility = Visibility.Visible; }
    }

    void CloseDrawer(object sender, RoutedEventArgs e)
    {
        if (OptionsDrawer.Visibility == Visibility.Visible && GeneralPanel.Visibility == Visibility.Visible)
        {
            int w = 0, h = 0;
            if (Resolution.SelectedIndex == 1 && (!int.TryParse(PixelWidth.Text, out w) ||
                !int.TryParse(PixelHeight.Text, out h) || !DesktopOptions.Valid(w, h)))
            {
                SettingsResult.Text = L.Get("InvalidSize");
                SettingsNotice.Visibility = Visibility.Visible;
                return;
            }
            var next = new DesktopOptions(AutoOpen.IsChecked == true, options.Rotation, w, h,
                LanguageChoice.SelectedIndex switch { 1 => "zh", 2 => "en", _ => null }, KeepAwake.IsChecked == true, options.SetupPending);
            try
            {
                if (firstRun && next.KeepAwake != options.KeepAwake)
                {
                    // MCP 可先于管理器启动。仅保存开关不会跳过首次启动确认。
                    var prior = new DesktopOptions(KeepAwake: options.KeepAwake, SetupPending: true);
                    var saved = (prior with { KeepAwake = next.KeepAwake }).SaveChanges(prior);
                    next = next with { SetupPending = saved.SetupPending };
                }
                else if (!firstRun && next != options) next = next.SaveChanges(options);
                options = next;
                FirstAuto.IsChecked = next.AutoOpen;
            }
            catch (Exception ex) { SettingsResult.Text = ex.Message; SettingsNotice.Visibility = Visibility.Visible; return; }
        }
        OptionsDrawer.Visibility = Visibility.Collapsed;
        if (drawerOnly && !changing) { Close(); return; }
        SelectTask();
        if (previewKey != null) RefreshSelection();
        if (sender != AppStart) OptionButton.Focus();
    }

    async void ShowDiagnostics(object sender, RoutedEventArgs e)
    {
        Diagnosis.IsEnabled = false;
        try
        {
            var report = await Task.Run(Doctor.Check);
            if (!closed) new Diagnostics(report) { Owner = this }.ShowDialog();
        }
        catch { Notify(L.Get("DoctorUnknown")); }
        finally { Diagnosis.IsEnabled = true; }
    }

    void Notify(string message)
    {
        NoticeText.Text = message;
        ReviewSignOut.Visibility = message.StartsWith(L.Get("NotIdle"), StringComparison.Ordinal) ||
            SessionShutdown.IsNotice(message) ? SignOut.Visibility : Visibility.Collapsed;
        NoticeScroll.ScrollToTop();
        Notice.Visibility = Visibility.Visible;
    }

    void ReviewWindows(object sender, RoutedEventArgs e) => Perform("review_signout");

    void Dismiss(object sender, RoutedEventArgs e) => Notice.Visibility = Visibility.Collapsed;

    async void ChangeLoginData(object sender, RoutedEventArgs e)
    {
        SettingsNotice.Visibility = Visibility.Collapsed;
        try
        {
            if (sender == Restore)
            {
                using var guard = new Mutex(true, Common.HostMutex, out bool available);
                if (!available) SettingsResult.Text = L.Get("Busy");
                else
                {
                    var selection = StartupSelection.Current();
                    var entries = new AgentStartup();
                    if (!selection.Pending && !entries.Pending) SettingsResult.Text = L.Get("NoPending");
                    else if (await Confirmation.Ask(MainView, L.Get("RestoreStartup"), L.Get("ConfirmRestore"),
                        L.Get("RestoreAction")) && !closed)
                    {
                        if (!entries.Recover()) SettingsResult.Text = L.Get("AgentPending");
                        else SettingsResult.Text = L.Get(selection.Restore() ? "RestoredStartup" : "PendingStartup");
                    }
                    else return;
                }
            }
            else if (sender == Forget)
            {
                if (!await Confirmation.Ask(MainView, L.Get("Forget"), L.Get("ConfirmForget"),
                    L.Get("ForgetAction"), true) || closed) return;
                SignInStore.Current.Delete();
                SettingsResult.Text = L.Get("Forgotten");
            }
            else return;
        }
        catch (Exception error) { SettingsResult.Text = error.Message; }
        SettingsNotice.Visibility = Visibility.Visible;
        SettingsNotice.ScrollToTop();
    }

    internal Action<string> WriteMcpConfig { private get; init; } = System.Windows.Clipboard.SetText;

    static string McpConfigJson()
    {
        var command = Path.Combine(AppContext.BaseDirectory, "MQVirtualDesktop.exe");
        var path = System.Text.Json.JsonSerializer.Serialize(command, new System.Text.Json.JsonSerializerOptions
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });
        return $$"""
            {
              "command": {{path}},
              "args": ["mcp"]
            }
            """;
    }

    void CopyMcpConfig(object sender, RoutedEventArgs e)
    {
        try
        {
            WriteMcpConfig(McpConfigJson());
            SettingsResult.Text = L.Get("Copied");
        }
        catch (System.Runtime.InteropServices.COMException) { SettingsResult.Text = L.Get("CopyFailed"); }
        SettingsNotice.Visibility = Visibility.Visible;
    }

    async void CopyCommand(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Windows.Clipboard.SetText(L.Get("McpInstructions"));
            CopyNext.Content = CopyText.Text = L.Get("Copied");
            await Task.Delay(1600);
            if (closed) return;
            CopyText.Text = L.Get("CopySkill");
            CopyNext.Content = L.Get("NextCommand");
        }
        catch (System.Runtime.InteropServices.COMException) { Notify(L.Get("CopyFailed")); }
    }

    async void StartHost(object sender, RoutedEventArgs e)
    {
        if (signingOut || changing || Environment.TickCount64 < startingUntil || connection != null) return;
        if (!LocalSession.CurrentUnlocked()) { CloseDrawer(sender, e); Notify(L.Get("ParentLocked")); return; }
        changing = true;
        CloseDrawer(sender, e);
        try
        {
            if (OptionsDrawer.Visibility == Visibility.Visible) return;
            options = options with { Rotation = rotation, AutoOpen = firstRun ? FirstAuto.IsChecked == true : options.AutoOpen };
            _ = options.Initial();
            var report = await Task.Run(Doctor.Check);
            if (closed) return;
            if (report.State == "ChildSessionsDisabled")
            {
                int code = ChildEnable.Request();
                if (code != 0) { Notify(L.Get(code == 2 ? "EnableCancelled" : "EnableFailed")); return; }
                report = await Task.Run(Doctor.Check);
                if (closed) return;
            }
            if (!report.CanStart) { Notify(report.Advice); return; }
            if (report.Warning != null && (!await Confirmation.Ask(MainView, L.Get("Prerequisites"),
                report.Warning ?? report.Advice, L.Get("ContinueOnce")) || closed)) return;
            if (!LocalSession.CurrentUnlocked()) { Notify(L.Get("ParentLocked")); return; }
            if (!Common.NoChild() || Common.SeatReserved()) { Notify(L.Get("DoctorBusy")); return; }
            if (firstRun) options = (options with { SetupPending = false }).SaveChanges(new(KeepAwake: options.KeepAwake, SetupPending: true));
            firstRun = false;
            Process.Start(System.Windows.Forms.Application.ExecutablePath, HostArguments((Button)sender))?.Dispose();
            openWhenReady = true;
            Dismiss(sender, e);
            lastWarning = null;
            startingUntil = Environment.TickCount64 + 6000;
            Display(new() { ["state"] = "connecting" }, null);
        }
        catch (Exception ex) { Notify(L.Get("ConnectError") + ex.Message); }
        finally
        {
            changing = false;
        }
    }

    internal string HostArguments(Button method)
    {
        string mode = method == ManualButton ? " --sign-in" : method == Saved ? " --saved" :
            method == Fallback ? " --fallback" : "";
        return "host" + mode + " --skip-startup --adaptive" + (rotation ? " --rotation" : "");
    }

    void ChangeMode(object sender, RoutedEventArgs e)
    {
        if (settingControls || !IsInitialized) return;
        bool rotate = sender == Rotate;
        if (connection == null)
        {
            rotation = rotate;
            if (!firstRun && options.Rotation != rotate)
            {
                try { options = (options with { Rotation = rotate }).SaveChanges(options); }
                catch (Exception error) { Notify(error.Message); }
            }
        }
        else if (rotation != rotate) Perform(rotate ? "rotation" : "parallel");
    }

    void RefreshNow(object? sender = null, EventArgs? e = null)
    {
        if (changing || closed || !IsVisible || WindowState == WindowState.Minimized || !poll.IsCompleted) return;
        poll = RefreshState();
    }

    async Task RefreshState()
    {
        try
        {
            var state = Common.State.Read();
            var live = HostState.IsAlive(state);
            if (!live || (int?)state?["shutdownAttempt"] == signingOutAttempt && SessionShutdown.IsNotice((string?)state?["detail"]))
                signingOutUntil = 0;
            if (Environment.TickCount64 < signingOutUntil)
            {
                Display(new() { ["state"] = "signing-out", ["testing"] = (bool?)state?["testing"] }, null);
                return;
            }
            if (!live || (string?)state?["state"] != "logged-in")
            {
                if (live) startingUntil = 0;
                bool starting = !live && Environment.TickCount64 < startingUntil;
                if (!live && !starting) openWhenReady = false;
                Display(live ? state : starting ? new() { ["state"] = "connecting" } : null, null);
                if (!starting && (string?)state?["state"] is "error" or "ended" && (string?)state["detail"] is { } error &&
                    lastWarning != error && (error != L.Get("SessionEnded") || signingOutUntil > 0))
                    Notify(lastWarning = error);
                return;
            }
            startingUntil = 0;
            using var client = new AgentClient((string?)state!["launchId"], (int)state["connection"]!);
            var reply = await Task.Run(() => client.Call(new() { ["op"] = "ping" }));
            if (closed || !IsVisible || WindowState == WindowState.Minimized) return;
            if ((bool?)reply["ok"] != true || (int?)reply["session"] != (int?)state["childSession"] ||
                (string?)reply["launchId"] != (string?)state["launchId"] || (int?)reply["connection"] != (int?)state["connection"] ||
                (bool?)reply["available"] != true)
                throw new IOException(L.Get("AgentInvalid"));
            Display(state, reply);
            if (openWhenReady && !changing && !signingOut && !OptionsDrawer.IsVisible && ControlDesktop.IsVisible &&
                (string?)state["detail"] != L.Get("ParentConflict"))
            {
                openWhenReady = false;
                try
                {
                    await OpenControl(state);
                    if (!closed && !OptionsDrawer.IsVisible) Close();
                }
                catch (Exception error) { Notify(error.Message); }
                return;
            }
            if (Tasks.Items.Count != 0 || (string?)state["detail"] == L.Get("ParentConflict")) openWhenReady = false;
            if (desktopView is { } view)
            {
                if (view.WindowState != WindowState.Minimized) await ReadDesktop(client, view);
                return;
            }
            timer.Interval = Tasks.Items.Count == 0 ? StatusInterval : TimeSpan.FromMilliseconds(250);
            bool busy = Tasks.SelectedItem is Row { Busy: true };
            bool wake = busy && !previewBusy;
            previewBusy = busy;
            if (!frameTimer.IsEnabled || wake) RefreshFrame();
        }
        catch (Exception ex)
        {
            if (closed) return;
            var host = Common.State.Read();
            Display(HostState.IsAlive(host) && CanSignOut(host) ? host : new() { ["state"] = "connecting" }, null);
            if (connectionError != ex.Message) Notify(connectionError = ex.Message);
        }
    }

    // 状态与图像分别轮询。慢截图不会阻止任务切换、隐私撤销或清屏。
    async void RefreshFrame(object? sender = null, EventArgs? e = null)
    {
        if (readingFrame || changing || closed || !IsVisible || WindowState == WindowState.Minimized ||
            previewSuspended || desktopView != null || Activity.IsVisible || OptionsDrawer.IsVisible ||
            connection is not { Launch: string launch } source || displayedHost is not { } state ||
            (overview ? Tasks.Items.Count == 0 : previewKey == null)) return;
        readingFrame = true;
        frameTimer.Stop();
        long started = Environment.TickCount64;
        int revision = frameVersion;
        var client = previewPipe ??= new AgentClient(launch, source.Generation);
        try
        {
            if (overview) { await ReadOverview(client, state); return; }
            if (previewKey == null || Tasks.SelectedItem is not Row row || row.Key != previewKey) return;
            if (row.Busy && activeDesktop == row.Key) activate = null;
            if (row.Busy && activate == row.Key)
            {
                frameTimer.Interval = TimeSpan.FromMilliseconds(150);
                return;
            }
            try
            {
                var previous = lastPreview;
                bool userSwitch = activate == row.Key;
                if (rotation && activeDesktop != row.Key && !userSwitch)
                {
                    if (previous != null) UpdateFrameDetail(row, "Inactive");
                    else PreviewHint.Text = L.Get(PreviewRate.Hint(rotation, activeDesktop == row.Key, userSwitch, row.Busy));
                    frameTimer.Interval = IdleInterval;
                    return;
                }
                var (image, kind) = await Task.Run(() =>
                {
                    var detail = PreviewImage.Read(client, row.Key, "detail", previous, userSwitch);
                    var check = client.Call(new() { ["op"] = "ping" });
                    if (Picture.ReadyVersion(check, row.Key, launch, source.Generation) != row.Version)
                        throw new IOException(L.Get("TaskStopped"));
                    return detail;
                });
                if (revision != frameVersion || previewSuspended || overview ||
                    Tasks.SelectedItem is not Row current || current.Key != row.Key || current.Version != row.Version) return;
                // 在途被动取图可能晚于任务切换或激活请求。不能覆盖较新的状态提示。
                if (!userSwitch && rotation && (activeDesktop != row.Key || activate == row.Key)) return;
                if (!previewRate.Accept(kind)) throw new IOException(L.Get("CaptureFailed"));
                if (image == null)
                {
                    if (kind == "inactive" && !userSwitch) activeDesktop = null;
                    PreviewHint.Text = L.Get(kind == "busy" ? "WaitingForIdle" :
                        PreviewRate.Hint(rotation, activeDesktop == row.Key, userSwitch, current.Busy));
                    if (previous != null) UpdateFrameDetail(row, kind == "inactive" ? "Inactive" : "FramePaused");
                    frameTimer.Interval = kind == "inactive" ? IdleInterval : TimeSpan.FromMilliseconds(150);
                    return;
                }
                if (image.Version != row.Version || image.Connection != connection?.Generation) { StopPreview(); return; }
                if (userSwitch) { activate = null; activeDesktop = row.Key; RefreshNow(); }
                bool changed = previous?.Id != image.Id || previous.Cursor != image.Cursor;
                frameTimer.Interval = previewRate.Next(changed || current.Busy, Environment.TickCount64 - started);
                ShowFrame(row.Key, !changed && FrameImage.Source != null ? FrameImage.Source : image.WithPointer(), image, !changed);
            }
            catch (Exception ex)
            {
                if (closed || revision != frameVersion) return;
                StopPreview();
                PreviewHint.Text = ex.Message;
            }
        }
        catch (Exception ex)
        {
            if (closed || revision != frameVersion) return;
            ForgetImages();
            Notify(ex.Message);
        }
        finally
        {
            readingFrame = false;
            if (!closed && (overview || previewKey != null) && timer.IsEnabled)
            {
                // 切换任务时旧请求可能刚退出，下一次只读取当前选中的任务。
                if (revision != frameVersion) frameTimer.Interval = TimeSpan.FromMilliseconds(10);
                frameTimer.Start();
            }
        }
    }

    // 一个快照同时更新标题、模式、任务和诊断。计数和分区模式分开，单个可用区域也可以是并行模式。
    internal void Display(JsonObject? state, JsonObject? reply)
    {
        bool offline = state == null, connected = reply != null;
        bool waiting = !offline && !connected;
        bool cleanupOnly = (bool?)state?["cleanupOnly"] == true || (bool?)reply?["cleanupOnly"] == true;
        if (!waiting && connectionError != null)
        {
            if (NoticeText.Text == connectionError) Notice.Visibility = Visibility.Collapsed;
            connectionError = null;
        }
        var label = offline ? "Stopped" : connected ? "Connected" : (string?)state?["state"] switch
        {
            "credentials" => "SigningIn", "error" => "Error", "signing-out" => "SigningOut",
            "disconnected" => "DisplayLost", "reconnecting" => "Reconnecting", "unknown" => "UnknownHost", _ => "Connecting"
        };
        if (cleanupOnly && connected) label = "ExitOnly";
        PowerState.Text = L.Get((string?)state?["usage"]?["power"] switch
        {
            "active" when connected => "PowerActive", "failed" => "PowerFailed", _ => "PowerIdle"
        });
        StatusText.Text = L.Get(label) + ((bool?)state?["testing"] == true ? L.Get("TestMode") : "");
        StatusPill.ToolTip = state?["usage"] is JsonObject usageSummary && (string?)usageSummary["origin"] is "Mcp" or "User" &&
            (int?)usageSummary["remainingUsers"] is int count ? L.Format("LifetimeSummary",
                (string?)usageSummary["origin"] == "Mcp" ? "MCP" : L.Get("UserOrigin"), count,
                (bool?)usageSummary["managerOpen"] == true ? L.Get("WindowHeld") : "") : null;
        bool blocked = (string?)state?["usage"]?["desktop"] == "blocked" &&
            (string?)state?["usage"]?["reason"] is not ("locked" or "link_lost" or "recovering");
        if (blocked && !cleanupBlocked && !SessionShutdown.IsNotice((string?)state?["detail"]) &&
            (Notice.Visibility != Visibility.Visible || !NoticeText.Text.StartsWith(L.Get("NotIdle"), StringComparison.Ordinal)))
            Notify(L.Get("ReviewExit"));
        cleanupBlocked = blocked;
        StatusText.Foreground = (Brush)Resources[offline ? "Muted" : connected && !cleanupOnly ? "Green" : "Amber"];
        StatusPill.Background = (Brush)Resources[offline ? "OfflineTint" : connected && !cleanupOnly ? "GreenTint" : "AmberTint"];
        if ((string?)state?["detail"] is { Length: > 0 } detail && lastWarning != detail &&
            (detail == L.Get("PendingStartup") || detail == L.Get("SaveFailed") || detail == L.Get("StartupCleanup") ||
             SessionShutdown.IsNotice(detail) || detail == L.Get("DisplayChanged") ||
             detail == L.Get("StartupMarkersLate") || detail == L.Get("StartupMarkersUnverified") ||
             detail == L.Get("SignOutUnconfirmed") || detail == L.Get("ParentConflict")))
        {
            lastWarning = detail;
            // 本次直接应答已列出程序与窗口类时，保留可供用户复核的清单。
            if (Notice.Visibility != Visibility.Visible || !NoticeText.Text.StartsWith(L.Get("NotIdle"), StringComparison.Ordinal))
                Notify(detail);
        }
        var next = connected ? ((int)reply!["session"]!, (long)state!["started"]!, (string?)state["launchId"],
            (int?)state["connection"] ?? 0) : ((int, long, string?, int)?)null;
        if (next != connection)
        {
            ForgetImages();
            Activity.Visibility = Visibility.Collapsed;
            ActivityText.Text = "";
        }
        activeDesktop = (string?)reply?["activeKey"];
        connection = next;
        displayedHost = state;
        if (connected)
        {
            rotation = (bool?)reply!["rotation"] == true;
        }
        int capacity = (int?)reply?["capacity"] ?? Common.TileColumns * Common.TileRows;
        settingControls = true;
        Parallel.IsChecked = !rotation;
        Rotate.IsChecked = rotation;
        ConfigureDisplay(state, reply, label);
        settingControls = false;
        Modes.IsEnabled = reply?["tasks"] is not JsonArray { Count: > 0 } && !pendingDesktops && !cleanupOnly && !waiting && !changing && (bool?)reply?["resizing"] != true;
        ManualButton.IsEnabled = Saved.IsEnabled = Fallback.IsEnabled = Restore.IsEnabled = offline;
        LoginHint.Text = L.Get(offline ? "LoginHint" : connected ? "LoginActiveHint" : "LoginWaitHint");
        FirstAuto.Visibility = offline && firstRun ? Visibility.Visible : Visibility.Collapsed;
        bool manualSignOut = CanSignOut(state) || (bool?)state?["testing"] != true && IsVisible && LocalSession.CurrentChild() != null;
        SignOut.Visibility = manualSignOut || (bool?)state?["testing"] == true && reply?["tasks"] is JsonArray { Count: 0 }
            ? Visibility.Visible : Visibility.Collapsed;
        SignOut.IsEnabled = !signingOut && !changing && (manualSignOut || !measureOnly);
        ReviewSignOut.Visibility = SignOut.Visibility == Visibility.Visible &&
            (SessionShutdown.IsNotice(NoticeText.Text) || NoticeText.Text.StartsWith(L.Get("NotIdle"), StringComparison.Ordinal) ||
             NoticeText.Text == L.Get("ReviewExit") && (string?)state?["usage"]?["reason"] == "review_required" &&
             reply?["tasks"] is JsonArray { Count: 0 })
            ? Visibility.Visible : Visibility.Collapsed;
        ReviewSignOut.IsEnabled = SignOut.IsEnabled;
        LaunchActions.Visibility = offline && !manualSignOut ? Visibility.Visible : Visibility.Collapsed;
        Progress.Visibility = waiting && label is "Connecting" or "SigningIn" or "SigningOut" or "Reconnecting" ?
            Visibility.Visible : Visibility.Collapsed;
        CopySkill.Visibility = connected && !measureOnly && !pendingDesktops && !cleanupOnly ? Visibility.Visible : Visibility.Collapsed;
        ViewDesktop.Visibility = CopySkill.Visibility == Visibility.Visible && reply?["tasks"] is JsonArray { Count: 0 }
            ? Visibility.Visible : Visibility.Collapsed;
        ControlDesktop.Visibility = (bool?)state?["testing"] == true ? Visibility.Collapsed : ViewDesktop.Visibility;
        controlling = (bool?)reply?["desktopControl"] == true;
        ControlDesktop.Content = L.Get(controlling ? "ReleaseDesktop" : "ControlDesktop");
        AppBrowse.IsEnabled = ControlDesktop.Visibility == Visibility.Visible;
        AppStart.IsEnabled = AllowedList.SelectedItem != null && ControlDesktop.Visibility == Visibility.Visible;
        if (controlling)
        {
            CopySkill.Visibility = Visibility.Collapsed;
            ViewDesktop.Visibility = Visibility.Collapsed;
            Modes.IsEnabled = false;
            measuredCanvas = L.Get("ControlBusy");
        }
        if (ViewDesktop.Visibility != Visibility.Visible) desktopView?.Close();
        if (measureOnly && reply?["tasks"] is JsonArray { Count: > 0 })
            Notify(L.Get((bool?)reply["scaling"] == true ? "ScaleBusy" : "DisplayChanged"));
        else if ((bool?)reply?["clipboardConflict"] == true)
        {
            if (NoticeText.Text != L.Get("CleanupClipboard")) Notify(L.Get("CleanupClipboard"));
        }
        else if (NoticeText.Text == L.Get("ScaleBusy") || NoticeText.Text == L.Get("CleanupClipboard") ||
            NoticeText.Text == L.Get("ForcePending") && reply?["tasks"] is JsonArray jobs && !jobs.Any(j => (bool?)j?["cleanupPending"] == true))
            Notice.Visibility = Visibility.Collapsed;
        HeroTitle.Text = L.Get(offline ? "StartTitle" : pendingDesktops ? "ReviewNeeded" : measureOnly ?
            "DisplayPending" : connected && !cleanupOnly ? "ReadyTitle" : label);
        bool showMetrics = label == "Connected" && !controlling && !measureOnly && !pendingDesktops && !cleanupOnly && measuredCanvas != null;
        DisplayDetails.Visibility = showMetrics ? Visibility.Visible : Visibility.Collapsed;
        DisplayMetrics.Text = showMetrics ? measuredCanvas : "";
        HeroDetail.Text = label switch
        {
            "DisplayLost" when (string?)state?["usage"]?["recovering"] == "lock" => L.Get("UnlockReview"),
            "DisplayLost" => L.Get("LinkLost"), "UnknownHost" => L.Get("VerifyLink"),
            "SigningOut" => L.Get("SignOutWait"), "Stopped" => L.Get(manualSignOut ? "DoctorBusy" : firstRun ? "FirstOpen" : "StartHint"),
            "Connected" when showMetrics => L.Get("SkillHint"),
            "Connected" => measuredCanvas ?? L.Get("SkillHint"), "ExitOnly" => L.Get("OnlySignOut"),
            _ => L.Get(cleanupOnly ? "LoginCancelling" : "ConnectingHint")
        };

        var rows = new List<Row>();
        if (reply?["tasks"] is JsonArray list)
        {
            foreach (var t in list.OfType<JsonObject>().OrderBy(t => (int)t["slot"]!))
            {
                string? request = (string?)t["request"];
                int slot = (int)t["slot"]!;
                bool detached = (bool?)t["detached"] == true, manual = (bool?)t["manual"] == true;
                bool busy = (bool?)t["busy"] == true, paused = (bool?)t["paused"] == true;
                bool privacy = (bool?)t["private"] == true;
                if (privacy) request = null;
                var (status, color) = (bool?)t["cleanupPending"] == true ? ("TaskEnding", "Amber") :
                    t["cleanupError"] != null ? ("CleanupFailed", "Amber") : privacy ? ("PrivateTask", "Amber") : manual ? ("ManualActive", "Blue") : detached ? ("Detached", "Muted") :
                    request != null ? ("NeedsHelp", "Amber") : paused ? ("Paused", "Amber") : busy ? ("Running", "Blue") : ("Ready", "Green");
                string windows = t["windowPids"]?.ToString() ?? "?";
                string info = L.Format("ProcessInfo", t["pids"], t["queue"], t["holdMs"], windows.Length == 0 ? "—" : windows);
                if ((string?)t["cleanupError"] is string failure) info += "\n" + failure;
                if ((string?)t["requestState"] is string helpState) info += "\n" + HelpState(helpState);
                if (t["receipt"] is JsonObject receipt)
                    info += "\n" + L.Format("ActionReceipt", receipt["operationId"], receipt["delivery"]);
                if ((string?)t["recoveryReason"] is "result_unknown" or "review_required") info += "\n" + L.Get("ReviewLock");
                if (t["required"] is { } step) info += L.Format("RequiredStep", step);
                if (t["lastAction"] is JsonObject last)
                    info += "\n" + L.Format("ActivityLine", last["operation"], last["elapsedMs"],
                        (bool?)last["completed"] == true ? L.Get("ActionOk") : L.Get("ActionFailed"));
                string? app = (string?)t["app"];
                var summary = L.Format("TaskSummary", t["pids"], t["queue"]);
                if (!string.IsNullOrWhiteSpace(app)) summary = app + "    ·    " + summary;
                else app = null;
                bool connectionOnly = (bool?)t["connectionOnly"] == true;
                if ((string?)t["agent"] is string agent) summary = agent + "    ·    " + summary;
                rows.Add(new((string)t["key"]!, slot, app, request, manual, detached, paused, busy,
                    summary, info.Trim(), L.Get(status), (Brush)Resources[color], (string?)t["requestId"], privacy,
                    (int?)t["version"] ?? 0, QueueStatus(t), HistoryOf(t), rotation && (string?)t["key"] == activeDesktop, ConnectionOnly: connectionOnly,
                    Ending: (bool?)t["cleanupPending"] == true || t["cleanupError"] != null, CleanupPending: (bool?)t["cleanupPending"] == true));
            }
        }
        bool hasTasks = rows.Count > 0;
        Home.Visibility = hasTasks ? Visibility.Collapsed : Visibility.Visible;
        Workspace.Visibility = hasTasks ? Visibility.Visible : Visibility.Collapsed;
        PauseAllButton.Visibility = hasTasks ? Visibility.Visible : Visibility.Collapsed;
        TaskCount.Text = $"{rows.Count} / {capacity}";
        CopyNext.Visibility = hasTasks && !pendingDesktops && rows.Count < capacity ? Visibility.Visible : Visibility.Collapsed;
        ModeLabel.Text = L.Get(rotation ? "Rotation" : "Parallel");
        Footer.Text = L.Get(offline ? "SharedAccount" : "DeskInfo");
        var selected = (Tasks.SelectedItem as Row)?.Key;
        if (connected && reminder is { } target)
        {
            reminder = null;
            if ((string?)reply!["launchId"] == target.Launch && (string?)state!["launchId"] == target.Launch &&
                reply["tasks"] is JsonArray requests && requests.Any(row => (string?)row?["key"] == target.Key &&
                    (string?)row?["requestId"] == target.Id && (string?)row?["requestState"] == "pending" &&
                    (bool?)row?["manual"] == false))
            {
                overview = false;
                hidden.Remove(target.Key);
                selected = target.Key;
            }
            else Notify(L.Get("OldRequest"));
        }
        bool suspend = (bool?)reply?["scaling"] == true || (bool?)reply?["resizing"] == true;
        if (suspend && !previewSuspended) StopPreview();
        previewSuspended = suspend;
        if (previewSuspended)
        {
            thumbnails.Clear();
            thumbnailStates.Clear();
        }
        PopulateTabs(rows, selected, state);
    }

    static string HelpState(string value) => value switch
    {
        "pending" => L.Get("NeedsHelp"), "taking" => L.Get("ManualActive"), "handled" => L.Get("RequestHandled"),
        "rejected" => L.Get("RequestRejected"), "timed_out" => L.Get("RequestExpired"), "ended" => L.Get("TaskStopped"), _ => ""
    };

    void SelectTask(object? sender = null, SelectionChangedEventArgs? e = null)
    {
        if (updatingList) return;
        var row = Tasks.SelectedItem as Row;
        if (row != null)
        {
            if (sender != null && BlockedByOperator(row.Key))
            {
                updatingList = true;
                try { Tasks.SelectedItem = Tasks.Items.Cast<Row>().FirstOrDefault(r => r.Key == rememberedSelection); }
                finally { updatingList = false; }
                Notify(L.Get("TakeoverLocked"));
                return;
            }
            rememberedSelection = row.Key;
            overview = false;
            ShowPage();
            if (sender != null) Tasks.ScrollIntoView(row);
        }
        var key = row is { Manual: false, Private: false, Ending: false } && !previewSuspended && !closed && WindowState != WindowState.Minimized &&
            OptionsDrawer.Visibility != Visibility.Visible && Activity.Visibility != Visibility.Visible ? row.Key : null;
        if (key != previewKey || lastPreview != null && row?.Version != lastPreview.Version)
        {
            if (More.ContextMenu.IsOpen) More.ContextMenu.IsOpen = false;
            StopPreview();
            previewKey = key;
        }
        if (row == null)
        {
            TaskTitle.Text = TaskStatus.Text = TaskDetail.Text = HelpText.Text = "";
            TaskDetail.ToolTip = null;
            RequestBar.Visibility = Visibility.Collapsed;
            ForceEndButton.IsEnabled = TaskActions.IsEnabled = false;
            return;
        }
        TaskTitle.Text = row.Title;
        TaskStatus.Text = row.State;
        TaskStatus.Foreground = row.Color;
        UpdateFrameDetail(row, row.Busy && activate == row.Key ? "FramePaused" : null);
        TaskDetail.ToolTip = row.Detail;
        ForceEndButton.IsEnabled = !changing && !row.CleanupPending;
        TaskActions.IsEnabled = !changing && !row.Manual && !row.Ending;
        PauseButton.Content = L.Get(row.Paused ? "Resume" : "Pause");
        PauseButton.IsEnabled = !row.Paused || !(row.Detached || row.Busy);
        TakeButton.Content = L.Get(row.Private ? "PrivateControl" : row.Busy && !row.Paused ? "PauseAndTake" : "Takeover");
        PrivateButton.Visibility = row.Private ? Visibility.Collapsed : Visibility.Visible;
        PopOut.IsEnabled = Pin.IsEnabled = Full.IsEnabled = !row.Ending && !previewSuspended && !row.Private && !row.Manual;
        ExpandPreview.IsEnabled = Pin.IsEnabled && !changing;
        Full.IsEnabled &= Screen.AllScreens.Length > 1;
        SwitchDesktop.Visibility = rotation ? Visibility.Visible : Visibility.Collapsed;
        SwitchDesktop.IsEnabled = !row.Ending && !row.Manual && !row.Private && !BlockedByOperator(row.Key);
        EndButton.IsEnabled = !row.Busy;
        RejectRequest.Visibility = row.RequestId != null && !row.Manual ? Visibility.Visible : Visibility.Collapsed;
        RejectRequest.IsEnabled = !row.Ending && !changing && !row.Busy;
        PreviewHint.Text = row.Ending ? row.State : L.Get(row.Private ? "Shielded" : row.Manual ? "ManualActive" :
            previewSuspended ? "ScaleBusy" : PreviewRate.Hint(rotation, activeDesktop == row.Key, activate == row.Key, row.Busy));
        var message = row.Request != null ? L.Format("RequestText", row.Request) : row.RequestId != null ? L.Get("NeedsHelp") : "";
        if (row.Detached) message = L.Get(row.ConnectionOnly ? "ConnectionHint" : "ReconnectHint") + (message.Length == 0 ? "" : "\n" + message);
        if (HelpText.Text != message)
        {
            HelpText.Text = message;
            RequestScroll.ScrollToTop();
        }
        RequestBar.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (sender != null && previewKey != null)
        {
            if (rotation) RequestDesktop(row);
            else RefreshSelection();
        }
    }

    // 状态轮询先于预览返回。保留已显示帧的状态和时间，避免在两次回调间反复移动摘要。
    void UpdateFrameDetail(Row row, string? status = null)
    {
        if (status != null) frameStatus = status;
        string prefix = FrameImage.Source == null ? "" : L.Get(frameStatus) + "   ·   " +
            (lastPreview == null ? "" : At(lastPreview) + "    ");
        string detail = prefix + row.Summary;
        if (TaskDetail.Text != detail) TaskDetail.Text = detail;
    }

    internal void ShowFrame(string key, ImageSource image, PreviewImage? preview = null, bool unchanged = false)
    {
        if (closed || previewKey != key || Tasks.SelectedItem is not Row { Manual: false, Private: false, Ending: false } current || current.Key != key) return;
        if (preview != null && (preview.Key != key || preview.Version != current.Version)) return;
        lastPreview = preview;
        if (FrameImage.Source != image) FrameImage.Source = image;
        PreviewSurface.Background = (Brush)Resources["Ink"];
        PreviewHint.Visibility = Visibility.Collapsed;
        UpdateFrameDetail(current, unchanged ? "Still" : "ReadOnly");
    }

    void StopPreview()
    {
        frameVersion++;
        frameTimer.Stop();
        previewBusy = false;
        previewRate.Reset();
        previewPipe?.Dispose();
        previewPipe = null;
        foreach (var client in readingCards) client.Dispose();
        readingCards.Clear();
        activate = null;
        previewKey = null;
        lastPreview = null;
        frameTimer.Interval = IdleInterval;
        FrameImage.Source = null;
        previewZoom.Reset();
        PreviewSurface.Background = (Brush)Resources["PreviewTint"];
        frameStatus = "ReadOnly";
        PreviewHint.Visibility = Visibility.Visible;
        PreviewHint.Text = L.Get("WaitingPreview");
        if (Tasks.SelectedItem is Row row) TaskDetail.Text = row.Summary;
    }

    async void RefreshSelection()
    {
        int version = frameVersion;
        await poll;
        if (version == frameVersion && (FrameImage.Source == null || activate != null)) RefreshFrame();
    }

    internal static bool CanSignOut(JsonObject? host) =>
        (bool?)host?["testing"] != true && (int?)host?["childSession"] is > 0 &&
        (int?)host["childSession"] != (int?)host["parentSession"] &&
        (string?)host["state"] is "logged-in" or "disconnected" or "unknown";

    internal Task<bool> AskSignOut(int id) => Confirmation.Ask(MainView, L.Get("SignOut"),
        L.Format("ConfirmEmergency", id), L.Get("SignOut"), true);

    async void ConfirmSignOut()
    {
        if (signingOut || changing) return;
        int? expected = (int?)displayedHost?["childSession"];
        signingOut = true;
        SignOut.IsEnabled = false;
        openWhenReady = false;
        try
        {
            string result = await EmergencySignOut.Run(AskSignOut, expected is > 0 ? expected : null);
            if (!closed && result.Length > 0) Notify(result);
        }
        catch (Exception ex) { if (!closed) Notify(ex.Message); }
        finally { signingOut = false; RefreshNow(); }
    }

    void MoreActions(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        button.ContextMenu.PlacementTarget = button;
        button.ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        button.ContextMenu.IsOpen = true;
    }

    void TaskCommand(object sender, RoutedEventArgs e)
    {
        if (sender == SignOut)
        {
            if ((bool?)displayedHost?["testing"] == true) Perform("logoff");
            else ConfirmSignOut();
            return;
        }
        if (Tasks.SelectedItem is not Row row) return;
        if (sender == ForceEndButton) { Perform("force_end_task"); return; }
        if (sender == PrivateButton) { Perform("private"); return; }
        Perform(sender == RejectRequest ? "reject" : sender == EndButton ? "close" : sender == TakeButton ? "takeover" : row.Paused ? "resume" : "pause");
    }

    // 关闭窗口后代理可能尚未处理断管。只轮询状态，绝不重发恢复命令。
    internal static void WaitForRelease(string key, int session, Func<JsonObject> ping, int? version = null)
    {
        long deadline = Environment.TickCount64 + 2500;
        while (true)
        {
            var status = ping();
            if (Environment.TickCount64 >= deadline) throw new TimeoutException(L.Get("Busy"));
            if (!Takeover.SameSession(status, session)) throw new IOException(L.Get("AgentInvalid"));
            var task = status["tasks"]?.AsArray().FirstOrDefault(item => (string?)item?["key"] == key);
            if (version != null && (int?)task?["version"] != version)
                throw new InvalidOperationException(L.Get("StaleApproval"));
            if ((bool?)task?["paused"] != true || (bool?)task?["detached"] != false)
                throw new InvalidOperationException(L.Get("Unavailable"));
            if ((bool?)task?["manual"] == false) return;
            Thread.Sleep(40);
        }
    }

    // 确认期间固定任务和宿主身份。暂停可以直接提交，无需等待预览读图结束。
    async void Perform(string action)
    {
        var task = Tasks.SelectedItem as Row;
        bool layout = action is "parallel" or "rotation", signOut = action == "logoff";
        if (signingOut || changing || connection is not { } target) return;
        if (layout || signOut || action is "review_desktops" or "review_signout")
        {
            if (Tasks.Items.Count != 0) return;
        }
        else if (task == null) return;
        changing = true;
        timer.Stop();
        Modes.IsEnabled = ForceEndButton.IsEnabled = TaskActions.IsEnabled = Tasks.IsEnabled = ReviewSignOut.IsEnabled = SignOut.IsEnabled = false;
        try
        {
            if (action is not ("pause" or "private" or "force_end_task")) await poll;
            var current = Tasks.SelectedItem as Row;
            if (closed || connection != target || current?.Key != task?.Key) return;
            if (action is "resume" or "reject" && (current?.Version != task?.Version || current?.RequestId != task?.RequestId))
                throw new InvalidOperationException(L.Get("StaleApproval"));
            task = current;
            int? approvedVersion = task?.Version;
            using var client = new AgentClient(target.Launch, target.Generation);
            string? ticket = null;
            if (action == "force_end_task")
            {
                if (!await Confirmation.Ask(MainView, task!.Caption, L.Get("ConfirmForceEnd"), L.Get("ForceEnd"), true) || closed) return;
            }
            else if (signOut || action is "resume" or "close")
            {
                string label = L.Get(signOut ? "SignOut" : action == "close" ? "EndTask" : "ResumeHere");
                var message = signOut ? L.Format("ConfirmSignOut", target.Session) :
                    L.Get(action == "close" ? "ConfirmEnd" : task!.Private ? "ConfirmPrivateReturn" : "ConfirmResume");
                if (action == "close")
                {
                    var review = await Task.Run(() => client.Call(new() { ["op"] = "review_close", ["key"] = task!.Key }));
                    if (closed) return;
                    if ((bool?)review["ok"] != true) throw new InvalidOperationException((string?)review["error"]);
                    ticket = (string?)review["ticket"];
                    message += "\n\n" + L.Format("CloseList", (int)review["processCount"]!, (int)review["windowCount"]!);
                    foreach (var p in review["processes"]!.AsArray())
                        message += "\n" + L.Format("CloseItem", (string)p!["name"]!, (int)p["pid"]!, (int)p["windows"]!);
                }
                bool approved = await Confirmation.Ask(MainView, signOut ? label : task!.Caption, message, label,
                    action != "resume", action == "close");
                if (closed) return;
                if (!approved)
                {
                    if (action != "close" || !Confirmation.ReturnToControl) return;
                    action = "takeover";
                }
            }
            bool privateControl = action == "private" || task?.Private == true;
            if (action is "takeover" or "private")
            {
                StopPreview();
                if (pictures.TryGetValue(task!.Key, out var picture)) picture.Close();
                if (action == "private")
                {
                    var result = await Task.Run(() => client.Call(new() { ["op"] = "shield", ["key"] = task.Key }));
                    if ((bool?)result["ok"] != true) throw new IOException((string?)result["error"]);
                    thumbnails.Remove(task.Key);
                    OverviewCards.Items.Clear();
                    if (closed) return;
                }
                using var window = new Takeover(task.Key, target.Session, task.Caption, privateControl ? null : task.Request,
                    !task.Detached, task.RequestId, privateControl, target.Launch, target.Generation) { Owner = this };
                if (window.ShowDialog() != true) return;
                approvedVersion = window.ControlVersion ?? throw new IOException(L.Get("StaleApproval"));
                await Task.Run(() => WaitForRelease(task.Key, target.Session, () => client.Call(new() { ["op"] = "ping" }), approvedVersion));
                if (closed) return;
                action = "resume";
            }
            var state = Common.State.Read();
            if (!HostState.IsAlive(state) || (long?)state!["started"] != target.Started ||
                (int?)state["childSession"] != target.Session || (string?)state["state"] != "logged-in" ||
                (string?)state["launchId"] != target.Launch || (int?)state["connection"] != target.Generation ||
                (Tasks.SelectedItem as Row)?.Key != task?.Key)
                throw new IOException(L.Get("AgentInvalid"));
            var command = new JsonObject { ["op"] = layout ? "layout" : action };
            if (action == "close") command["ticket"] = ticket;
            if (action == "force_end_task") command["version"] = approvedVersion;
            if (action is "resume" or "reject")
            {
                command["requestId"] = task!.RequestId;
                command["version"] = approvedVersion;
            }
            if (action == "resume" && privateControl) command["cleared"] = true;
            if (signOut || action == "review_signout")
            {
                // 管理器与托盘宿主是不同进程。该请求必须经过代理的零任务、会话身份和其他窗口核查。
                command["expectedSession"] = target.Session;
                command["hostPid"] = (int)state["pid"]!;
            }
            else if (layout)
            {
                command["exclusive"] = false;
                command["rotation"] = action == "rotation";
            }
            else if (action != "review_desktops") command["key"] = task!.Key;
            var response = await Task.Run(() => client.Call(command));
            if ((bool?)response["ok"] != true) throw new InvalidOperationException((string?)response["error"]);
            if (layout)
            {
                options = (options with { Rotation = action == "rotation" }).SaveChanges(options with { Rotation = action != "rotation" });
            }
            if (signOut)
            {
                signingOutAttempt = (int)response["shutdownAttempt"]!;
                signingOutUntil = Environment.TickCount64 + 15000;
                lastWarning = null;
            }
            if (action is "close" or "force_end_task") StopPreview();
            if ((bool?)response["cleanupPending"] == true) Notify(L.Get("ForcePending"));
            else if ((bool?)response["clipboardConflict"] == true) Notify(L.Get("CleanupClipboard"));
            else if ((int?)response["pendingDesktops"] > 0) Notify(L.Get("PendingDesktops"));
            else if (action == "review_signout" && (bool?)response["idle"] == true) Notify(L.Get("SignOutClear"));
            else Notice.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex) { if (!closed) Notify(ex.Message); }
        finally
        {
            changing = false;
            if (!closed)
            {
                Tasks.IsEnabled = true;
                timer.Start();
                if (action == "pause") await poll;
                RefreshNow();
            }
        }
    }
}
