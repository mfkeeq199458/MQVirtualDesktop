using System.Diagnostics;
using System.Text.Json.Nodes;

namespace MQVirtualDesktop;

// 在客户端准备后台，绝不把启动请求转发给代理。等待超时不终止宿主，也不缓存待执行的应用请求。
internal sealed record DesktopStartup(string State, string Next, string? Launch = null, string? Warning = null)
{
    internal bool Ready => Launch != null;
    internal string Describe() => new JsonObject
    {
        ["state"] = State, ["ready"] = Ready, ["next"] = Next, ["warning"] = Warning,
        ["requiresConfirmation"] = State == "ChildSessionsDisabled",
        ["delivery"] = State == "ChildSessionsDisabled" ? "not_submitted" : null
    }.ToJsonString();

    static DesktopStartup Blocked(string state, string key) => new(state, L.Get(key));

    internal static DesktopStartup? ParentStatus(LocalSession.Phase phase) => phase switch
    {
        LocalSession.Phase.Unlocked => null,
        LocalSession.Phase.Locked => Blocked("Locked", "ParentLocked"),
        LocalSession.Phase.Disconnected => Blocked("Disconnected", "ParentDisconnected"),
        _ => Blocked("Unknown", "DoctorUnknown")
    };

    internal static DesktopStartup Status()
    {
        using var self = Process.GetCurrentProcess();
        if (ParentStatus(LocalSession.Snapshot(self.SessionId).State) is { } blocked) return blocked;
        var snapshot = Common.State.Read();
        if (HostState.IsAlive(snapshot) && (string?)snapshot?["state"] == "signing-out")
            return Blocked("SigningOut", "EndRequested");
        if (HostState.IsAlive(snapshot) && (bool?)snapshot?["testing"] != true &&
            (string?)snapshot?["state"] is "disconnected" or "reconnecting")
        {
            if ((string?)snapshot["usage"]?["recovering"] == "lock") return Blocked("Recovering", "UnlockReview");
            return (string?)snapshot["state"] == "reconnecting" ? Blocked("Reconnecting", "Reconnecting")
                : Blocked("Disconnected", "Reconnect");
        }
        var report = Doctor.Check();
        if (report.Testing) return Blocked("ModeMismatch", "ModeMismatch");
        if (report.WaitingForCredentials) return Blocked("Starting", "DesktopCredentials");
        if (report.Starting) return Blocked("Starting", "DesktopStarting");
        if (report.CanStart || report.State is "ChildSessionsDisabled" or "Connected")
        {
            if (ParentStatus(LocalSession.Snapshot(self.SessionId).State) is { } changed) return changed;
            if (report.DesktopControl) return Blocked("ManualControl", "ControlBusy");
            if (report.State == "ChildSessionsDisabled")
                return File.Exists(HostPath) ? new(report.State, report.Advice) : Blocked("MissingHost", "MissingHost");
            if (report.CanStart && !File.Exists(HostPath)) return Blocked("MissingHost", "MissingHost");
            if (report.CanStart && report.Warning is string warning) return new("Warning", warning);
            return new(report.State, L.Get(report.CanStart ? "DesktopAvailable" : "DesktopReady"),
                report.VerifiedLaunch, report.Warning);
        }
        return new(report.State, report.Advice, Warning: report.Warning);
    }

    static string HostPath => Path.Combine(AppContext.BaseDirectory, "MQVirtualDesktop.Host.exe");

    internal static DesktopStartup Enable()
    {
        var status = Status();
        if (status.State != "ChildSessionsDisabled") return status;
        using var helper = Process.Start(new ProcessStartInfo(HostPath, "enable-child-sessions") { UseShellExecute = false });
        if (helper == null) return Blocked("Failed", "EnableFailed");
        helper.WaitForExit();
        if (helper.ExitCode == 2) return Blocked("Cancelled", "EnableCancelled");
        return helper.ExitCode == 0 && Doctor.Check().CanStart
            ? Blocked("Enabled", "EnabledNext") : Blocked("Failed", "EnableFailed");
    }

    internal static DesktopStartup Ensure(Action<string> claim)
    {
        // 不同对话可同时冷启动。只有首个调用创建宿主，其余调用等候同一次登录。
        using var gate = new Mutex(false, @"Local\MQVirtualDesktop.McpStartup");
        var timer = Stopwatch.StartNew();
        const int budget = 20000;
        try { if (!gate.WaitOne(budget)) return Status(); }
        catch (AbandonedMutexException) { }
        Process? host = null;
        bool holding = true;
        try
        {
            var status = Status();
            if (status.State == "Available")
            {
                try
                {
                    host = Process.Start(new ProcessStartInfo(HostPath, "mcp-host")
                    {
                        WorkingDirectory = AppContext.BaseDirectory, UseShellExecute = false
                    });
                }
                catch (System.ComponentModel.Win32Exception ex)
                {
                    return new("Failed", L.Get("ConnectError") + ex.Message);
                }
                if (host == null) return Blocked("Failed", "DesktopFailed");
            }
            else if (status.State != "Starting") return status;

            using var self = Process.GetCurrentProcess();
            while (timer.ElapsedMilliseconds < budget)
            {
                Thread.Sleep(250);
                if (ParentStatus(LocalSession.Snapshot(self.SessionId).State) is { } interrupted) return interrupted;
                var snapshot = Common.State.Read();
                if (host?.HasExited == true)
                {
                    if (host.ExitCode == 3) return Status();
                    return Blocked("Failed", host.ExitCode switch
                    {
                        2 => "InvalidSize", 4 => "DoctorMissing", 5 => "PendingStartup",
                        6 => "RotationUnsupported", 8 => "ParentLocked", _ => "DesktopFailed"
                    });
                }
                if (snapshot == null || !HostState.IsAlive(snapshot))
                {
                    if (host == null) return Blocked("Failed", "DesktopFailed");
                    continue;
                }
                if (holding && (bool?)snapshot["lifetime"] == true && (string?)snapshot["launchId"] is string launch &&
                    (string?)snapshot["state"] is "connecting" or "connected" or "credentials" or "logged-in")
                {
                    claim(launch);
                    gate.ReleaseMutex();
                    holding = false;
                }
                if ((string?)snapshot["state"] is "connecting" or "connected") continue;
                if ((string?)snapshot["state"] == "error") return Blocked("Failed", "DesktopFailed");
                return Status();
            }
            return Blocked("Starting", "DesktopStarting");
        }
        finally
        {
            host?.Dispose();
            if (holding) gate.ReleaseMutex();
        }
    }
}
