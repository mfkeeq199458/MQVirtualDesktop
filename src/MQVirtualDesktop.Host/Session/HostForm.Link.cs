using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Timer = System.Windows.Forms.Timer;

namespace MQVirtualDesktop;

public sealed partial class HostForm
{
    readonly bool targeted;
    readonly Timer monitor = new() { Interval = 900 };
    readonly Timer resizeTimer = new() { Interval = 350 };
    readonly CancellationTokenSource stopping = new();
    readonly int parent = System.Diagnostics.Process.GetCurrentProcess().SessionId;
    long startedAt, reconnectStarted;
    bool lost, locked, reconnecting, checking, ending, awaitingAgent, probing;
    string? frozenKeys;
    long parentLogon;
    LocalSession.Child? originalChild;
    bool lockRecovery;
    long reviewStarted;

    bool SameLogin() => parentLogon > 0 && LocalSession.Snapshot(parent).Logon == parentLogon &&
        originalChild is { } child && child.Id == Common.State.BoundChild && LocalSession.Matches(child, LocalSession.CurrentChild());

    void PauseForLock()
    {
        locked = true;
        reviewStarted = 0;
        if (lost && !reconnecting) return;
        lockRecovery = !Common.Testing && !lost && !ending && !lifetime.Closing && !UserControl &&
            !Common.State.CleanupOnly && resize == null && submittedAfter < 0 && SameLogin();
        LoseDisplay(L.Get("ParentLocked"), lockRecovery);
    }

    void RecoverLock()
    {
        if (!lockRecovery || !lost || locked || reconnecting || ending || _closing) return;
        try
        {
            if (!SameLogin() || !LocalSession.Unlocked(parent) || !WtsActive() ||
                (int)((dynamic)_rdp.Ocx).Connected != 1) throw new IOException();
            VerifyOriginal();
            var proof = AgentCall("host_check");
            if ((bool?)proof["stable"] != true)
            {
                if (reviewStarted == 0) reviewStarted = Environment.TickCount64;
                if (Environment.TickCount64 - reviewStarted < 45000) return;
                throw new IOException();
            }
            Reconnect(automatic: true);
        }
        catch
        {
            lockRecovery = false;
            Common.State.Lifetime = UsageStatus();
            if (!awaitingAgent) Try(() => Common.State.Write("disconnected", L.Get("VerifyLink"), _width, _height));
        }
    }
    bool cancelledSystemExit;
    sealed record ResizeRequest(int Revision, int Generation, Canvas? Target, string Operation);
    ResizeRequest? resize;
    bool dropScaleFinish;
    int resizeRevision, resizeUpdates, actualWidth, actualHeight;
    sealed record Reminder(string Key, string Id, int Slot);
    readonly ToolStripMenuItem requestMenu = new() { Visible = false };
    Reminder[] offered = [];
    int notificationCount;
    int missing;

