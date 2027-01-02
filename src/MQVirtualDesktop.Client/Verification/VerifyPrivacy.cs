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
        try
        {
            Observe();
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
