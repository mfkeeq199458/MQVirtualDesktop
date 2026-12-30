using System.Diagnostics;

namespace MQVirtualDesktop;

static partial class VerifyTools
{
    public static int Shutdown()
    {
        using var run = new TestRun("--single");
        System.Text.Json.Nodes.JsonObject Probe(string stage) => run.Admin("test_shutdown", new()
        {
            ["stage"] = stage, ["expectedSession"] = (int?)run.Original["childSession"], ["hostPid"] = (int?)run.Original["pid"]
        });
        void AvailableAgain() => Require(SpinWait.SpinUntil(() =>
            (string?)run.Snapshot()["state"] == "logged-in" && (string?)run.Admin()["shutdown"] == "cancelled", 3000), "shutdown veto");

        System.Text.Json.Nodes.JsonObject Inspect(int? host = null) => run.Admin("review_signout", new()
        {
            ["expectedSession"] = (int?)run.Original["childSession"], ["hostPid"] = host ?? (int)run.Original["pid"]!
        });
        void Cancelled(System.Text.Json.Nodes.JsonObject report, string code, string text)
        {
            AvailableAgain();
            Require((string?)report["shutdownReason"] == code && SpinWait.SpinUntil(() =>
            {
                var state = run.Snapshot();
                return (int?)state["shutdownAttempt"] == (int?)report["shutdownAttempt"] &&
                    (string?)state["detail"] == L.Get(text);
            }, 4500), "cancellation note " + code);
            Require((bool?)Inspect()["idle"] == true && (string?)run.Admin()["shutdown"] == "cancelled",
                "recheck must never sign out");
        }

        Blocked(() => Inspect(-1));
        // 登录通知可能短暂显示外窗。只在故障注入前连续只读核验，不重试测试请求或注销。
        long deadline = Environment.TickCount64 + 8000, clearSince = -1;
        int blocked = 0;
        while (true)
        {
            try
            {
                Require((bool?)Inspect()["idle"] == true, "read-only precheck");
                if (clearSince < 0) clearSince = Environment.TickCount64;
            }
            catch (InvalidOperationException e) when (e.Message.StartsWith(L.Get("NotIdle"), StringComparison.Ordinal))
            {
                if (Environment.TickCount64 >= deadline) throw;
                clearSince = -1;
                blocked++;
            }
            long checkedAt = Environment.TickCount64;
            Require((string?)run.Admin()["shutdown"] == "idle", "precheck changed shutdown state");
            Require(checkedAt < deadline, "no stable idle interval before shutdown trials");
            if (clearSince >= 0 && checkedAt - clearSince >= 1500) break;
            Thread.Sleep(100);
        }
        Console.WriteLine($"Read-only idle checks stable for 1500ms, blocked samples={blocked}");
        try { Probe("first"); throw new UnreachableException("unexpected submission"); }
        catch (InvalidOperationException e) when (e.Message.Contains("MQVirtualDesktop.Host / Static", StringComparison.OrdinalIgnoreCase)) { }
        AvailableAgain();
        try { Probe("enumeration"); throw new UnreachableException("incomplete enumeration"); }
        catch (InvalidOperationException e) when (e.Message == L.Get("CannotEnumerate")) { }
        AvailableAgain();
        var late = Probe("second");
        Require((int?)late["scans"] == 2 && (int?)late["issued"] == 0 && (int?)late["created"] == 1, "late visible window");
        Cancelled(late, "window", "EndNewWindow");
        var incomplete = Probe("late_enumeration");
        Require((int?)incomplete["scans"] == 2 && (int?)incomplete["issued"] == 0, "late enumeration");
        Cancelled(incomplete, "enumeration", "CannotEnumerate");
        var rejected = Probe("rejected");
        Require((int?)rejected["issued"] == 1, "missing system refusal");
        Cancelled(rejected, "system", "EndRejected");
        var veto = Probe("veto");
        Require((int?)veto["scans"] == 2 && (int?)veto["issued"] == 1, "missing veto");
        Cancelled(veto, "veto", "EndVeto");
        var task = run.Connect();
        Require(task.Client.Call("list_windows")["windows"]!.AsArray().Count == 1, "session not reopened");
        Blocked(() => Probe("veto"));
        Blocked(() => Inspect());
        Console.WriteLine("Untitled blocker before and after confirmation, enumeration failures, denial, veto, recheck and verified readmission OK");
        return 0;
    }