    [DllImport("wtsapi32.dll")] static extern bool WTSRegisterSessionNotification(nint handle, int flags);
    [DllImport("wtsapi32.dll")] static extern bool WTSUnRegisterSessionNotification(nint handle);
    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode)]
    static extern bool WTSQuerySessionInformation(nint server, int session, int info, out nint buffer, out int size);
    [DllImport("wtsapi32.dll")] static extern void WTSFreeMemory(nint buffer);

    // 每次 Connect 独立订阅。拆除旧控件并不能保证已排队的 COM 事件消失。
    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    public sealed class ConnectionEvents(HostForm owner, int attempt) : IMsTscAxEvents
    {
        bool Current => !owner._closing && owner._attempt == attempt;
        public void OnConnected() { if (Current) owner.OnConnected(); }
        public void OnLoginComplete() { if (Current) owner.OnLoginComplete(); }
        public void OnDisconnected(int discReason) { if (Current) owner.OnDisconnected(discReason); }
        public void OnFatalError(int errorCode) { if (Current) owner.OnFatalError(errorCode); }
        public void OnLogonError(int error) { if (Current) owner.OnLogonError(error); }
    }

    void Stamp(string key) => Common.State.Timing[key] = Environment.TickCount64 - startedAt;

    void Isolation()
    {
        dynamic adv = ((dynamic)_rdp.Ocx).AdvancedSettings9;
        if (DesktopWindows.IsWindowEnabled(Handle) != controlling ||
            ((DesktopWindows.GetWindowLongPtr(Handle, -20).ToInt64() & WS_EX_NOACTIVATE) == 0) != controlling ||
            (bool)adv.GrabFocusOnConnect)
            throw new InvalidOperationException(L.Get("HostActivation"));
        if ((bool)adv.RedirectClipboard) throw new InvalidOperationException(L.Get("ClipboardIsolation"));
        if ((bool)adv.RedirectDrives || (bool)adv.RedirectPrinters || (bool)adv.RedirectSmartCards)
            throw new InvalidOperationException(L.Get("RedirectUnsafe"));
    }

    static bool WtsActive()
    {
        if (Common.State.BoundChild is not int child || !WTSQuerySessionInformation(0, child, 8, out var ptr, out int bytes))
            return false;
        try { return bytes >= 4 && Marshal.ReadInt32(ptr) == 0; }
        finally { WTSFreeMemory(ptr); }
    }

    static void VerifyOriginal()
    {
        if (Common.State.BoundChild is not int child || !Common.WTSGetChildSessionId(out var id) || id != child)
            throw new InvalidOperationException(L.Get("VerifyLink"));
        using var p = Process.GetProcessById(Common.State.AgentPid);
        if (p.HasExited || p.SessionId != child || p.StartTime.ToUniversalTime().Ticks != Common.State.AgentStarted ||
            !string.Equals(p.MainModule?.FileName, Application.ExecutablePath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(L.Get("VerifyLink"));
    }

    JsonObject AgentCall(string op, int timeout = 600, int revision = 0, int? expectedGeneration = null, long? observed = null)
    {
        var state = Common.State;
        var child = state.BoundChild;
        int generation = expectedGeneration ?? state.Connection;
        if (child == null || generation != state.Connection) throw new InvalidOperationException(L.Get("VerifyLink"));
        using var self = Process.GetCurrentProcess();
        using var c = new AgentClient(state.LaunchId, generation);
        long start = self.StartTime.ToUniversalTime().Ticks;
        var r = c.Call(new JsonObject
        {
            ["op"] = op, ["hostPid"] = self.Id, ["hostStarted"] = start, ["session"] = child, ["parent"] = parent,
            ["forLock"] = op == "host_freeze" && lockRecovery,
            ["restore"] = op == "host_open" && lockRecovery ? System.Text.Json.JsonSerializer.SerializeToNode(lifetime.RecoveryUses()) : null,
            ["parentLogon"] = parentLogon, ["childLogon"] = originalChild?.Logon,
            ["keys"] = frozenKeys, ["revision"] = revision, ["cleanupOnly"] = state.CleanupOnly,
            ["scaleIdle"] = op == "host_beat" && resize == null,
            ["observed"] = op is "host_beat" or "host_open" ? observed ?? Environment.TickCount64 : null
        }, timeout, op.StartsWith("host_probe", StringComparison.Ordinal) ? 5000 : op == "host_freeze" ? 500 : SessionLink.BeatTimeoutMs);
        if ((bool?)r["ok"] != true) throw new InvalidOperationException((string?)r["error"] ?? L.Get("VerifyLink"));
        if (generation != state.Connection || (string?)r["launchId"] != state.LaunchId || (int?)r["parent"] != parent ||
            (int?)r["session"] != child || (int?)r["hostPid"] != self.Id || (long?)r["hostStarted"] != start ||
            (int?)r["pid"] != c.ServerPid || (long?)r["started"] != c.ServerStarted ||
            state.AgentPid != 0 && (state.AgentPid != c.ServerPid || state.AgentStarted != c.ServerStarted) ||
            op != "host_check" && ((int?)r["connection"] != generation || (bool?)r["cleanupOnly"] != state.CleanupOnly))
            throw new InvalidOperationException(L.Get("VerifyLink"));
        return r;
    }

    async void MonitorDisplay(object? sender, EventArgs args)
    {
        if (checking || probing || _closing || !_loggedIn) return;
        checking = true;
        int generation = Common.State.Connection;
        try
        {
            if (lost && power.Status == "failed") UpdatePower(null);
            bool conflict = watch?.Conflict == true;
            watch?.Sample(Common.State.BoundChild);
            if (!conflict && watch?.Conflict == true && !lost)
            {
                Common.State.Write("logged-in", LoginNotice(), _width, _height);
                ShowWarning(L.Get("ParentConflict"));
            }
            if (Common.NoChild())
            {
                // 暂时查询不到会话号不能等同于已注销。原进程仍活着时保留宿主。
                if (++missing >= 2 && OriginalExited())
                {
                    UpdatePower(null);
                    Common.State.Lifetime = UsageStatus();
                    SessionLog.Write("ended", Common.State.BoundChild);
                    Common.State.BoundChild = -1;
                    Common.State.Write("ended", L.Get("SessionEnded"), _width, _height);
                    if (explicitQuit) { lifetime.SystemEnding(true); await channels.CloseManagers(); }
                    Quit();
                    return;
                }
            }
            else missing = 0;
            var phaseNow = LocalSession.Snapshot(parent).State;
            if (phaseNow != LocalSession.Phase.Unlocked)
            {
                if (phaseNow == LocalSession.Phase.Locked) PauseForLock();
                else LoseDisplay(L.Get("ParentLocked"));
                return;
            }
            if (!Common.Testing) locked = false;
            if (reconnecting || locked || ending) return;
            if (lockRecovery && !awaitingAgent) { RecoverLock(); return; }
            if (lost)
            {
                if (awaitingAgent)
                {
                    // 失联时原管道也可能暂时无应答。只恢复手动重接入口，不续期、不恢复任务。
                    VerifyOriginal();
                    var proof = await Task.Run(() => AgentCall("host_check", expectedGeneration: generation));
                    if (!awaitingAgent || !lost || _closing || locked || ending || generation != Common.State.Connection ||
                        (bool?)proof["available"] != false || (bool?)proof["stable"] != true ||
                        (string?)proof["keys"] is not string keys || frozenKeys != null && frozenKeys != keys) return;
                    VerifyOriginal();
                    frozenKeys = keys;
                    Common.State.Write("disconnected", L.Get(cancelledSystemExit ? "EndCancelled" : "LinkLost"), _width, _height);
                    cancelledSystemExit = false;
                    awaitingAgent = false;
                }
                return;
            }
            long observed = Environment.TickCount64;
            VerifyOriginal();
            if ((int)((dynamic)_rdp.Ocx).Connected != 1 || !WtsActive()) throw new IOException(L.Get("LinkLost"));
            Isolation();
            var r = await Task.Run(() => AgentCall("host_beat", expectedGeneration: generation, observed: observed));
            if (_closing || lost || generation != Common.State.Connection) return;
            // 等待代理响应时也可能发生锁定，不能继续使用上一轮的运行状态申请防睡眠。
            var afterBeat = LocalSession.Snapshot(parent).State;
            if (afterBeat != LocalSession.Phase.Unlocked)
            {
                if (afterBeat == LocalSession.Phase.Locked) PauseForLock();
                else LoseDisplay(L.Get("ParentLocked"));
                return;
            }
            if ((bool?)r["available"] != true || Environment.TickCount64 - observed >= SessionLink.BeatTimeoutMs)
                throw new IOException(L.Get("ConnectionChanged"));
            RememberDisplay(r);
            if (!Common.Testing) UpdatePower(r["cleanupState"] as JsonObject);
            if (r["cleanupState"] is JsonObject states)
                lifetime.Observe(token => (string?)states[token] ?? "absent");
            if (r["scaleRevision"] is JsonValue rev && resize == null)
            {
                resizeRevision = rev.GetValue<int>();
                resize = new(resizeRevision, generation,
                    new Canvas("auto", (int)r["scaleWidth"]!, (int)r["scaleHeight"]!), "adaptive");
                ApplyResize(this, EventArgs.Empty);
            }
            if (r["requests"] is JsonArray requests) UpdateRequests(requests);
            bool update = false;
            string? phase = (string?)r["shutdown"];
            int attempt = (int)r["shutdownAttempt"]!;
            bool newAttempt = Common.State.ShutdownAttempt != attempt;
            if (!Common.State.ObserveAttempt(attempt)) return;
            ObserveShutdown(phase, attempt);
            var cancelled = SessionShutdown.Notice((string?)r["shutdownReason"]);
            if (phase != shutdownState || newAttempt)
            {
                if (phase == "cancelled" && attempt > 0 && !Common.Testing)
                    ShowWarning(cancelled);
                shutdownState = phase;
                update = true;
            }
            if (!Common.Testing)
            {
                var summary = UsageStatus();
                if (!JsonNode.DeepEquals(summary, Common.State.Lifetime))
                {
                    Common.State.Lifetime = summary;
                    update = true;
                    SessionLog.Write("lifetime-" + (string?)summary["desktop"], Common.State.BoundChild);
                }
            }
            if (Common.State.Adaptive && resize == null && (bool?)r["resizing"] == false &&
                actualWidth > 0 && actualHeight > 0 && (actualWidth != _width || actualHeight != _height))
            {
                _width = actualWidth;
                _height = actualHeight;
                update = true;
            }
            if (r["firstFrame"] is JsonValue value && value.TryGetValue<long>(out var ms) && ms > 0 &&
                Common.State.Timing["firstFrame"] == null)
            {
                Common.State.Timing["firstFrame"] = ms;
                update = true;
            }
            if (update && !(submittedAfter >= 0 && attempt <= submittedAfter)) Common.State.Write(phase is "checking" or "requested" ? "signing-out" :
                phase == "unknown" ? "unknown" : "logged-in", phase switch
                {
                    "checking" or "requested" => L.Get("EndRequested"), "cancelled" => cancelled,
                    "unknown" => L.Get("VerifyLink"), _ => LoginNotice()
                }, _width, _height);
        }
        catch (Exception e)
        {
            if (!_closing && !lost && generation == Common.State.Connection)
            {
                if (e.Message == L.Get("ParentLocked") && LocalSession.Snapshot(parent).State == LocalSession.Phase.Locked)
                    PauseForLock();
                else LoseDisplay(e.Message);
            }
        }
        finally { checking = false; CheckUsage(); }
    }

    string? shutdownState = "idle";
    static bool OriginalExited()
    {
        try
        {
            using var agent = Process.GetProcessById(Common.State.AgentPid);
            return agent.HasExited || agent.StartTime.ToUniversalTime().Ticks != Common.State.AgentStarted;
        }
        catch (ArgumentException) { return true; }
        catch { return false; }
    }

    void LoseDisplay(string message, bool forLock = false)
    {
        if (_closing) return;
        if (lost && !reconnecting)
        {
            if (lockRecovery && !forLock)
            {
                lockRecovery = false;
                Common.State.Lifetime = UsageStatus();
                Try(() => Common.State.Write(awaitingAgent ? "unknown" : "disconnected", message, _width, _height));
            }
            return;
        }
        if (!forLock) lockRecovery = false;
        UpdatePower(null);
        SessionLog.Write("display-lost", Common.State.BoundChild);
        HideControl(false);
        controlHeld = false;
        if (!forLock) ++_attempt;
        lost = true;
        Common.State.Lifetime = UsageStatus();
        requestMenu.Visible = false;
        reconnecting = false;
        resizeTimer.Stop();
        resize = null;
        awaitingAgent = true;
        // 先停止新请求，再等可能已经失去应答的代理。代理的独立租期仍能撤销在途许可。
        Try(() => Common.State.Write("unknown", L.Get("VerifyLink"), _width, _height));
        try
        {
            var frozen = AgentCall("host_freeze", 250);
            // 在途操作尚未退出时 keys 为空。仅确认连接已冻结，重接前必须再次取得稳定名单。
            var keys = (string?)frozen["keys"];
            if ((bool?)frozen["available"] != false || frozenKeys != null && keys != frozenKeys) throw new IOException();
            frozenKeys = keys;
            Common.State.Write("disconnected", message, _width, _height);
            awaitingAgent = false;
        }
        catch
        {
            lockRecovery = false;
            Common.State.Lifetime = UsageStatus();
            Common.State.Write("unknown", L.Get("VerifyLink"), _width, _height);
        }
    }

    void ReconnectFromTray(object? sender, EventArgs args)
    {
        try { Reconnect(); }
        catch (Exception e) { MessageBox.Show(e.Message, L.Get("Reconnect")); }
    }

    void Reconnect(bool automatic = false)
    {
        if (_closing || lifetime.Closing && (submittedAfter < 0 || exiting) || !_loggedIn || locked || ending || awaitingAgent || !lost || reconnecting ||
            !LocalSession.Unlocked(parent))
            throw new InvalidOperationException(L.Get("Unavailable"));
        if (!automatic && lockRecovery) throw new InvalidOperationException(L.Get("UnlockReview"));
        VerifyOriginal();
        var before = AgentCall("host_check");
        if ((bool?)before["awaitingSignOut"] != false) throw new InvalidOperationException(L.Get("EndRequested"));
        if ((bool?)before["stable"] != true || frozenKeys != null && frozenKeys != (string?)before["keys"])
            throw new InvalidOperationException(L.Get("VerifyLink"));
        // A frozen agent cannot deliver a cancellation heartbeat. Only reopen after its
        // authenticated check confirms that no sign-out is outstanding.
        if (submittedAfter >= 0)
        {
            if ((bool?)before["available"] != false || (string?)before["shutdown"] is not ("idle" or "cancelled" or "unknown"))
                throw new InvalidOperationException(L.Get("VerifyLink"));
            CancelExit();
        }
        frozenKeys = (string)before["keys"]!;
        reconnecting = true;
        reconnectStarted = Environment.TickCount64;
        Common.State.Connection++;
        try
        {
            Common.State.Write("reconnecting", null, _width, _height);
            if ((int)((dynamic)_rdp.Ocx).Connected == 1 && WtsActive())
            {
                // 系统已自动恢复画面，仍需通过同一组复核并重新绑定回调。
                _events?.Disconnect();
                _events = new AxHost.ConnectionPointCookie(_rdp.Ocx, new ConnectionEvents(this, ++_attempt), typeof(IMsTscAxEvents));
                ValidateReconnect();
            }
            else
            {
                if (automatic) throw new IOException(L.Get("VerifyLink"));
                loginComplete = false;
                Connect(reconnect: true);
            }
        }
        catch { LoseDisplay(L.Get("VerifyLink")); throw; }
    }

    void ValidateReconnect()
    {
        VerifyOriginal();
        Isolation();
        if (locked || !WtsActive()) throw new InvalidOperationException(L.Get("LinkLost"));
        if (lockRecovery && !SameLogin()) throw new IOException(L.Get("VerifyLink"));
        var reply = AgentCall("host_open");
        if ((string?)reply["keys"] != frozenKeys || (bool?)reply["available"] != true)
            throw new InvalidOperationException(L.Get("VerifyLink"));
        RememberDisplay(reply);
        Common.State.Timing["reconnect"] = Environment.TickCount64 - reconnectStarted;
        lost = reconnecting = lockRecovery = false;
        Common.State.Lifetime = UsageStatus();
        Common.State.Write("logged-in", LoginNotice(), _width, _height);
        SessionLog.Write("reconnected", Common.State.BoundChild);
        frozenKeys = null;
    }

    async Task<JsonObject> ControlRequest(string op, string? preset)
    {
        if (_closing || lifetime.Closing && op != "reconnect") throw new InvalidOperationException(L.Get("HostLost"));
        switch (op)
        {
            case "control" when !Common.Testing:
                ShowControl();
                return new() { ["accepted"] = true, ["window"] = Handle.ToInt64() };
            case "release" when !Common.Testing: HideControl(true); break;
            case "reconnect": Reconnect(); break;
            case "cancel" when !_loggedIn: CancelLogin(); break;
            case "probe" when Common.Testing && _loggedIn && !lost:
                probing = true;
                try
                {
                    // 先让可能在途的心跳结束。切换测试输入桌面期间不把它误判为父会话失联。
                    int generation = Common.State.Connection;
                    long limit = Environment.TickCount64 + 2500;
                    while (checking && Environment.TickCount64 < limit) await Task.Delay(20);
                    void Current()
                    {
                        if (checking || lost || locked || ending || _closing || generation != Common.State.Connection)
                            throw new InvalidOperationException(L.Get("VerifyLink"));
                        VerifyOriginal();
                    }
                    Current();
                    string before = DesktopProbe.SampleRdp(_rdp.Handle, actualWidth, actualHeight);
                    AgentCall("host_beat");
                    var report = AgentCall("host_probe")["probe"]!.AsObject();
                    try
                    {
                        // 让宿主消息循环继续处理 ActiveX 重绘，不能在此阻塞界面线程。
                        await Task.Delay(800);
                        Current();
                        report["before"] = before;
                        report["rdp"] = DesktopProbe.SampleRdp(_rdp.Handle, actualWidth, actualHeight);
                    }
                    finally { report["restored"] = (bool?)AgentCall("host_probe_end")["probe"]?["restored"]; }
                    await Task.Delay(500);
                    Current();
                    report["after"] = DesktopProbe.SampleRdp(_rdp.Handle, actualWidth, actualHeight);
                    report["followed"] = before.Split(',').Contains("different") && (string?)report["rdp"] == "marker" &&
                        (bool?)report["restored"] == true && ((string)report["after"]!).Split(',').Contains("different");
                    return report;
                }
                finally { probing = false; }
            case "test_silence" when Common.Testing && _loggedIn && !lost:
                AgentCall("host_test_silence");
                break;
            case "test_lock" when Common.Testing && _loggedIn && !lost:
                SessionMessage(0x02B1, 7, parent);
                break;
            case "test_unlock" when Common.Testing && locked:
                SessionMessage(0x02B1, 8, parent);
                break;
            case "test_end_cancel" when Common.Testing && _loggedIn && !lost:
                SessionMessage(0x0011, 0, 0);
                SessionMessage(0x0016, 0, 0);
                break;
            case "disconnect" when Common.Testing && _loggedIn && !lost:
                LoseDisplay(L.Get("LinkLost"));
                ((dynamic)_rdp.Ocx).Disconnect();
                break;
            case "test_requests" when Common.Testing && _loggedIn && !lost:
                return new()
                {
                    ["notifications"] = notificationCount,
                    ["items"] = new JsonArray(requestMenu.DropDownItems.Cast<ToolStripItem>().Select(item =>
                        (JsonNode)new JsonObject { ["key"] = ((Reminder)item.Tag!).Key, ["id"] = ((Reminder)item.Tag!).Id,
                            ["slot"] = ((Reminder)item.Tag!).Slot, ["text"] = item.Text }).ToArray())
                };
            case "test_drop_scale" when Common.Testing && Common.State.Adaptive && _loggedIn && !lost && resize == null:
                dropScaleFinish = true;
                return new() { ["armed"] = true };
            case "test_resize_state" when Common.Testing && _loggedIn && !lost:
                return new() { ["updates"] = resizeUpdates, ["active"] = resize != null, ["revision"] = resizeRevision };
            case "resize" or "measure":
            case "test_partial" or "test_reject" or "test_unconfirmed" when Common.Testing:
                if (!_loggedIn || Common.State.CleanupOnly || lost || locked || ending || reconnecting)
                    throw new InvalidOperationException(L.Get("Unavailable"));
                if (Common.State.Adaptive && (op != "measure" || resize != null))
                    throw new InvalidOperationException(L.Get("LayoutBusy"));
                bool measure = op == "measure";
                if (measure && resize != null) throw new InvalidOperationException(L.Get("LayoutBusy"));
                Canvas? target = measure ? null : Canvas.For(preset ?? "");
                var request = new ResizeRequest(checked(++resizeRevision), Common.State.Connection, target, op);
                resizeTimer.Stop();
                resize = null;
                AgentCall(measure ? "host_remeasure" : "host_resize", revision: request.Revision);
                resize = request;
                resizeTimer.Tick -= ApplyResize;
                resizeTimer.Tick += ApplyResize;
                resizeTimer.Start();
                break;
            default: throw new InvalidOperationException(L.Get("Unavailable"));
        }
        return new() { ["accepted"] = true };
    }

    void RememberDisplay(JsonObject reply)
    {
        if ((bool?)reply["resizing"] != false || (int?)reply["width"] is not > 0 || (int?)reply["height"] is not > 0) return;
        actualWidth = (int)reply["width"]!;
        actualHeight = (int)reply["height"]!;
    }

    async void ApplyResize(object? sender, EventArgs args)
    {
        resizeTimer.Stop();
        if (resize is not { } request) return;
        bool Current() => !_closing && !lost && ReferenceEquals(resize, request) && request.Generation == Common.State.Connection;
        try
        {
            if (!Current()) return;
            VerifyOriginal();
            Isolation();
            if (request.Operation == "adaptive")
            {
                var old = new Canvas("original", actualWidth, actualHeight);
                async Task<bool> Apply(Canvas size, bool restore)
                {
                    if (!Current() || locked || ending || controlling || !LocalSession.Unlocked(parent))
                        throw new InvalidOperationException(L.Get("Unavailable"));
                    VerifyOriginal();
                    Isolation();
                    try
                    {
                        ((dynamic)_rdp.Ocx).UpdateSessionDisplaySettings((uint)size.Width, (uint)size.Height, 0u, 0u, 0u, 100u, 100u);
                    }
                    catch (COMException) { /* 以两次代理回读为准 */ }
                    await Task.Delay(750);
                    if (!Current()) throw new IOException(L.Get("HostLost"));
                    AgentCall("host_scale_sample", revision: request.Revision);
                    await Task.Delay(200);
                    if (!Current() || !LocalSession.Unlocked(parent)) throw new IOException(L.Get("HostLost"));
                    VerifyOriginal();
                    Isolation();
                    if (Common.Testing && dropScaleFinish && !restore)
                    {
                        dropScaleFinish = false;
                        throw new IOException(L.Get("DisplayChanged"));
                    }
                    var result = AgentCall(restore ? "host_scale_restore" : "host_scale_finish", revision: request.Revision);
                    if ((bool?)result["scaleRejected"] == true) return false;
                    RememberDisplay(result);
                    return true;
                }
                // 仅代理明确拒绝才恢复原尺寸。回执丢失时不得改动可能已放行输入的桌面。
                if (!await Apply(request.Target!.Value, false) && !await Apply(old, true))
                    throw new InvalidOperationException(L.Get("ScaleFailed"));
                if (!Current()) return;
                _width = actualWidth;
                _height = actualHeight;
                Common.State.Write("logged-in", LoginNotice(), _width, _height);
                return;
            }
            if (request.Target is { } canvas)
            {
                _width = canvas.Width;
                _height = canvas.Height;
                Common.State.Write("logged-in", LoginNotice(), _width, _height);
                // 验收时只替换实际发给控件的尺寸或模拟拒绝，回读始终由真实代理完成。
                if (request.Operation != "test_reject")
                {
                    var send = request.Operation == "test_partial" ? Canvas.For("dual") : canvas;
                    resizeUpdates++;
                    dynamic rdp = _rdp.Ocx;
                    try { rdp.UpdateSessionDisplaySettings((uint)send.Width, (uint)send.Height, 0u, 0u, 0u, 100u, 100u); }
                    catch (COMException) { /* 由代理回读拒绝或部分应用后的实际尺寸。 */ }
                }
                await Task.Delay(750);
            }
            if (!Current()) return;
            AgentCall("host_sample", revision: request.Revision);
            await Task.Delay(200);
            if (!Current()) return;
            if (request.Operation == "test_unconfirmed") throw new TimeoutException();
            VerifyOriginal();
            Isolation();
            var measured = AgentCall("host_measure", revision: request.Revision);
            if (!Current()) return;
            RememberDisplay(measured);
            string? detail = actualWidth == _width && actualHeight == _height ? LoginNotice() : L.Get("DisplayApplied");
            Common.State.Write("logged-in", detail, _width, _height);
        }
        catch
        {
            if (Current()) Try(() => Common.State.Write("logged-in", L.Get("DisplayChanged"), _width, _height));
        }
        finally { if (ReferenceEquals(resize, request)) resize = null; }
    }

    static void PauseAllTasks(object? sender, EventArgs args)
    {
        try
        {
            using var client = new AgentClient(Common.State.LaunchId, Common.State.Connection);
            var reply = client.Call(new() { ["op"] = "pause_all" });
            if ((bool?)reply["ok"] != true) throw new IOException((string?)reply["error"]);
            MessageBox.Show(Manager.PauseNotice(reply), L.Get("PauseAll"), MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception e) { MessageBox.Show(e.Message, L.Get("PauseAll")); }
    }

    void ShowWarning(string message)
    {
        notificationCount++;
        Try(() => _tray.ShowBalloonTip(5000, L.Get("TrayTitle"), message, ToolTipIcon.Warning));
    }

    void UpdateRequests(JsonArray requests)
    {
        // 协助请求只更新托盘菜单，不弹出系统通知。
        var pending = requests.OfType<JsonObject>().Where(item => (bool?)item["taking"] != true)
            .Select(item => new Reminder((string)item["key"]!, (string)item["id"]!, (int)item["slot"]!))
            .OrderBy(item => item.Slot).ToArray();
        if (!pending.SequenceEqual(offered))
        {
            foreach (var old in requestMenu.DropDownItems.Cast<ToolStripItem>().ToArray()) old.Dispose();
            foreach (var entry in pending)
            {
                var item = new ToolStripMenuItem(L.Format("AreaName", entry.Slot)) { Tag = entry };
                item.Click += (_, _) => OpenRequest(entry);
                requestMenu.DropDownItems.Add(item);
            }
            offered = pending;
            requestMenu.Text = L.Format("PendingHelp", pending.Length);
        }
        requestMenu.Visible = pending.Length != 0;
    }

    void OpenRequest(Reminder item)
    {
        if (lost || _closing || !offered.Contains(item)) return;
        try
        {
            VerifyOriginal();
            using var c = new AgentClient(Common.State.LaunchId, Common.State.Connection);
            var reply = c.Call(new() { ["op"] = "ping" });
            if ((bool?)reply["ok"] != true || (bool?)reply["available"] != true ||
                (string?)reply["launchId"] != Common.State.LaunchId || (int?)reply["connection"] != Common.State.Connection ||
                (int?)reply["session"] != Common.State.BoundChild ||
                !reply["tasks"]!.AsArray().Any(t => (string?)t?["key"] == item.Key && (int?)t?["slot"] == item.Slot &&
                    (string?)t?["requestId"] == item.Id && (string?)t?["requestState"] == "pending")) return;
            Process.Start(Application.ExecutablePath, $"manage {Common.State.LaunchId} {item.Key} {item.Id}")?.Dispose();
        }
        catch { }
    }

    protected override void WndProc(ref Message m)
    {
        SessionMessage(m.Msg, m.WParam, m.LParam);
        base.WndProc(ref m);
    }

    void SessionMessage(int message, nint wParam, nint lParam)
    {
        if (!_closing && message == 0x0218 && (int)wParam is 4 or 7 or 18 && _loggedIn)
            LoseDisplay(L.Get("LinkLost"));
        if (!_closing && message == 0x02B1 && (int)lParam == parent)
        {
            if ((int)wParam is 2 or 4 or 7)
            {
                if ((int)wParam == 7 && _loggedIn) { PauseForLock(); return; }
                locked = true;
                if (_loggedIn) LoseDisplay(L.Get("LinkLost"));
                else Fail(L.Get("LinkLost"));
            }
            else if ((int)wParam is 1 or 3 or 8)
            {
                if ((int)wParam != 8 && lockRecovery) LoseDisplay(L.Get("LinkLost"));
                locked = !LocalSession.Unlocked(parent);
                if (!locked && lockRecovery) BeginInvoke(() => MonitorDisplay(this, EventArgs.Empty));
            }
        }
        if (_closing || message is not (0x0011 or 0x0016)) return;
        bool begin = message == 0x0011 || wParam != 0;
        ending = begin;
        if (ending) UpdatePower(null);
        lifetime.SystemEnding(ending);
        if (message == 0x0011 && !_loggedIn) ++_attempt;
        // Never wait on the agent, registry or RDP while answering Windows' query.
        BeginInvoke(() =>
        {
            if (_closing) return;
            if (begin)
            {
                if (_loggedIn && (!lost || lockRecovery)) LoseDisplay(L.Get(ending ? "LinkLost" : "EndCancelled"));
                CleanupStartup();
            }
            else if (!_loggedIn) Quit();
            else if (lost)
            {
                // After cancellation re-verify the frozen agent before offering manual reconnect.
                cancelledSystemExit = awaitingAgent;
                Try(() => Common.State.Write(awaitingAgent ? "unknown" : "disconnected", L.Get("EndCancelled"), _width, _height));
            }
        });
    }
}
