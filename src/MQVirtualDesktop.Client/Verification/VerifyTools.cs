using System.Text.Json.Nodes;

namespace MQVirtualDesktop;

static partial class VerifyTools
{
    internal static void Require(bool ok, string note)
    {
        if (!ok) throw new InvalidOperationException(note);
    }

    // 相同布局共用一次登录。每组先彻底释放自己的任务，再核实空作业和输入状态。
    internal static int Series(string options, params Func<TestRun, int>[] checks)
    {
        Require(checks.Length != 0, "missing verification group");
        var run = new TestRun(options);
        int result = 0;
        try
        {
            for (int i = 0; i < checks.Length; i++)
            {
                var check = checks[i];
                Console.WriteLine($"[{i + 1}/{checks.Length}] {check.Method.Name}");
                result = check(run);
                if (result != 0) break;
                if (i + 1 < checks.Length) run.NextGroup();
            }
        }
        catch (Exception error)
        {
            // 只收尾一次。外窗保护等收尾失败不能覆盖最初的断言。
            try { run.Dispose(); }
            catch (Exception cleanup) { throw new AggregateException(error, cleanup); }
            throw;
        }
        run.Dispose();
        return result;
    }

    internal static int Run(TestRun run)
    {
        try
        {
            var (client, pid, key) = run.Start();
            var (other, _, otherKey) = run.Start();
            var found = client.Call("wait_window", new() { ["state"] = "responsive", ["pid"] = pid });
            Require((bool?)found["matched"] == true && (int?)found["windows"]?[0]?["pid"] == pid, "wait_window");
            var window = (string)found["windows"]![0]!["window"]!;
            var text = "甲e\u0301👋🏽";
            var typed = client.Call("type", new() { ["text"] = text, ["intervalMs"] = 25 });
            Require((int?)typed["submitted"] == text.EnumerateRunes().Count(), "submitted scalars");
            var memory = other.Call("clipboard_write", new() { ["text"] = "乙" });
            Require((bool?)memory["pending"] == true && (string?)other.Call("clipboard_read")["text"] == "乙", "inactive copy");
            other.Call("key", new() { ["keys"] = "ctrl+v" });
            var otherWindow = (string)other.Call("list_windows")["windows"]![0]!["window"]!;
            other.Call("wait", new() { ["window"] = otherWindow, ["text"] = "乙", ["matchesOnly"] = true });
            var watched = client.Call("wait", new() { ["window"] = window, ["text"] = text, ["matchesOnly"] = true });
            Require((int?)watched["matchCount"] == 1 && (int?)watched["omitted"] > 0, "compact wait");
            var edit = watched["elements"]!.AsArray().Single(n => (string?)n?["role"] == "Edit")!;
            client.Call("element", new() { ["element"] = (string?)edit["element"], ["action"] = "focus" });
            using (var manager = new AgentClient())
            {
                JsonObject Review() => DesktopClient.Call(manager, new() { ["op"] = "review_close", ["key"] = key }, true);
                JsonObject Close(string? ticket) => DesktopClient.Call(manager,
                    new() { ["op"] = "close", ["key"] = key, ["ticket"] = ticket }, true);
                Blocked(() => Close(null));
                var shown = Review();
                Require((int?)shown["processCount"] == 1 && (int?)shown["windowCount"] == 1 &&
                    (int?)shown["processes"]?[0]?["pid"] == pid, "job review");
                string? ticket = (string?)shown["ticket"];
                Blocked(() => run.Admin("close", new() { ["key"] = key, ["ticket"] = ticket }));
                client.Call("key", new() { ["keys"] = "f9" });
                Require(SpinWait.SpinUntil(() => client.Call("list_windows")["windows"]!.AsArray().Count > 1, 3000), "modal missing");
                Blocked(() => Close(ticket));
                Require((int?)Review()["windowCount"] == 2, "window not counted");
                Require(SpinWait.SpinUntil(() => client.Call("list_windows")["windows"]!.AsArray().Count == 1, 6500), "modal did not close");
                Blocked(() => Close(ticket));
                window = (string)client.Call("list_windows")["windows"]![0]!["window"]!;
                client.Call("wait", new() { ["window"] = window, ["text"] = text });
                Console.WriteLine("Close review, cross-pipe denial, new modal, stale confirmation and retained text OK");
            }
            Console.WriteLine("Responsive window, graphemes, inactive clipboard, paste and compact references OK");
            for (int n = 0; n < 30; n++)
            {
                var tree = client.Call("inspect", new() { ["window"] = window, ["view"] = n == 0 ? "outline" : "changes" });
                Require((int?)tree["worker"]?["starts"] == 1, "reader process");
                if (n > 0) Require((string?)tree["view"] == "changes", "observation baseline");
            }
            Blocked(() => client.Call("inspect", new() { ["window"] = "w_" + Guid.NewGuid().ToString("N") }));
            var body = client.Call("inspect", new() { ["window"] = window, ["view"] = "changes", ["document"] = true });
            Require(body["document"] != null && body["elements"] != null && (string?)body["view"] == "full",
                "failed observation left a baseline");
            Console.WriteLine("30 observations reused one process; changes, failed read reset and document fallback OK");
            client.Call("key", new() { ["keys"] = "f3" });
            client.Call("wait", new() { ["window"] = window, ["automationId"] = "box" });
            JsonObject Batch(params JsonObject[] steps) => client.Call("batch",
                new() { ["window"] = window, ["steps"] = new JsonArray(steps.Cast<JsonNode>().ToArray()) });
            static JsonObject Value(string id, string value, bool check = false) =>
                new() { ["action"] = check ? "check_value" : "set_value", ["automationId"] = id, ["value"] = value };
            static JsonObject Box(bool check) =>
                new() { ["action"] = check ? "check_checked" : "set_checked", ["automationId"] = "box", ["checked"] = true };
            var invalid = Batch(Value("first", "wrong"), Value("unknown", "error"));
            Require((int?)invalid["submitted"] == 0 && (int?)invalid["abortedAt"] == 2, "preflight " + invalid);
            var done = Batch(Value("first", "", true), Value("first", "甲"), Value("last", "乙"),
                Value("first", "甲", true), Value("last", "乙", true), Box(false), Box(true));
            Require((int?)done["submitted"] == 3 && (int?)done["verified"] == 7 && (bool?)done["complete"] == true,
                "batch " + done);
            var rewritten = client.Call("wait", new() { ["window"] = window, ["automationId"] = "rewrite" })
                ["elements"]!.AsArray().Single(n => (string?)n?["automationId"] == "rewrite")!;
            var answer = client.Call("element", new() { ["element"] = (string?)rewritten["element"],
                ["action"] = "set_value", ["value"] = "change" });
            Require((string?)answer["effect"] == "rewritten" && (string?)answer["delivery"] == "pending" &&
                !answer.ContainsKey("value") && !answer.ToJsonString().Contains("modified"), "revealed rewritten value");
            Require((bool?)Batch(Value("rewrite", "modified", true), Value("rewrite", ""))["complete"] == true,
                "rewritten value readback");
            var pending = Batch(Value("first", "1"), Value("rewrite", "change"), Value("last", "wrong"));
            Require((int?)pending["abortedAt"] == 2 && (int?)pending["submitted"] == 2 &&
                (string?)pending["results"]?[1]?["delivery"] == "pending" && (int?)pending["verified"] == 1 &&
                (bool?)Batch(Value("last", "乙", true))["complete"] == true, "unverified " + pending);
            Require(client.Call("capabilities")["operations"]!.AsArray().Any(a =>
                (string?)a!["operationId"] == (string?)pending["results"]![1]!["operationId"] && (string?)a["delivery"] == "pending"),
                "lost operation");
            Console.WriteLine("Batch preflight, 7 steps, rewritten value and abort before step 3 OK");
            var suspended = Task.Run(() => Blocked(() =>
                Batch(Value("first", "1", true), Value("rewrite", "delay-receipt"), Value("last", "must-not-run"))));
            string? inFlight = null;
            Require(SpinWait.SpinUntil(() =>
            {
                var action = run.TaskOf(key)["operation"];
                if ((string?)action?["delivery"] != "unknown") return false;
                inFlight = (string?)action["operationId"];
                return inFlight != null;
            }, 6000), "no pending batch step");
            run.Admin("pause", new() { ["key"] = key });
            suspended.GetAwaiter().GetResult();
            var lastBatch = client.Call("capabilities")["lastBatch"]!;
            Require((int?)lastBatch["abortedAt"] == 2 && (int?)lastBatch["verified"] == 1 &&
                (int?)lastBatch["unknown"] == 1 && (int?)lastBatch["submitted"] == 0 &&
                (string?)lastBatch["operationId"] == inFlight && !lastBatch.ToJsonString().Contains("delay-receipt"), "pause " + lastBatch);
            Thread.Sleep(1900);
            run.Admin("resume", new() { ["key"] = key });
            window = (string)client.Call("list_windows")["windows"]![0]!["window"]!;
            client.Call("inspect", new() { ["window"] = window });
            Require((string?)client.Call("capabilities")["lastBatch"]?["operationId"] == inFlight &&
                (bool?)Batch(Value("rewrite", "delay-receipt", true), Value("last", "乙", true))["complete"] == true,
                "batch replay after pause");
            Console.WriteLine("Paused on step 2, recovered unknown receipt and independently verified no replay");
            client.Call("key", new() { ["keys"] = "f7" });
            JsonObject Items() => client.Call("wait", new() { ["window"] = window, ["automationId"] = "items" })
                ["elements"]!.AsArray().OfType<JsonObject>().Single(e => (string?)e["automationId"] == "items" &&
                    e["actions"]!.AsArray().Any(a => (string?)a == "scroll"));
            var list = Items();
            var subtree = client.Call("inspect", new() { ["window"] = window, ["subtree"] = (string?)list["element"] });
            Require(!subtree["elements"]!.AsArray().Any(n => (string?)n?["automationId"] == "editor"), "subtree escaped");
            var page = client.Call("scroll_find", new() { ["window"] = window, ["container"] = (string?)Items()["element"],
                ["name"] = "Option 59", ["maxSteps"] = 20, ["timeout"] = 20000 });
            Require((bool?)page["matched"] == true && (int?)page["steps"] > 0 &&
                page["elements"]!.AsArray().Any(n => (string?)n!["name"] == "Option 59"), "last item " + page["reason"]);
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            var end = client.Call("scroll_find", new() { ["window"] = window, ["container"] = (string?)Items()["element"],
                ["name"] = "not-present", ["maxSteps"] = 2 });
            Require((bool?)end["matched"] == false && (string?)end["reason"] is "boundary" or "unchanged", "end check");
            Require((int?)end["rechecks"] == 1, "missing recheck");
            Console.WriteLine($"Scoped scroll, last item after {page["steps"]} steps, final recheck {end["reason"]} " +
                $"after {end["steps"]} steps in {elapsed.ElapsedMilliseconds} ms (read {end["worker"]?["workMs"]} ms)");
            client.Call("key", new() { ["keys"] = "f7" });
            var appended = client.Call("scroll_find", new() { ["window"] = window, ["container"] = (string?)Items()["element"],
                ["name"] = "Option 119", ["maxSteps"] = 10, ["timeout"] = 10000 });
            Require((bool?)appended["matched"] == true && (int?)appended["rechecks"] == 1 && (int?)appended["steps"] >= 2 &&
                appended["elements"]!.AsArray().Any(n => (string?)n!["name"] == "Option 119"), $"late page {appended["reason"]} after {appended["rechecks"]} rechecks");
            var limited = client.Call("scroll_find", new() { ["window"] = window, ["container"] = (string?)Items()["element"],
                ["name"] = "Option 0", ["direction"] = "up", ["maxSteps"] = 1 });
            Require((bool?)limited["matched"] == false && (int?)limited["steps"] == 1 &&
                (string?)limited["reason"] == "limit", "step limit " + limited);
            var timeout = client.Call("scroll_find", new() { ["window"] = window, ["container"] = (string?)Items()["element"],
                ["name"] = "Option 0", ["direction"] = "up", ["timeout"] = 100 });
            Require((bool?)timeout["matched"] == false && (string?)timeout["reason"] == "timeout" &&
                !timeout.ContainsKey("observation") && !timeout.ContainsKey("elements"), "timeout " + timeout);
            Console.WriteLine($"Delayed page found after {appended["steps"]} steps and {appended["rechecks"]} rechecks, " +
                $"reverse step limit and timeout OK ({timeout["delivery"] ?? "no action"})");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); throw; }
    }
}
