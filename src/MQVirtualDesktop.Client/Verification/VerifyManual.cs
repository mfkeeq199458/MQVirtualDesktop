using System.Text.Json.Nodes;

namespace MQVirtualDesktop;

static partial class VerifyTools
{
    internal static int Manual(TestRun run)
    {
        var (c, _, key) = run.Start();
        var (other, _, neighbor) = run.Start();
        try
        {
            c.Call("key", new() { ["keys"] = "shift+f2" });
            string window = (string)c.Call("list_windows")["windows"]![0]!["window"]!;
            var target = c.Call("wait", new() { ["window"] = window, ["automationId"] = "canvas" })
                ["elements"]!.AsArray().Single(n => (string?)n?["automationId"] == "canvas")!["bounds"]!;
            int x = (int)target["x"]! + 60, y = (int)target["y"]! + 60;
            using var human = new AgentClient();
            int version = (int)run.TaskOf(key)["version"]!;
            JsonObject Control(string op, JsonObject? data = null, string? task = null, string? since = null) =>
                DesktopClient.Call(human, new() { ["op"] = op, ["key"] = task ?? key,
                    ["format"] = "control", ["version"] = version, ["since"] = since, ["input"] = data }, true);
            JsonObject Frame() => Control("preview");
            string Observe() => (string)Frame()["observation"]!;
            JsonObject Click(string? frame, string button = "left", int count = 1) => new()
                { ["op"] = "click", ["x"] = x, ["y"] = y, ["button"] = button, ["count"] = count, ["observation"] = frame };
            JsonObject Drag(string frame, int n) => new()
            {
                ["op"] = "drag", ["observation"] = frame, ["modifiers"] = "ctrl",
                ["path"] = new JsonArray(Enumerable.Range(0, n).Select(i => (JsonNode)new JsonArray(x + i % 2 * 175, y + i)).ToArray())
            };
            Blocked(() => DesktopClient.Call(human, new() { ["op"] = "takeover", ["key"] = key }, true));
            version = (int)Control("takeover")["version"]!;
            var image = Frame();
            Require((int?)image["version"] == version, "first frame does not match takeover");
            var basis = (string)image["observation"]!;
            Require(image["png"] != null && image["kind"]!.ToString() == "full", "initial manual image");
            var next = Control("preview", since: (string?)image["frameId"]);
            Require((string?)next["observation"] != basis, "stale manual reference");
            Blocked(() => DesktopClient.Call(human, new() { ["op"] = "manual_input", ["key"] = key, ["input"] = Click(basis) }, true));
            Blocked(() => DesktopClient.Call(human, new() { ["op"] = "manual_input", ["key"] = key, ["version"] = version - 1, ["input"] = Click(basis) }, true));
            Blocked(() => Control("manual_input", Click(null)));
            Blocked(() => Control("manual_input", Click(basis), neighbor));
            Control("manual_input", Click(basis, "left", 2));
            Control("manual_input", Click(Observe(), "middle"));
            Control("manual_input", new() { ["op"] = "scroll", ["observation"] = Observe(), ["x"] = x,
                ["y"] = y, ["direction"] = "right", ["amount"] = 1 });
            Control("manual_input", Drag(Observe(), 2));
            var start = Observe();
            var dragging = Task.Run(() => Blocked(() => Control("manual_input", Drag(start, 24))));
            Require(SpinWait.SpinUntil(() => (bool?)run.Admin()["ctrlDragging"] == true, 3500), "manual drag");
            var stopped = run.Admin("pause_all");
            dragging.GetAwaiter().GetResult();
            Require((int?)stopped["paused"] == 2 && stopped["operations"] is JsonArray { Count: 1 } receipts &&
                (string?)receipts[0]?["operation"] == "drag" && (int?)receipts[0]?["slot"] == 1 &&
                (string?)receipts[0]?["delivery"] == "unknown" && (bool?)run.Admin()["inputReleased"] == true,
                "pause all left input down or lost receipt");
            Blocked(() => Control("manual_input", Click(start)));
            Blocked(() => c.Call("key", new() { ["keys"] = "a" }));
            Blocked(() => other.Call("type", new() { ["text"] = "incorrect" }));
            Blocked(() => run.Admin("resume", new() { ["key"] = key, ["version"] = (int?)image["version"] }));
            Blocked(() => run.Admin("resume", new() { ["key"] = key, ["version"] = null }));
            Require((bool?)c.Call("capabilities")["paused"] == true, "stale confirmation resumed after pause all");
            run.Admin("resume", new() { ["key"] = key });
            Blocked(() => run.Admin("resume", new() { ["key"] = key }));
            Console.WriteLine("Approval from before pause-all, missing approval and repeat resume rejected");
            var latest = c.Call("list_windows")["windows"]![0]!;
            Require(((string)latest["title"]!).StartsWith("Pad L4 M1 H1 D1", StringComparison.Ordinal),
                "unexpected pointer counts " + latest["title"]);
            c.Call("inspect", new() { ["window"] = (string?)latest["window"] });
            run.Admin("resume", new() { ["key"] = neighbor });
            var otherWindow = other.Call("list_windows")["windows"]![0]!;
            var editor = other.Call("inspect", new() { ["window"] = (string?)otherWindow["window"] })
                ["elements"]!.AsArray().First(n => (string?)n?["automationId"] == "editor")!;
            Require(string.IsNullOrEmpty((string?)editor["text"]), "neighbor was edited");
            Blocked(() => Control("takeover"));
            version = (int)run.TaskOf(key)["version"]!;
            version = (int)Control("takeover")["version"]!;
            var late = Observe();
            run.Admin("pause", new() { ["key"] = key });
            Blocked(() => Control("manual_input", Click(late)));
            var revoked = run.TaskOf(key);
            Require((bool?)revoked["manual"] == false && (bool?)revoked["paused"] == true,
                "single pause did not revoke control");
            Console.WriteLine("Single pause revoked operator and old frame");
            Console.WriteLine("Manual frame, double-click, middle, horizontal wheel, drag, pause all, key release and isolation OK");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); throw; }
    }
}