    public static int Recovery()
    {
        string journal = Path.Combine(Common.DataDir, "agent.pending");
        if (File.Exists(journal) || Directory.Exists(journal)) throw new InvalidOperationException(L.Get("AgentPending"));
        FileStream? hold = null;
        string launch;
        try
        {
            // 只占用本次新生成的文件，不改内容。允许读取和核对，拒绝删除。
            using var run = new TestRun("--single", () =>
            {
                if (hold != null || !File.Exists(journal)) return;
                try { hold = File.Open(journal, FileMode.Open, FileAccess.Read, FileShare.Read); }
                catch (IOException) { }
            });
            launch = (string)run.Original["launchId"]!;
            Require(hold != null && (bool?)run.Original["cleanupOnly"] == true &&
                (bool?)run.Admin()["cleanupOnly"] == true && run.Original["timing"]?["cleanup"] == null &&
                run.Admin()["tasks"]!.AsArray().Count == 0, "cleanup failure was not isolated");
            Require((string?)run.Original["detail"] == L.Get("StartupCleanup"), "missing conflict warning");
            Console.WriteLine("Journal locked after registration, verified exit-only session");
        }
        finally { hold?.Dispose(); }
        Require(Common.NoChild() && File.Exists(journal) && Doctor.Check().State == "Recovery", "lost journal");
        int Probe(params string[] args)
        {
            var start = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "MQVirtualDesktop.Host.exe"))
                { UseShellExecute = false, WindowStyle = ProcessWindowStyle.Hidden };
            foreach (var arg in args) start.ArgumentList.Add(arg);
            using var check = Process.Start(start)!;
            Require(check.WaitForExit(10000), "probe timeout");
            return check.ExitCode;
        }
        Require(Probe("test-recover", Guid.NewGuid().ToString("N")) != 0 && File.Exists(journal), "wrong recovery accepted");
        Require(Probe("test-host", "--single") == 5 && File.Exists(journal), "conflict allowed login");
        Require(Probe("test-recover", launch) == 0 && !File.Exists(journal) &&
            Doctor.Check().CanStart, "recovery rejected");
        Console.WriteLine("Clean logout with pending journal, wrong owner denied, login blocked, correct recovery and doctor OK");
        return 0;
    }

    public static int InterruptLogin(bool targeted)
    {
        using var run = new TestRun(targeted ? "--single --targeted-once --cancel-submitted" : "--single --cancel-ready");
        var state = run.Original;
        var ping = run.Admin();
        Require((bool?)state["cleanupOnly"] == true && (bool?)ping["cleanupOnly"] == true &&
            ping["tasks"]!.AsArray().Count == 0 && state["timing"]?["cleanup"] != null, "restricted sign-out");
        var report = Doctor.Check();
        var timing = state["timing"]!.AsObject();
        Console.WriteLine($"Startup {state["startupApps"]}, markers={timing["startupMarkers"]}ms, login={timing["login"]}ms, " +
            $"repair={timing["startupRepair"]?.ToString() ?? "none"}, cleanup={timing["cleanup"]}ms");
        Require(!report.CanStart && report.State == "ExitOnly", "diagnostic mode");
        using (var client = new TestRun.Connection())
            Blocked(() => client.Call("fixture"));
        Blocked(() => run.Admin("layout", new() { ["exclusive"] = false }));
        Require(run.Admin()["tasks"]!.AsArray().Count == 0, "task created after interruption");
        if (targeted)
        {
            dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true)!)!;
            service.Connect();
            try
            {
                service.GetFolder("\\").GetTask("MQVirtualDesktop-" + (string)state["launchId"]!);
                throw new InvalidOperationException("scheduled task still registered");
            }
            catch (Exception e) when (e.HResult == unchecked((int)0x80070002)) { }
        }
        else
        {
            using var trace = new StartupWitness((string)state["launchId"]!, false);
            bool runSeen = SpinWait.SpinUntil(() => trace.Run, 12000);
            Console.WriteLine($"Test entry callbacks through 12s after readiness: script={trace.Script} run={runSeen}");
            Require(trace.Script && !runSeen && (long)timing["cleanup"]! - (long)timing["login"]! >= StartupWitness.ObservationMs,
                "ordinary Run callback, missing logon script or short observation");
        }
        Require((string?)state["startupApps"] == "markers_present" && (long?)timing["startupMarkers"] >= 0 &&
            (long?)timing["startupMarkers"] <= (long?)timing["login"] && report.Summary().Contains("markers_present"),
            "missing startup guard");
        var processes = Process.GetProcessesByName("MQVirtualDesktop.Host");
        try
        {
            var agents = processes.Where(p => p.SessionId == (int)state["childSession"]!).ToArray();
            Require(agents.Length == 1 && agents[0].Id == (int)state["agentPid"]! &&
                agents[0].StartTime.ToUniversalTime().Ticks == (long)state["agentStarted"]!, "duplicate agent");
        }
        finally { foreach (var process in processes) process.Dispose(); }
        Console.WriteLine($"Interrupted {(targeted ? "after RunEx" : "before host_open")}, one verified Agent, no tasks, cleanup={state["timing"]!["cleanup"]}ms");
        return 0;
    }
}
