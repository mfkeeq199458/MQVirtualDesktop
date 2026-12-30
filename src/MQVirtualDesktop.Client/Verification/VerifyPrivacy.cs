using System.Text.Json.Nodes;

namespace MQVirtualDesktop;

static partial class VerifyTools
{
    static void Blocked(Func<JsonObject> action)
    {
        try { action(); }
        catch (InvalidOperationException e)
        {
            Require(!e.Message.Contains("MQVD-fictitious-only"), "sensitive error");
            return;
        }
        throw new InvalidOperationException("An operation escaped its privacy guard");
    }

    internal static int Privacy(TestRun run)
    {
        var (client, _, key) = run.Start();
        var (other, _, otherKey) = run.Start();
        JsonObject Control(string op, bool confirm = false) => run.Admin(op, new() { ["key"] = key, ["cleared"] = confirm });
        string Observe()
        {
            var window = (string)client.Call("list_windows")["windows"]![0]!["window"]!;
            var read = client.Call("inspect", new() { ["window"] = window });
            Require(!read.ToJsonString().Contains("MQVD-fictitious-only"), "sensitive tree");
            return window;
        }
        void Return()
        {
            Control("resume", true);
            Blocked(() => client.Call("type", new() { ["text"] = "unexpected" }));
            Observe();
            Require((string?)client.Call("clipboard_read")["text"] == "", "private clipboard survived");
        }
        void Private(string? action)
        {
            var task = run.TaskOf(key);
            Require((bool?)task["private"] == true && (bool?)task["paused"] == true &&
                !task.ToJsonString().Contains("MQVD-fictitious-only"), "shield not active " + action);
            Blocked(() => client.Call("clipboard_read"));
            Blocked(() => client.Call("list_windows"));
            Blocked(() => client.Call("type", new() { ["text"] = "unexpected" }));
            Blocked(() => client.Call("screenshot"));
            Blocked(() => client.Call("key", new() { ["keys"] = "enter" }));
            Blocked(() => Control("preview"));
            Blocked(() => Control("resume"));
            Blocked(() => Control("takeover"));
            if (action != null) Blocked(() => Control("resume", true));
            other.Call("type", new() { ["text"] = "乙" });
            using (var human = new AgentClient())
            {
                int version = (int)run.TaskOf(key)["version"]!;
                JsonObject Call(string op, JsonObject? input = null) => DesktopClient.Call(human,
                    new() { ["key"] = key, ["op"] = op, ["version"] = version, ["input"] = input, ["private"] = true }, true);
                version = (int)Call("takeover")["version"]!;
                Require(Call("preview")["png"] != null, "private frame");
                Blocked(() => Control("preview"));
                if (action != null) Call("manual_input", new() { ["op"] = "key", ["keys"] = "esc" });
            }
            Require(SpinWait.SpinUntil(() => (bool?)run.TaskOf(key)["manual"] == false, 3000), "operator still active");
            Require((bool?)run.TaskOf(key)["private"] == true, "disconnect revealed the task");
            Blocked(() => Control("preview"));
            Return();
        }
        try
        {
            Observe();
            foreach (var trigger in new[] { "f11", "f12" })
            {
                var marker = Guid.NewGuid().ToString("N");
                client.Call("clipboard_write", new() { ["text"] = marker });
                Blocked(() => client.Call("key", new() { ["keys"] = trigger + " ctrl+v" }));
                Private(trigger);
                var editor = client.Call("inspect", new() { ["window"] = Observe() })["elements"]!.AsArray()
                    .Single(e => (string?)e?["automationId"] == "editor");
                Require(string.IsNullOrEmpty((string?)editor!["text"]), "paste after sensitive transition " + trigger);
                Console.WriteLine($"Privacy {trigger} stopped paste within a single key sequence OK");
            }
            client.Call("key", new() { ["keys"] = "shift+f12" });
            Blocked(() => client.Call("type", new() { ["text"] = "ABC", ["intervalMs"] = 140 }));
            Private("confirm during typing");
            var ordinary = client.Call("inspect", new() { ["window"] = Observe() })["elements"]!.AsArray()
                .Single(e => (string?)e?["automationId"] == "editor");
            Require((string?)ordinary!["text"] == "A", "typed through confirmation");
            Console.WriteLine("Same-focus confirmation stopped typing after the first character OK");
            client.Call("key", new() { ["keys"] = "shift+f11" });
            JsonNode Counter() => client.Call("inspect", new() { ["window"] = Observe() })["elements"]!.AsArray()
                .Single(e => (string?)e?["automationId"] == "counter")!;
            var box = Counter()["bounds"]!;
            Blocked(() => client.Call("click", new() { ["input"] = "real", ["count"] = 2,
                ["x"] = (int)box["x"]! + (int)box["width"]! / 2, ["y"] = (int)box["y"]! + (int)box["height"]! / 2 }));
            Private("confirm during double click");
            Require((string?)Counter()["name"] == "Count 1", "clicked through confirmation");
            Console.WriteLine("Login after the first click stopped the second press OK");
            foreach (var trigger in new[] { "f2", "f11", "f12", "f1" })
            {
                client.Call("clipboard_write", new() { ["text"] = "MQVD-fictitious-only" });
                client.Call("key", new() { ["keys"] = trigger });
                Thread.Sleep(90);
                if (trigger == "f1") Blocked(() => client.Call("type", new() { ["text"] = "ABC", ["intervalMs"] = 140 }));
                else if (trigger == "f2") Blocked(() => client.Call("key", new() { ["keys"] = "ctrl+v" }));
                else if (trigger == "f11") Blocked(() => client.Call("list_windows"));
                else Blocked(() => client.Call("key", new() { ["keys"] = "enter" }));
                Private(trigger);
                Console.WriteLine($"Privacy {trigger}, handback, clipboard and independent task OK");
            }
            client.Call("key", new() { ["keys"] = "f1" });
            var target = client.Call("wait", new() { ["window"] = Observe(), ["automationId"] = "editor" })
                ["elements"]!.AsArray().Single(node => (string?)node?["automationId"] == "editor")!;
            Blocked(() => client.Call("element", new() { ["element"] = (string?)target["element"],
                ["action"] = "set_value", ["value"] = "ordinary" }));
            var receipt = client.Call("capabilities")["operations"]!.AsArray().Last();
            Require((string?)receipt?["operation"] == "element" && (string?)receipt["delivery"] == "pending" &&
                !receipt.ToJsonString().Contains("ordinary"), "private action receipt");
            Private("set_value");
            Console.WriteLine("UIA write switched focus to a password box, paused before reply, retained only pending receipt");
            var id = Observe();
            var waiting = Task.Run(() => Blocked(() => client.Call("wait", new()
                { ["window"] = id, ["text"] = "missing", ["timeout"] = 8000 })));
            Require(SpinWait.SpinUntil(() => (bool?)run.TaskOf(key)["busy"] == true, 2000), "wait not started");
            Control("shield");
            waiting.GetAwaiter().GetResult();
            Private(null);
            Console.WriteLine("Revocation during observation and interrupted private takeover OK");
            // F7 在右侧面板顶部放置一个未聚焦的虚构密码框。不能从普通区域拖入该框。
            client.Call("key", new() { ["keys"] = "f7" });
            var fields = client.Call("wait", new() { ["window"] = Observe(), ["automationId"] = "patterns" })
                ["elements"]!.AsArray();
            JsonNode Bounds(string id) => fields.Single(e => (string?)e?["automationId"] == id)!["bounds"]!;
            var source = Bounds("editor");
            var panel = Bounds("patterns");
            Blocked(() => client.Call("drag", new() { ["path"] = new JsonArray(
                new JsonArray((int)source["x"]! + 20, (int)source["y"]! + 60),
                new JsonArray((int)panel["x"]! + 20, (int)panel["y"]! + 8)) }));
            Require((bool?)run.Admin()["inputReleased"] == true, "drag held input");
            Private(null);
            Console.WriteLine("Drag into a masked field stopped before mouse down OK");
            var requestA = (string)client.Call("ask_user", new() { ["message"] = "MQVD-fictitious-only" })["requestId"]!;
            JsonObject Reminders()
            {
                Thread.Sleep(100);
                return run.Control("test_requests");
            }
            Require(SpinWait.SpinUntil(() => (string?)Reminders()["items"]?.AsArray().FirstOrDefault()?["id"] == requestA,
                3500), "first menu");
            var requestB = (string)other.Call("ask_user", new() { ["message"] = "Help B", ["timeout"] = 4500 })["requestId"]!;
            Require(SpinWait.SpinUntil(() => Reminders()["items"] is JsonArray { Count: 2 }, 3500), "both menu entries");
            Thread.Sleep(1100);
            var menu = Reminders();
            Require((int?)menu["notifications"] == 0 && !menu.ToJsonString().Contains("MQVD-fictitious-only") &&
                !menu.ToJsonString().Contains("Help B") && menu["items"]!.AsArray().Count == 2 &&
                new[] { (key, requestA), (otherKey, requestB) }.All(pair => menu["items"]!.AsArray().Any(row =>
                    (string?)row?["key"] == pair.Item1 && (string?)row?["id"] == pair.Item2 &&
                    (string?)row?["text"] == L.Format("AreaName", (int)row!["slot"]!))), "menu identity, content or dedup");
            Require(requestA != requestB && !run.Admin().ToJsonString().Contains("MQVD-fictitious-only"), "request privacy");
            Blocked(() => run.Admin("resume", new() { ["key"] = key, ["requestId"] = requestB }));
            Blocked(() => run.Admin("takeover", new() { ["key"] = otherKey, ["requestId"] = requestA }));
            Blocked(() => Control("resume"));
            run.Admin("reject", new() { ["key"] = key, ["requestId"] = requestA });
            Require((string?)run.TaskOf(key)["requestState"] == "rejected" && (bool?)run.TaskOf(key)["paused"] == true, "rejection resumed");
            Blocked(() => run.Admin("resume", new() { ["key"] = key, ["requestId"] = requestA }));
            Require(SpinWait.SpinUntil(() => (string?)other.Call("capabilities")["requestState"] == "timed_out", 5500), "timeout");
            Require(SpinWait.SpinUntil(() => Reminders()["items"] is JsonArray { Count: 0 }, 3500), "stale tray item");
            Console.WriteLine("Two silent numbered tray entries with manager closed, no request body, no duplicate, stale entries removed");
            Blocked(() => run.Admin("resume", new() { ["key"] = otherKey, ["requestId"] = requestB }));
            Blocked(() => other.Call("key", new() { ["keys"] = "enter" }));
            Control("resume");
            Observe();
            var current = (string)client.Call("ask_user", new() { ["message"] = "Help again" })["requestId"]!;
            Blocked(() => run.Admin("resume", new() { ["key"] = key, ["requestId"] = requestA }));
            run.Admin("resume", new() { ["key"] = key, ["requestId"] = current });
            Require((string?)run.TaskOf(key)["requestState"] == "handled", "fresh request failed");
            Console.WriteLine("Two concurrent requests, stale/cross-task receipts, decline, expiry and explicit handback OK");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); throw; }
    }
}
