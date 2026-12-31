using MQVirtualDesktop;
using System.Text.Json.Nodes;

static class DoctorChecks
{
    public static void Run()
    {
        if (DesktopStartup.ParentStatus(LocalSession.Phase.Unlocked) != null ||
            DesktopStartup.ParentStatus(LocalSession.Phase.Disconnected)?.State != "Disconnected" ||
            DesktopStartup.ParentStatus(LocalSession.Phase.Locked)?.State != "Locked" ||
            DesktopStartup.ParentStatus(LocalSession.Phase.Unknown)?.State != "Unknown")
            throw new TestFailureException("主会话诊断");
        string gate = "MQ-Enable-Test-" + Guid.NewGuid().ToString("N");
        int first = ChildEnable.Exclusive(gate, () =>
            Task.Run(() => ChildEnable.Exclusive(gate, () => throw new Exception("重复授权"))).GetAwaiter().GetResult());
        if (first != 1 || ChildEnable.Exclusive(gate, () => 0) != 0) throw new TestFailureException("启用互斥");
        foreach (var state in new[] { "Unknown", "RdpMissing", "Occupied", "Recovery", "Unsupported", "Available" })
            if (ChildEnable.Run(() => state, () => true, () => throw new Exception(), () => throw new Exception()) != 1)
                throw new TestFailureException("不应请求启用");
        foreach (var mode in new[] { "reject", "lock", "cancel", "failure", "mismatch", "success", "race" })
        {
            int calls = 0, checks = 0;
            bool confirmed = false;
            int code = ChildEnable.Run(() => ++checks > 1 && mode == "race" || calls > 0 && mode == "success"
                    ? "Available" : "ChildSessionsDisabled",
                () => !confirmed || mode != "lock", () => confirmed = mode != "reject",
                () => { calls++; return mode == "cancel" ? 2 : mode == "failure" ? 1 : 0; });
            if (code != (mode switch { "success" => 0, "reject" or "cancel" => 2, _ => 1 }) ||
                calls != (mode is "lock" or "race" or "reject" ? 0 : 1))
                throw new TestFailureException(mode);
        }
        if (ToolCatalog.Validate("enable_child_sessions", new() { ["confirmed"] = true }) == null ||
            ToolCatalog.Validate("enable_child_sessions", new(), routed: true) == null)
            throw new TestFailureException("启用操作越界");
        foreach (var (expected, available, connected, occupied, missing, recovery) in new[]
        {
            ("Connected", false, true, true, false, true), ("Available", true, false, false, false, false),
            ("Unknown", false, false, false, false, false), ("Unavailable", false, false, false, true, false),
            ("Recovery", true, false, false, false, true), ("Occupied", true, false, true, false, false)
        })
            if (Doctor.Decide(available, connected, occupied, missing, recovery) != expected)
                throw new TestFailureException("诊断分类错误");
        if (!Doctor.HostMissing("occupied", "absent", "absent", "stale") ||
            !Doctor.HostMissing("occupied", "absent", "absent", "absent") ||
            Doctor.HostMissing("free", "absent", "absent", "stale") ||
            Doctor.HostMissing("occupied", "present", "absent", "absent") ||
            Doctor.HostMissing("occupied", "absent", "unknown", "stale") ||
            Doctor.HostMissing("occupied", "absent", "absent", "unreadable") ||
            Doctor.HostMissing("occupied", "absent", "absent", "online"))
            throw new TestFailureException("误判子会话的宿主状态");
        if (Doctor.WarningFor([new("Raycast", "absent", 0)]) != null ||
            Doctor.WarningFor([new("Raycast", "present", 0)]) != L.Get("DoctorRaycast") ||
            Doctor.WarningFor([new("Raycast", "unknown", 0)]) != L.Format("DoctorResidentUnknown", "Raycast") + "\n" + L.Get("DoctorRaycast"))
            throw new TestFailureException("常驻程序风险提醒错误");
        var launch = Guid.NewGuid().ToString("N");
        var host = new JsonObject { ["pid"] = 9, ["started"] = 120L, ["agentPid"] = 42, ["agentStarted"] = 123L,
            ["launchId"] = launch, ["parentSession"] = 1, ["childSession"] = 2, ["state"] = "logged-in",
            ["connection"] = 5, ["cleanupOnly"] = false };
        var ping = new JsonObject { ["ok"] = true, ["session"] = 2, ["connection"] = 5, ["launchId"] = launch,
            ["available"] = true, ["cleanupOnly"] = false };
        var original = host.DeepClone().AsObject();
        original["testing"] = true;
        var ended = original.DeepClone().AsObject();
        ended["state"] = "ended";
        ended["childSession"] = -1;
        if (!TestSamples.Ended(original, ended) || TestSamples.Ended(host, ended) ||
            TestSamples.Ended(original, original) || TestSamples.Ended(original, null))
            throw new TestFailureException("未按原测试实例确认注销");
        foreach (var field in new[] { "state", "testing", "childSession", "parentSession", "pid", "started",
            "agentPid", "agentStarted", "launchId", "connection" })
        {
            var changed = ended.DeepClone().AsObject();
            changed.Remove(field);
            if (TestSamples.Ended(original, changed)) throw new TestFailureException("错误接受另一测试实例的退出");
        }
        if (!Doctor.HasIdentity(host) || Doctor.HasIdentity(new()) ||
            !Doctor.AgentMatches(host, ping, 2, 42, 123) || Doctor.AgentMatches(host, ping, 2, 43, 123) ||
            Doctor.AgentMatches(host, ping, 2, 42, 124) || Doctor.AgentMatches(host, ping, 3, 42, 123))
            throw new TestFailureException("代理进程身份核验错误");
        foreach (var field in new[] { "started", "parentSession", "childSession", "state", "pid" })
        {
            var invalid = host.DeepClone().AsObject();
            invalid[field] = false;
            if (Doctor.HasIdentity(invalid)) throw new TestFailureException("损坏的状态被当作过期状态");
        }
        foreach (var field in new[] { "session", "connection", "launchId", "available", "cleanupOnly" })
        {
            var invalid = ping.DeepClone().AsObject();
            invalid.Remove(field);
            if (Doctor.AgentMatches(host, invalid, 2, 42, 123)) throw new TestFailureException("代理缺少核验字段仍显示已连接");
        }
        ping["connection"] = 4;
        if (Doctor.AgentMatches(host, ping, 2, 42, 123)) throw new TestFailureException("旧连接仍显示在线");
        const string secret = "MQ-private-user-account";
        if (Doctor.StartupResult(new() { ["startupApps"] = secret }) != "unknown" ||
            Doctor.StartupResult(new() { ["startupApps"] = false }) != "unknown" ||
            AgentStartup.MarkerStatus(false, false) != "markers_unverified" ||
            AgentStartup.MarkerStatus(false, true) != "markers_unverified" ||
            AgentStartup.MarkerStatus(true, false) != "markers_late" ||
            AgentStartup.MarkerStatus(true, true) != "markers_present" ||
            Doctor.StartupResult(new() { ["startupApps"] = "markers_late" }) != "markers_late" ||
            Doctor.StartupResult(new() { ["startupApps"] = "markers_present" }) != "markers_present" ||
            Doctor.StartupResult(new() { ["startupApps"] = "markers_unverified" }) != "markers_unverified")
            throw new TestFailureException("自启动诊断接收了未允许的值");
        var report = new Doctor();
        report.CopyTiming(new JsonObject
        {
            ["detail"] = secret, ["launchId"] = secret,
            ["timing"] = new JsonObject { ["connect"] = 123L, ["startupRepair"] = 321L, ["login"] = secret, ["agent"] = -1L, [secret] = 12 }
        });
        var summary = report.Summary();
        if (summary.Contains(secret) || JsonNode.Parse(summary)?["timingMs"] is not JsonObject { Count: 2 } values ||
            (long?)values["connect"] != 123 || (long?)values["startupRepair"] != 321) throw new TestFailureException("诊断白名单错误");
        Console.WriteLine("诊断分类与脱敏时间字段通过。");
    }
}
