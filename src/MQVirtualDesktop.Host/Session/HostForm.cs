using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace MQVirtualDesktop;

[ComImport]
[Guid("4F6996D5-D7B1-412C-B0FF-063718566907")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMsRdpCredentialPrompt
{
    // 槽位按 mstscax 类型库排列，不含 IUnknown，不能删去未直接调用的成员。
    void _VtblGap1_16();
    void SetPromptForCredentials([MarshalAs(UnmanagedType.VariantBool)] bool enabled);
    [return: MarshalAs(UnmanagedType.VariantBool)] bool GetPromptForCredentials();
    void _VtblGap2_24();
    void SetAllowCredentialSaving([MarshalAs(UnmanagedType.VariantBool)] bool enabled);
    [return: MarshalAs(UnmanagedType.VariantBool)] bool GetAllowCredentialSaving();
    void SetPromptForCredsOnClient([MarshalAs(UnmanagedType.VariantBool)] bool enabled);
    [return: MarshalAs(UnmanagedType.VariantBool)] bool GetPromptForCredsOnClient();
    void _VtblGap3_14();
    void SetAllowPromptingForCredentials([MarshalAs(UnmanagedType.VariantBool)] bool enabled);
    [return: MarshalAs(UnmanagedType.VariantBool)] bool GetAllowPromptingForCredentials();
}

[ComImport, Guid("302D8188-0052-4807-806A-362B628F9AC5"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMsRdpExtendedSettings
{
    void put_Property([MarshalAs(UnmanagedType.BStr)] string name, [In] ref object value);
    [return: MarshalAs(UnmanagedType.Struct)]
    object get_Property([MarshalAs(UnmanagedType.BStr)] string name);
}

[ComImport, Guid("336D5562-EFA8-482E-8CB3-C5C0FC7A7DB6"), InterfaceType(ComInterfaceType.InterfaceIsIDispatch)]
public interface IMsTscAxEvents
{
    [DispId(2)] void OnConnected();
    [DispId(3)] void OnLoginComplete();
    [DispId(4)] void OnDisconnected(int discReason);
    [DispId(10)] void OnFatalError(int errorCode);
    [DispId(22)] void OnLogonError(int error);
}

sealed class RdpAx : AxHost
{
    // MsRdpClient9NotSafeForScripting
    public RdpAx() : base("8b918b82-7985-4c24-89df-c33ad2bbfbcd") { }
    public object Ocx => GetOcx()!;
}

/// <summary>离屏保持子会话绘制。最小化 RDP 控件会抑制画面更新。</summary>
[ComVisible(true), ClassInterface(ClassInterfaceType.None)]
public sealed partial class HostForm : Form, IMsTscAxEvents
{
    const int WS_EX_TOOLWINDOW = 0x80, WS_EX_NOACTIVATE = 0x08000000, WS_DISABLED = 0x08000000;
    static readonly Point Offscreen = new(-32000, -32000);

    int _width, _height;
    RdpAx _rdp = new();
    readonly NotifyIcon _tray = new();
    readonly Icon? trayIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);

    AxHost.ConnectionPointCookie? _events;
    bool _loggedIn, _closing;
    internal enum LoginMode { Windows, Manual, Saved }
    (string user, string password)? pendingSave;
    readonly bool skipStartup;
    readonly StartupSelection? selection;
    StartupSelection.Item[] selected = [];
    bool held;
    LoginMode _mode;
    bool loginComplete, badCredentials, markedBeforeLogin;
    readonly LoginMode? fallback;

    internal static LoginMode? FallbackMode(bool testing, bool mcpHost, string? mode) =>
        testing ? null : mcpHost ? LoginMode.Manual : mode == "--fallback" ? LoginMode.Saved : null;
    int _attempt;

    readonly AgentStartup startup;
    readonly string? interrupt;
    readonly SessionLog.Watch? watch;
    public HostForm(int width, int height, string? mode, bool skipStartup, bool selectStartup, bool targeted = false,
        string? interrupt = null, bool mcpHost = false)
    {
        lifetime = new(mcpHost ? DesktopOrigin.Mcp : DesktopOrigin.User, () => Environment.TickCount64);
        channels = new(Common.State.LaunchId, lifetime, () => _closing, UsageStatus, ReleaseUsage,
            CheckUsage, () => handoffUntil = 0, stopping.Token);
        if (!Common.Testing) watch = new(parent);
        this.interrupt = Common.Testing ? interrupt : null;
        startup = new AgentStartup(afterWrite: step =>
        {
            if (step == 3 && this.interrupt == "--cancel-submitted") CancelLogin();
        });
        _mode = mode switch { "--sign-in" => LoginMode.Manual, "--saved" => LoginMode.Saved, _ => LoginMode.Windows };
        this.skipStartup = skipStartup;
        Common.State.StartupApps = skipStartup ? "checking" : selectStartup ? "selected" : "windows";
        this.targeted = targeted;
        if (selectStartup && !Common.Testing) selection = StartupSelection.Current();
        fallback = FallbackMode(Common.Testing, mcpHost, mode);
        _width = width;
        _height = height;
        Text = L.Get("TrayTitle");
        FormBorderStyle = FormBorderStyle.FixedToolWindow;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        Location = Offscreen;
        ClientSize = new Size(width, height);
        _rdp.Dock = DockStyle.Fill;
        Controls.Add(_rdp);
        if (!Common.Testing) ConfigureToolbar();

        void OpenManager(object? sender, EventArgs e) => Open("manage");
        _tray.DoubleClick += OpenManager;
        var menu = new ContextMenuStrip();
        menu.Items.Add(L.Get("OpenManager"), null, OpenManager);
        menu.Items.Add(requestMenu);
        menu.Items.Add(L.Get("Settings"), null, (_, _) => Open("manage settings"));
        menu.Items.Add(L.Get("PauseAll"), null, PauseAllTasks);
        var reconnect = menu.Items.Add(L.Get("Reconnect"), null, ReconnectFromTray);
        menu.Opening += (_, _) => reconnect.Visible = lost && !reconnecting && !locked;
        menu.Items.Add(new ToolStripSeparator());
        if (Common.Testing) menu.Items.Add(L.Get("ExitSession"), null, Shutdown);
        else
        {
            var retry = menu.Items.Add(L.Get("RetryExit"), null, (_, _) => { lifetime.Retry(); CheckUsage(); });
            menu.Opening += (_, _) => retry.Visible = lifetime.Blocker != null;
            menu.Items.Add(L.Get("ExitApp"), null, ExitFromTray);
        }
        _tray.Icon = trayIcon ?? SystemIcons.Application;
        _tray.Text = L.Get("TrayTitle");
        _tray.ContextMenuStrip = menu;
        _tray.Visible = true;
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            // 默认仅承载离屏画面。用户显式进入手动控制后才允许激活。
            cp.Style |= WS_DISABLED;
            cp.ExStyle |= WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
            return cp;
        }
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        try
        {
            if (!WTSRegisterSessionNotification(Handle, 0)) throw new InvalidOperationException(L.Get("VerifyLink"));
            if (!LocalSession.Unlocked(parent)) throw new InvalidOperationException(L.Get("ParentLocked"));
            watch?.Sample(null);
            SessionLog.Write("starting");
            _ = HostControl.Listen(ControlRequest, stopping.Token);
            Common.State.Write("connecting", null, _width, _height);
            if (!Common.Testing) _ = LifetimePipe.Listen(parent, channels.Serve, stopping.Token);
            if ((selection ?? StartupSelection.Current()).Pending)
                throw new InvalidOperationException(L.Get("PendingStartup"));
            if (selection != null)
            {
                var items = StartupDialog.Select(selection);
                if (items == null) { Quit(); return; }
                selected = items;
            }
            startedAt = Environment.TickCount64;
            Connect();
        }
        catch (Exception ex) { Fail(L.Get("ConnectError") + ex.Message); }
    }

    void Connect(bool reconnect = false)
    {
        if (locked || !LocalSession.Unlocked(parent)) throw new InvalidOperationException(L.Get("ParentLocked"));
        if (ending || lifetime.Closing) throw new OperationCanceledException(L.Get("LoginCancelling"));
        int attempt = ++_attempt;
        if (_events != null)
        {
            _events.Disconnect();
            Controls.Remove(_rdp);
            _rdp.Dispose();
            _rdp = new RdpAx { Dock = DockStyle.Fill };
            Controls.Add(_rdp);
            _rdp.BringToFront();
        }
        dynamic rdp = _rdp.Ocx;
        _events = new AxHost.ConnectionPointCookie(_rdp.Ocx, new ConnectionEvents(this, attempt), typeof(IMsTscAxEvents));

        rdp.Server = "localhost";
        // 系统可能拒绝或仅应用一部分请求。重接使用上一次核实的实际尺寸。
        rdp.DesktopWidth = reconnect && actualWidth > 0 ? actualWidth : _width;
        rdp.DesktopHeight = reconnect && actualHeight > 0 ? actualHeight : _height;
        rdp.ColorDepth = 32;

        dynamic adv = rdp.AdvancedSettings9;
        adv.EnableCredSspSupport = true;
        adv.GrabFocusOnConnect = false;
        Try(() => adv.DisplayConnectionBar = false);
        Try(() => adv.SmartSizing = true);
        // 关闭设备和剪贴板重定向，隔离主会话。
        adv.RedirectClipboard = false;
        adv.RedirectDrives = false;
        adv.RedirectPrinters = false;
        adv.RedirectSmartCards = false;
        Try(() => adv.EnableAutoReconnect = false);
        Isolation();
        Try(() => rdp.SecuredSettings3.AudioRedirectionMode = 2);
        Try(() => rdp.SecuredSettings3.KeyboardHookMode = 0);

        object yes = true;
        var extended = (IMsRdpExtendedSettings)_rdp.Ocx;
        extended.put_Property("ConnectToChildSession", ref yes);
        if (extended.get_Property("ConnectToChildSession") is not true)
            throw new InvalidOperationException(L.Get("NoChildMode"));
        var prompt = (IMsRdpCredentialPrompt)_rdp.Ocx;
        prompt.SetAllowCredentialSaving(false);
        prompt.SetAllowPromptingForCredentials(false);
        prompt.SetPromptForCredsOnClient(false);
        prompt.SetPromptForCredentials(false);

        // MCP 仅在首次身份认证失败后转为一次本机手动登录，不读取或保存凭据。
        if (!reconnect && _mode != LoginMode.Windows)
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            var account = identity.Name;
            bool mcpPrompt = fallback == LoginMode.Manual && _mode == LoginMode.Manual;
            if (_mode == LoginMode.Manual)
            {
                RequireLogin(attempt);
                if (!Common.NoChild()) throw new InvalidOperationException(L.Get("SessionUnknown"));
                Common.State.Write("credentials", null, _width, _height);
            }
            RequireLogin(attempt);
            bool remember = false;
            var cred = _mode == LoginMode.Saved ? SignInStore.Current.Read() : Cred.Prompt(account, mcpPrompt, out remember);
            if (_closing || attempt != _attempt || Common.State.CleanupOnly) return;
            if (cred is null) throw new InvalidOperationException(L.Get("CredentialsMissing"));
            if (mcpPrompt) startedAt = Environment.TickCount64;
            RequireLogin(attempt);
            var (name, password) = cred.Value;
            if (string.Equals(name, Environment.UserName, StringComparison.OrdinalIgnoreCase)) name = account;
            if (!string.Equals(name, account, StringComparison.OrdinalIgnoreCase) || password.Length == 0)
                throw new InvalidOperationException(L.Get("CurrentUserOnly"));
            int slash = account.IndexOf('\\');
            rdp.Domain = slash >= 0 ? account[..slash] : Environment.MachineName;
            rdp.UserName = account[(slash + 1)..];
            adv.ClearTextPassword = password;
            if (remember) pendingSave = (account, password);
            Common.State.Write("connecting", _mode.ToString(), _width, _height);
        }

        if (reconnect)
        {
            VerifyOriginal();
            if (locked || !LocalSession.Unlocked(parent)) throw new InvalidOperationException(L.Get("ParentLocked"));
            rdp.Connect();
            // 已登录会话重新附着时控件可能只报告 Connected，不再触发首次登录通知。
            AgentWait.Start(reconnectStarted, () => _closing || !reconnecting || attempt != _attempt,
                () => (int)((dynamic)_rdp.Ocx).Connected == 1 && WtsActive(), ValidateReconnect,
                () => LoseDisplay(L.Get("LinkLost")), _ => LoseDisplay(L.Get("VerifyLink")));
            return;
        }
        if (_closing || attempt != _attempt || Common.State.CleanupOnly) return;
        RequireLogin(attempt);
        // 启动项选择及手动凭据确认可能等候很久，登记入口前必须重查。
        if (!Common.NoChild()) throw new InvalidOperationException(L.Get("SessionUnknown"));
        if (!held && selected.Length != 0)
        {
            selection!.Hold(selected);
            held = true;
        }
        RequireLogin(attempt);
        startup.Register(targeted, !targeted && interrupt == "--cancel-ready");
        RequireLogin(attempt);
        if (!Common.NoChild()) throw new InvalidOperationException(L.Get("SessionUnknown"));
        TrackChildSession(attempt);
        Stamp("connect");
        RequireLogin(attempt);
        rdp.Connect();
        AgentWait.Start(startedAt, () => _closing || attempt != _attempt, AgentResponded,
            CompleteLogin, () => Fail(L.Get("AgentTimeout")), ex => Fail(ex.Message));
    }

    void RequireLogin(int attempt)
    {
        if (!LocalSession.Unlocked(parent)) throw new InvalidOperationException(L.Get("ParentLocked"));
        if (_closing || ending || attempt != _attempt || Common.State.CleanupOnly) throw new OperationCanceledException(L.Get("LoginCancelling"));
        if (AgentWait.Expired(startedAt, Environment.TickCount64)) throw new TimeoutException(L.Get("AgentTimeout"));
    }

    // 子会话编号必须先写入宿主状态，代理才可以启动。
    void TrackChildSession(int attempt)
    {
        var markers = new System.Windows.Forms.Timer { Interval = 50 };
        bool launching = false;
        markers.Tick += (_, _) =>
        {
            if (attempt != _attempt || _closing || _loggedIn || AgentWait.Expired(startedAt, Environment.TickCount64))
            { markers.Dispose(); return; }
            try
            {
                if (!Common.WTSGetChildSessionId(out var id) || id == uint.MaxValue) return;
                BindChild(id);
                if (targeted && loginComplete && !launching && !startup.Submitted && !Common.State.CleanupOnly)
                {
                    // 调度器 COM 调用可能泵送窗口消息。只提交一次，标记核验仍需持续到代理就绪。
                    launching = true;
                    startup.Launch(id, () => RequireLogin(attempt));
                }
            }
            catch (Exception error) { markers.Dispose(); Fail(error.Message); }
        };
        markers.Start();
    }

    void BindChild(uint id)
    {
        if (id is 0 or uint.MaxValue || id == parent || Common.State.BoundChild is { } previous && id != previous)
            throw new InvalidOperationException(L.Get("VerifyLink"));
        bool first = Common.State.BoundChild == null;
        if (first)
        {
            Common.State.BoundChild = checked((int)id);
            SessionLog.Write("child-bound", (int)id);
            Stamp("child");
        }
        if (skipStartup) CheckStartupMarkers(id);
        if (first) Common.State.Write("connected", null, _width, _height);
    }

    // Windows 初始化 SessionInfo 时可能重置先写入的标记。登录期间只读检查，缺失时仅补本轮子会话。
    void CheckStartupMarkers(uint id)
    {
        bool known = Common.State.Timing["startupMarkers"] != null;
        if (known && AgentStartup.MarkChildSession(id, verifyOnly: true)) return;
        if (!AgentStartup.MarkChildSession(id)) return;
        if (known) { Stamp("startupRepair"); SessionLog.Write("markers-repaired", (int)id); }
        else
        {
            markedBeforeLogin = !loginComplete;
            SessionLog.Write("markers-set", (int)id);
            Stamp("startupMarkers");
        }
    }

    bool AgentResponded()
    {
        if (!loginComplete || Common.State.BoundChild == null || !startup.CanProbe(targeted)) return false;
        // 仅在双入口故障试验中延迟首次握手，覆盖 Explorer 延迟执行 Run 的时间窗。
        if (interrupt == "--cancel-ready" && Environment.TickCount64 - startedAt -
            (long)Common.State.Timing["login"]! < StartupWitness.ObservationMs) return false;
        try
        {
            var response = AgentCall("host_check", 180);
            Stamp("pipe");
            Common.State.AgentPid = (int)response["pid"]!;
            Common.State.AgentStarted = (long)response["started"]!;
            long sinceAgent = (DateTime.UtcNow.Ticks - Common.State.AgentStarted) / TimeSpan.TicksPerMillisecond;
            Common.State.Timing["agent"] = Math.Clamp(Environment.TickCount64 - startedAt - sinceAgent, 0, AgentWait.TimeoutMs);
            return true;
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or OperationCanceledException) { return false; }
    }

    // 登录已在 Windows 中产生子会话后，直接丢弃宿主会失去原进程和外窗核验能力。
    // 保留首次握手用于清理，不保存密码、不再次启动代理、不允许新任务，也不代替用户注销。
    void CancelLogin()
    {
        if (_closing || _loggedIn || Common.State.CleanupOnly) return;
        Common.State.CleanupOnly = true;
        pendingSave = null;
        if (Common.State.BoundChild == null || targeted && !startup.Submitted)
        {
            Quit();
            return;
        }
        if (!targeted) startup.TryRemove();
        Common.State.Write("connected", L.Get("LoginCancelling"), _width, _height);
    }

    string? LoginNotice() => startup.Pending ? L.Get("StartupCleanup") :
        held ? L.Get("PendingStartup") :
        Common.State.CleanupOnly ? L.Get("OnlySignOut") :
        Common.State.StartupApps == "markers_unverified" ? L.Get("StartupMarkersUnverified") :
        Common.State.StartupApps == "markers_late" ? L.Get("StartupMarkersLate") : null;

    void CompleteLogin()
    {
        if (interrupt == "--cancel-ready") CancelLogin();
        Isolation();
        VerifyOriginal();
        if (!WtsActive()) throw new InvalidOperationException(L.Get("VerifyLink"));
        Stamp("desktop");
        // 记录实际标记状态，不能据此宣称服务、计划任务或所有应用均未启动。
        if (skipStartup)
        {
            var id = Common.State.BoundChild;
            if (id > 0) CheckStartupMarkers((uint)id.Value);
            bool verified = id > 0 && Common.State.Timing["startupMarkers"] != null &&
                AgentStartup.MarkChildSession((uint)id.Value, verifyOnly: true);
            Common.State.StartupApps = AgentStartup.MarkerStatus(verified, markedBeforeLogin);
        }
        if (startup.TryRemove()) Stamp("cleanup");
        else
        {
            Common.State.CleanupOnly = true;
            pendingSave = null;
        }
        if (AgentWait.Expired(startedAt, Environment.TickCount64)) throw new TimeoutException(L.Get("AgentTimeout"));
        if (!LocalSession.Unlocked(parent)) throw new InvalidOperationException(L.Get("ParentLocked"));
        RememberDisplay(AgentCall("host_open"));
        if (AgentWait.Expired(startedAt, Environment.TickCount64)) throw new TimeoutException(L.Get("AgentTimeout"));
        parentLogon = LocalSession.Snapshot(parent).Logon;
        originalChild = LocalSession.CurrentChild();
        _loggedIn = true;
        lifetime.Ready();
        RestoreSelection();
        string result = _mode.ToString();
        // 只有本轮宿主、子会话和代理都验证通过才保存本次手动输入。
        if (!LocalSession.Unlocked(parent)) pendingSave = null;
        if (pendingSave is { } save)
        {
            try { SignInStore.Current.Write(save.user, save.password); }
            catch { result = L.Get("SaveFailed"); }
            finally { pendingSave = null; }
        }
        Common.State.Write("logged-in", LoginNotice() ?? result, _width, _height);
        SessionLog.Write("logged-in", Common.State.BoundChild);
        monitor.Tick += MonitorDisplay;
        monitor.Start();
        if (skipStartup && !Common.Testing && !Common.State.CleanupOnly && Common.State.BoundChild is int child)
        {
            int generation = Common.State.Connection;
            _ = Task.Run(() => AllowedApps.AutoStart(Common.State.LaunchId, generation, child));
        }
    }

    static void Try(Action a) { try { a(); } catch { } }

    public void OnConnected()
    {
        if (_closing || _loggedIn) return;
        try
        {
            if (Common.WTSGetChildSessionId(out var id) && id != uint.MaxValue) BindChild(id);
            else Common.State.Write("connected", null, _width, _height);
        }
        catch (Exception ex) { Fail(ex.Message); }
    }

    public void OnLoginComplete()
    {
        if (_loggedIn || loginComplete) return;
        loginComplete = true;
        Stamp("login");
        if (skipStartup && Common.State.BoundChild is int child && child > 0) CheckStartupMarkers((uint)child);
    }

    // 仅允许在首次 Windows 身份认证明确失败且子会话空闲时回退一次。
    internal static bool CanRetry(int reason, bool rejected, bool complete, bool first, bool free) =>
        first && free && !complete && (reason == 2055 || (rejected && reason is 1 or 2 or 3 or 4));

    public void OnDisconnected(int discReason)
    {
        if (_closing) return;
        string text = "";
        try
        {
            dynamic rdp = _rdp.Ocx;
            int ext = (int)rdp.ExtendedDisconnectReason;
            text = L.Format("RdpError", (string)rdp.GetErrorDescription((uint)discReason, (uint)ext), discReason, ext);
        }
        catch { text = L.Format("Reason", discReason); }
        if (_loggedIn)
        {
            LoseDisplay(text);
        }
        else
        {
            pendingSave = null;
            if (!ending && !lifetime.Closing && !Common.State.CleanupOnly && !startup.Submitted && fallback is LoginMode retry &&
                CanRetry(discReason, badCredentials, loginComplete, _mode == LoginMode.Windows, Common.NoChild()))
            {
                _attempt++;
                if (!startup.TryRemove()) { Fail(L.Get("StartupCleanup")); return; }
                Common.State.BoundChild = null;
                Common.State.Timing.Remove("startupMarkers");
                Common.State.Timing.Remove("startupRepair");
                Common.State.Timing.Remove("child");
                markedBeforeLogin = false;
                Common.State.Connection++;
                _mode = retry;
                BeginInvoke(() =>
                {
                    if (_closing || ending || lifetime.Closing) return;
                    try
                    {
                        if (!Common.NoChild()) throw new InvalidOperationException(L.Get("SessionUnknown"));
                        Connect();
                    }
                    catch (Exception ex) { Fail(text + " " + ex.Message); }
                });
                return;
            }
            Fail(text + L.Get("ManualHint"));
        }
    }

    public void OnFatalError(int errorCode)
    {
        if (_closing) return;
        if (_loggedIn) LoseDisplay(L.Format("Fatal", errorCode));
        else Fail(L.Format("Fatal", errorCode));
    }

    // 登录通知可能只是等待上次注销，真正的失败由 OnDisconnected 处理。
    public void OnLogonError(int error)
    {
        if (_closing || _loggedIn) return;

        badCredentials = error is 0 or -1073741715;
        Common.State.Write("connected", L.Format("LogonNotice", error), _width, _height);
    }

    void Fail(string detail)
    {
        try { Common.State.Write("error", detail, _width, _height); }
        finally { Quit(); }
    }

    /// <summary>从托盘退出时申请注销已核对的子会话。</summary>
    void Shutdown(object? sender, EventArgs args)
    {
        int generation = Common.State.Connection;
        int? child = Common.State.BoundChild;
        if (child is not > 0) { MessageBox.Show(L.Get("SessionIdUnknown"), L.Get("ExitFailed")); return; }
        if (MessageBox.Show(L.Get("ConfirmExit"), L.Get("ExitTitle"), MessageBoxButtons.YesNo,
            MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
        try
        {
            if (_closing || !_loggedIn || generation != Common.State.Connection || child != Common.State.BoundChild)
                throw new InvalidOperationException(L.Get("ConnectionChanged"));
            if (!Common.Testing) return;
            if (lost) throw new InvalidOperationException(L.Get("ConnectionChanged"));
            VerifyOriginal();
            using var c = new AgentClient(Common.State.LaunchId, generation);
            var r = c.Call(new JsonObject { ["op"] = "logoff", ["expectedSession"] = child, ["hostPid"] = Environment.ProcessId }, 500);
            if ((bool?)r["ok"] != true) throw new InvalidOperationException((string?)r["error"]);
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, L.Get("ExitFailed"), MessageBoxButtons.OK, MessageBoxIcon.Information); }
    }

    bool RestoreSelection()
    {
        if (!held) return true;
        try { held = !selection!.Restore(); }
        catch { return false; }
        return !held;
    }

    void CleanupStartup()
    {
        pendingSave = null;
        bool clean = startup.TryRemove();
        if (!RestoreSelection() || !clean)
        {
            bool ended = Common.State.BoundChild == -1;
            Try(() => Common.State.Write(ended ? "ended" : "error",
                (ended ? L.Get("SessionEnded") + " " : "") + L.Get("CleanupPending"), _width, _height));
        }
    }

    void Quit()
    {
        if (_closing) return;
        _closing = true;
        if (explicitQuit && !_loggedIn) _ = channels.CloseManagers();
        watch?.Sample(Common.State.BoundChild, true);
        CleanupStartup();
        _tray.Visible = false;
        BeginInvoke(() =>
        {
            try { ((dynamic)_rdp.Ocx).Disconnect(); } catch { }
            Application.Exit();
        });
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !IsDisposed)
        {
            // 关闭消息循环或异常离开时也要核对临时入口。已清理的项不会再次处理。
            _closing = true;
            CleanupStartup();
            power.Dispose();
            monitor.Dispose();
            resizeTimer.Dispose();
            stopping.Cancel();
            WTSUnRegisterSessionNotification(Handle);
            Try(() => _events?.Disconnect());
            _tray.ContextMenuStrip?.Dispose();
            _tray.Dispose();
            trayIcon?.Dispose();
        }
        base.Dispose(disposing);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // 关闭窗口时仅移回屏幕外，子会话由管理器显式结束。
        if (!_closing && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            if (controlling) HideControl(true);
            else Location = Offscreen;
            return;
        }
        base.OnFormClosing(e);
    }
}
