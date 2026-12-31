using System.Diagnostics;
using System.Text.Json.Nodes;

namespace MQVirtualDesktop;

// 在客户端准备后台，绝不把启动请求转发给代理。等待超时不终止宿主，也不缓存待执行的应用请求。
internal sealed record DesktopStartup(string State, string Next, string? Launch = null, string? Warning = null)
{
    internal bool Ready => Launch != null;
    internal string Describe() => new JsonObject
    {
        ["state"] = State, ["ready"] = Ready, ["next"] = Next, ["warning"] = Warning
    }.ToJsonString();

    static DesktopStartup Blocked(string state, string key) => new(state, L.Get(key));

    internal static DesktopStartup Status()
    {
        var report = Doctor.Check();
        if (report.Testing) return Blocked("ModeMismatch", "ModeMismatch");
        if (report.WaitingForCredentials) return Blocked("Starting", "DesktopCredentials");
        if (report.Starting) return Blocked("Starting", "DesktopStarting");
        if (report.CanStart || report.State == "Connected")
        {
            if (!LocalSession.CurrentUnlocked()) return Blocked("Locked", "ParentLocked");
            if (report.DesktopControl) return Blocked("ManualControl", "ControlBusy");
            if (report.CanStart && !File.Exists(HostPath)) return Blocked("MissingHost", "MissingHost");
            if (report.CanStart && report.Warning is string warning) return new("Warning", warning);
            return new(report.State, L.Get(report.CanStart ? "DesktopAvailable" : "DesktopReady"),
                report.VerifiedLaunch, report.Warning);
        }
        return new(report.State, report.Advice, Warning: report.Warning);
    }

    static string HostPath => Path.Combine(AppContext.BaseDirectory, "MQVirtualDesktop.Host.exe");

    internal static DesktopStartup Ensure()
    {
        // 不同对话可同时冷启动。只有首个调用创建宿主，其余调用等候同一次登录。
        using var gate = new Mutex(false, @"Local\MQVirtualDesktop.McpStartup");
        var timer = Stopwatch.StartNew();
        const int budget = 20000;
        try { if (!gate.WaitOne(budget)) return Status(); }
        catch (AbandonedMutexException) { }
        Process? host = null;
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

            while (timer.ElapsedMilliseconds < budget)
            {
                Thread.Sleep(250);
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
                if ((string?)snapshot["state"] is "connecting" or "connected") continue;
                if ((string?)snapshot["state"] == "error") return Blocked("Failed", "DesktopFailed");
                return Status();
            }
            return Blocked("Starting", "DesktopStarting");
        }
        finally
        {
            host?.Dispose();
            gate.ReleaseMutex();
        }
    }
}
