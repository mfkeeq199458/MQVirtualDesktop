using System.Text.Json.Nodes;

namespace MQVirtualDesktop;

static partial class VerifyTools
{
    internal static int Link(TestRun run)
    {
        var (client, pid, key) = run.Connect();
        var (other, pid2, adjacent) = run.Connect();
        string marker = "未保存" + Guid.NewGuid().ToString("N");
        const string neighbor = "相邻未保存";
        JsonObject Ping()
        {
            using var checker = new AgentClient();
            var result = checker.Call(new() { ["op"] = "ping" });
            Require((bool?)result["ok"] == true && (string?)result["launchId"] == (string?)run.Original["launchId"] &&
                (int?)result["session"] == (int?)run.Original["childSession"], "identity mismatch");
            return result;
        }
        JsonObject Reconnect(int remaining = 2)
        {
            int generation = (int)run.Snapshot()["connection"]!;
            run.Control("reconnect");
            var state = run.WaitForState("logged-in", 95000);
            using var previous = new AgentClient((string?)state["launchId"], generation);
            Blocked(() => previous.Call(new() { ["op"] = "ping" }));
            Blocked(() => previous.Call(new() { ["op"] = "pause_all" }));
            var ping = Ping();
            var tasks = ping["tasks"]!.AsArray();
            Require((int?)state["connection"] == generation + 1 && (int?)ping["connection"] == generation + 1 &&
                tasks.Count == remaining && ping["layers"]!.AsArray().Count == remaining && (bool?)ping["inputReleased"] == true && tasks.All(t =>
                (bool?)t?["paused"] == true && (bool?)t["manual"] == false && (bool?)t["busy"] == false &&
                t["required"] == null), "unsafe resumption");
            foreach (var (agent, id, process, value) in new[] { (client, key, pid, marker), (other, adjacent, pid2, neighbor) }.Take(remaining))
            {
                run.Admin("resume", new() { ["key"] = id });
                var entry = agent.Call("list_windows")["windows"]!.AsArray().Single()!;
                Require((int?)entry["pid"] == process, "process replaced");
                Blocked(() => agent.Call("type", new() { ["text"] = "unexpected" }));
                var read = agent.Call("inspect", new() { ["window"] = (string)entry["window"]! });
                Require(read["elements"]!.AsArray().Any(e => (string?)e?["automationId"] == "editor" &&
                    (string?)e?["text"] == value), "unsaved content lost or changed");
            }
            return state["timing"]!.AsObject();
        }

        try
        {
            client.Call("type", new() { ["text"] = marker });
            other.Call("type", new() { ["text"] = neighbor });
            client.Call("key", new() { ["keys"] = "shift+f2" });
            var window = (string)client.Call("list_windows")["windows"]![0]!["window"]!;
            var pad = client.Call("wait", new() { ["window"] = window, ["automationId"] = "canvas" })
                ["elements"]!.AsArray().Single(n => (string?)n?["automationId"] == "canvas")!["bounds"]!;
            int x = (int)pad["x"]! + 70, y = (int)pad["y"]! + 50;
            using var human = new AgentClient();
            int version = (int)TestRun.TaskOf(Ping(), key)["version"]!;
            JsonObject Manual(string op, JsonObject? data = null) => DesktopClient.Call(human, new()
                { ["op"] = op, ["key"] = key, ["version"] = version, ["input"] = data, ["format"] = "control" }, true);
            version = (int)Manual("takeover")["version"]!;
            var before = Manual("preview");
            var dragging = Task.Run(() => Blocked(() => Manual("manual_input", new()
            {
                ["op"] = "drag", ["observation"] = (string?)before["observation"], ["modifiers"] = "ctrl",
                ["path"] = new JsonArray(Enumerable.Range(0, 24).Select(i => (JsonNode)new JsonArray(x + i % 2 * 160, y + i)).ToArray())
            })));
            Require(SpinWait.SpinUntil(() => (bool?)Ping()["ctrlDragging"] == true, 3500), "drag not in flight");
            var queued = Task.Run(() => Blocked(() => other.Call("type", new() { ["text"] = "unexpected" })));
            Require(SpinWait.SpinUntil(() => (int?)TestRun.TaskOf(Ping(), adjacent)["queue"] > 0, 2500), "not waiting");
            run.Control("test_lock");
            Task.WaitAll(dragging, queued);
            run.WaitForState("disconnected");
            Blocked(() => run.Control("reconnect"));
            run.Control("test_unlock");
            Require((bool?)Ping()["inputReleased"] == true, "held keys");
            var timings = Reconnect();
            Blocked(() => Manual("manual_input", new() { ["op"] = "key", ["keys"] = "enter" }));
            Blocked(() => client.Call("inspect", new() { ["window"] = window }));
            Console.WriteLine($"Simulated lock/unlock during Ctrl drag, queued write cancelled, takeover revoked, reconnect={timings["reconnect"]}ms");

            // 标准按钮先递增计数再阻塞 2.2 秒，在提交与回执之间注入父会话退出取消。
            client.Call("key", new() { ["keys"] = "f6" });
            window = (string)client.Call("list_windows")["windows"]![0]!["window"]!;
            var counter = client.Call("inspect", new() { ["window"] = window })["elements"]!.AsArray()
                .Single(e => (string?)e?["automationId"] == "counter")!["bounds"]!;
            var click = Task.Run(() => Blocked(() => client.Call("click", new()
                { ["input"] = "message", ["x"] = (int)counter["x"]! + 30, ["y"] = (int)counter["y"]! + 15 })));
            JsonNode? action = null;
            Require(SpinWait.SpinUntil(() => (string?)(action = TestRun.TaskOf(Ping(), key)["operation"])?["delivery"] == "unknown",
                2500), "missing submit");
            run.Control("test_end_cancel");
            click.GetAwaiter().GetResult();
            run.WaitForState("disconnected");
            Require((string?)run.Snapshot()["detail"] == L.Get("EndCancelled"), "end not cancelled");
            timings = Reconnect();
            var operations = client.Call("capabilities")["operations"]!.AsArray();
            Require(operations.Any(o => (string?)o?["operationId"] == (string?)action!["operationId"] &&
                (string?)o?["delivery"] == "unknown"), "missing unknown delivery");
            window = (string)client.Call("list_windows")["windows"]![0]!["window"]!;
            client.Call("wait", new() { ["window"] = window, ["name"] = "Count 1" });
            Console.WriteLine($"Simulated parent shutdown veto, receipt unknown, exactly one click, reconnect={timings["reconnect"]}ms");

            run.Control("test_silence");
            run.WaitForState("unknown", 6500);
            Require(SpinWait.SpinUntil(() =>
            {
                var frozen = Ping();
                return (bool?)frozen["available"] == false && (bool?)TestRun.TaskOf(frozen, key)["paused"] == true;
            }, 5500), "watchdog did not freeze");
            run.WaitForState("disconnected", 12500);
            timings = Reconnect();
            Console.WriteLine($"Heartbeat, freeze and first probe timed out. Lease expired, same Agent, no auto-resume, reconnect={timings["reconnect"]}ms");
            // 在拖动仍占用输入权时排入另一个自建任务的测试释放。冻结时两项在途，
            // 重接时只允许保留已经完全核实的第一项。不能把尚在收尾的旧键签入恢复名单。
            window = (string)client.Call("list_windows")["windows"]![0]!["window"]!;
            pad = client.Call("wait", new() { ["window"] = window, ["automationId"] = "canvas" })
                ["elements"]!.AsArray().Single(n => (string?)n?["automationId"] == "canvas")!["bounds"]!;
            x = (int)pad["x"]! + 70;
            y = (int)pad["y"]! + 50;
            var hold = Task.Run(() => Blocked(() => client.Call("drag", new() { ["modifiers"] = "ctrl",
                ["path"] = new JsonArray(Enumerable.Range(0, 32).Select(i => (JsonNode)new JsonArray(x + i % 2 * 160, y + i)).ToArray())
            })));
            Require(SpinWait.SpinUntil(() => (bool?)Ping()["ctrlDragging"] == true, 3500), "no drag for release");
            var releasing = Task.Run(() =>
            {
                try { other.Call("release"); }
                catch (InvalidOperationException e) when (e.Message == L.Get("ConnectionChanged")) { }
            });
            Require(SpinWait.SpinUntil(() => (int?)TestRun.TaskOf(Ping(), adjacent)["queue"] > 0, 2500), "release not queued");
            run.Control("test_lock");
            Task.WaitAll(hold, releasing);
            run.WaitForState("disconnected");
            Require(Ping()["layers"]!.AsArray() is { Count: 1 } keys && (string?)keys[0] == key,
                "release did not finish");
            run.Control("test_unlock");
            timings = Reconnect(1);
            Console.WriteLine($"Frozen during queued fixture release. One verified task retained, reconnect={timings["reconnect"]}ms");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); throw; }
    }
}
