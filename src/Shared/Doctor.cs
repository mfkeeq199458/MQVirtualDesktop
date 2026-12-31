using Microsoft.Win32;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MQVirtualDesktop;

/// <summary>只读检查。报告从有限的结果码和数字生成，绝不复制状态文件、异常正文或任务数据。</summary>
internal sealed class Doctor
{
    internal sealed record Row(string Check, string Result, long ElapsedMs, int? Error = null);
    static readonly JsonSerializerOptions ReportOptions = new()
        { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    readonly List<Row> rows = [];
    readonly Dictionary<string, long> timing = [];
    int parent, child = -1;
    public string State { get; private set; } = "Unknown";
    public bool CanStart => State == "Available";
    internal bool Testing { get; private set; }
    internal bool DesktopControl { get; private set; }
    internal bool WaitingForCredentials { get; private set; }
    internal bool Starting { get; private set; }
    internal string? VerifiedLaunch { get; private set; }
    public bool CanTarget => rows.Any(r => r.Check == "targetedAgent" && r.Result == "absent");
    // 只根据本地检查生成固定提醒。无需读取远控日志、连接信息或窗口内容。
    internal static string? WarningFor(IEnumerable<Row> checks)
    {
        var notices = new List<string>();
        foreach (var row in checks)
        {
            if (row.Check != "Raycast" || row.Result == "absent") continue;
            if (row.Result == "unknown") notices.Add(L.Format("DoctorResidentUnknown", row.Check));
            notices.Add(L.Get("DoctorRaycast"));
        }
        return notices.Count == 0 ? null : string.Join("\n", notices);
    }
    public string? Warning => WarningFor(rows);
    public string Advice => L.Get(State switch
    {
        "ChildSessionsDisabled" => "EnableNext", "Unsupported" => "ChildUnsupported", "RdpMissing" => "RdpMissing",
        "Available" => "DoctorReady", "Connected" => "DoctorOnline", "Occupied" => "DoctorBusy",
        "HostMissing" => "DoctorHostMissing", "ExitOnly" => "OnlySignOut", "Recovery" => "DoctorRecover", "Unavailable" => "DoctorMissing",
        _ => "DoctorUnknown"
    });

    public string Summary() => JsonSerializer.Serialize(new
    {
        version = typeof(Doctor).Assembly.GetName().Version?.ToString(),
        parentSession = parent, childSession = child, state = State, next = Advice, warning = Warning,
        checks = rows, timingMs = timing
    }, ReportOptions);

    string Read(string name, Func<string> probe)
    {
        var clock = Stopwatch.StartNew();
        string value;
        int? code = null;
        try { value = probe(); }
        catch (Exception e)
        {
            code = e is System.ComponentModel.Win32Exception w ? w.NativeErrorCode : e.HResult;
            value = e is EntryPointNotFoundException or DllNotFoundException ? "unsupported" : "unknown";
        }
        rows.Add(new(name, value, clock.ElapsedMilliseconds, code));
        return value;
    }

    internal static string Decide(bool available, bool connected, bool occupied, bool missing, bool recovery) =>
        connected ? "Connected" : occupied ? "Occupied" : recovery ? "Recovery" : missing ? "Unavailable" :
        available ? "Available" : "Unknown";

    internal void CopyTiming(JsonObject? host)
    {
        if (host?["timing"] is not JsonObject source) return;
        foreach (var key in new[] { "connect", "child", "startupMarkers", "startupRepair", "login", "agent", "pipe", "desktop", "cleanup", "firstFrame", "reconnect" })
            if (source[key] is JsonValue number && number.TryGetValue<long>(out var ms) && ms is >= 0 and <= 86400000)
                timing[key] = ms;
    }

    internal static string StartupResult(JsonObject host) =>
        host["startupApps"] is JsonValue value && value.TryGetValue<string>(out var result) &&
        result is "checking" or "markers_present" or "markers_late" or "markers_unverified" or "windows" or "selected" ? result : "unknown";

    static string Entry(string path, string name)
    {
        using var key = Registry.CurrentUser.OpenSubKey(path);
        return key?.GetValueNames().Contains(name, StringComparer.OrdinalIgnoreCase) == true ? "present" : "absent";
    }

    internal static bool HostMissing(string wts, string active, string seat, string snapshot) =>
        wts == "occupied" && active == "absent" && seat == "absent" && snapshot is "absent" or "stale";

    internal static bool HasIdentity(JsonObject data) =>
        data["pid"] is JsonValue pid && pid.TryGetValue<int>(out var p) && p > 0 &&
        data["started"] is JsonValue time && time.TryGetValue<long>(out var t) && t > 0 &&
        data["parentSession"] is JsonValue parent && parent.TryGetValue<int>(out var s) && s > 0 &&
        data["childSession"] is JsonValue child && child.TryGetValue<int>(out var c) && (c == -1 || c > 0 && c != s) &&
        data["state"] is JsonValue state && state.TryGetValue<string>(out var name) && !string.IsNullOrWhiteSpace(name);

    internal static bool AgentMatches(JsonObject host, JsonObject ping, int child, int pid, long started) =>
        child > 0 && (int?)host["childSession"] == child && (int?)host["agentPid"] == pid && pid > 0 &&
        (long?)host["agentStarted"] == started && started > 0 && (bool?)ping["ok"] == true &&
        (int?)ping["session"] == child && (int?)host["connection"] is > 0 &&
        (int?)host["connection"] == (int?)ping["connection"] &&
        Guid.TryParseExact((string?)host["launchId"], "N", out var id) && id != Guid.Empty &&
        (string?)host["launchId"] == (string?)ping["launchId"] &&
        (bool?)host["cleanupOnly"] is bool cleanup && cleanup == (bool?)ping["cleanupOnly"] && (bool?)ping["available"] == true;

    static string TargetedEntry()
    {
        dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true)!)!;
        service.Connect();
        const string prefix = "MQVirtualDesktop-";
        foreach (dynamic task in service.GetFolder("\\").GetTasks(1))
        {
            string name = task.Name;
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                Guid.TryParseExact(name[prefix.Length..], "N", out _)) return "present";
        }
        return "absent";
    }

    static string MutexState(string name)
    {
        if (!Mutex.TryOpenExisting(name, out var handle)) return "absent";
        handle.Dispose();
        return "present";
    }

    public static Doctor Check()
    {
        using var current = Process.GetCurrentProcess();
        var report = new Doctor { parent = current.SessionId };
        var enabled = report.Read("childSessions", () => Common.WTSIsChildSessionsEnabled(out var value)
            ? value ? "enabled" : "disabled" : throw new System.ComponentModel.Win32Exception());
        var wts = report.Read("wts", () =>
        {
            var ok = Common.WTSGetChildSessionId(out var id);
            int code = Marshal.GetLastWin32Error();
            if (id == uint.MaxValue && (ok || code == 1168)) return "free";
            if (!ok || id is 0 or uint.MaxValue) throw new System.ComponentModel.Win32Exception(code);
            report.child = checked((int)id);
            return "occupied";
        });
        var active = report.Read("hostLock", () => MutexState(Common.HostMutex));
        var seat = report.Read("seatLock", () => MutexState(Common.SeatMutex));
        var host = Common.State.Read();
        var snapshot = report.Read("host", () =>
        {
            if (host == null)
            {
                try { File.GetAttributes(Common.State.FilePath); return "unreadable"; }
                catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return "absent"; }
            }
            if (!HasIdentity(host)) return "unreadable";
            report.CopyTiming(host);
            if (!HostState.IsAlive(host)) return "stale";
            report.Testing = (bool?)host["testing"] == true;
            report.WaitingForCredentials = (int?)host["parentSession"] == report.parent && (string?)host["state"] == "credentials";
            report.Starting = (int?)host["parentSession"] == report.parent &&
                (string?)host["state"] is "connecting" or "connected";
            return (int?)host["parentSession"] == report.parent && (int?)host["childSession"] == report.child &&
                (string?)host["state"] == "logged-in" ? "online" : "other";
        });
        if (snapshot is "online" or "other")
            report.Read("startupApps", () => StartupResult(host!));
        var rdp = report.Read("rdp", () =>
        {
            using var key = Registry.ClassesRoot.OpenSubKey(@"CLSID\{8b918b82-7985-4c24-89df-c33ad2bbfbcd}\InprocServer32");
            return key?.GetValue("") is string lib && File.Exists(Environment.ExpandEnvironmentVariables(lib.Trim('"')))
                ? "available" : "missing";
        });
        var agent = report.Read("agent", () =>
        {
            if (snapshot != "online") return AgentClient.Reachable(120) ? "other" : "absent";
            using var client = new AgentClient();
            var ping = client.Call(new() { ["op"] = "ping" }, 300);
            if (!AgentMatches(host!, ping, report.child, client.ServerPid, client.ServerStarted)) return "other";
            report.DesktopControl = (bool?)ping["desktopControl"] == true;
            report.VerifiedLaunch = (string?)host!["launchId"];
            return (bool?)ping["cleanupOnly"] == true ? "cleanup" : "verified";
        });
        var script = report.Read("loginScript", () => Entry(Common.LogonScriptKey, Common.LogonScriptValue));
        var run = report.Read("agentRun", () => Entry(Common.AutostartKey, Common.AutostartValue));
        var scheduled = report.Read("targetedAgent", TargetedEntry);
        var pending = report.Read("recovery", () =>
        {
            // Directory.Exists 在拒绝访问时也返回 false。只有确实不存在才视为无待恢复项。
            try
            {
                return Directory.EnumerateFileSystemEntries(Common.DataDir).Any(f =>
                    Path.GetFileName(f).Equals("agent.pending", StringComparison.OrdinalIgnoreCase) ||
                    Path.GetFileName(f).Equals("startup.pending", StringComparison.OrdinalIgnoreCase) ||
                    f.EndsWith(".lnk.held", StringComparison.OrdinalIgnoreCase)) ? "pending" : "clear";
            }
            catch (DirectoryNotFoundException) { return "clear"; }
        });
        report.Read("Raycast", () =>
        {
            var processes = Process.GetProcessesByName("Raycast");
            try { return processes.Any(p => p.SessionId == report.parent) ? "present" : "absent"; }
            finally { foreach (var p in processes) p.Dispose(); }
        });
        // Windows 仍有子会话，但宿主锁、席位锁和活动宿主均不存在，不能提示重连已退出的宿主。
        bool free = wts == "free" && rdp == "available" && active == "absent" && seat == "absent" &&
            agent == "absent" && snapshot is "absent" or "stale" && pending == "clear" && script == "absent" && run == "absent";
        bool supported = enabled != "unsupported" && wts != "unsupported" && Environment.Is64BitProcess &&
            OperatingSystem.IsWindowsVersionAtLeast(10);
        report.State = HostMissing(wts, active, seat, snapshot) ? "HostMissing" : agent == "cleanup" ? "ExitOnly" : Decide(
            supported && enabled == "enabled" && free,
            snapshot == "online" && agent == "verified" && active == "present" && seat == "present",
            wts == "occupied" || active == "present" || seat == "present" || agent == "other" || snapshot is "online" or "other",
            false,
            pending == "pending" || script == "present" || run == "present" || scheduled == "present");
        if (report.State == "Unknown")
        {
            if (!supported)
                report.State = "Unsupported";
            else if (rdp == "missing") report.State = "RdpMissing";
            else if (enabled == "disabled" && free && scheduled == "absent")
                report.State = "ChildSessionsDisabled";
        }
        return report;
    }
}
