using System.Globalization;
using System.Text.Json.Nodes;

namespace MQVirtualDesktop;

static partial class VerifyTools
{
    public static int Workspace(bool recoveryOnly = false)
    {
        using var run = new TestRun("--rotation --single");
        var root = recoveryOnly ? "" : run.PrepareSamples();
        var (client, pid, key) = run.Connect();
        string marker = Guid.NewGuid().ToString("N");
        JsonNode Window() => client.Call("list_windows")["windows"]!.AsArray().Single()!;
        void Key(string keys) => client.Call("key", new() { ["keys"] = keys });
        int Marker()
        {
            var entry = Window();
            Require((int?)entry["pid"] == pid, "unexpected fixture process");
            var data = client.Call("inspect", new() { ["window"] = (string?)entry["window"] })["elements"]!.AsArray();
            Require(data.Any(e => (string?)e?["automationId"] == "editor" && (string?)e?["text"] == marker),
                "unsaved marker");
            return int.Parse(data.Select(e => (string?)e?["name"]).Single(n => n?.StartsWith($"Task {pid} ", StringComparison.Ordinal) == true)!
                .Split(' ')[^1], CultureInfo.InvariantCulture);
        }
        try
        {
            client.Call("type", new() { ["text"] = marker });
            string id = (string)Window()["window"]!;
            Key("shift+f12");
            var alive = client.Call("wait_window", new() { ["state"] = "closed", ["window"] = id, ["timeout"] = 250 });
            Require((bool?)alive["matched"] == false && (int?)alive["activeProcesses"] == 1 &&
                client.Call("list_windows")["windows"]!.AsArray().Count == 0, "minimized was closed or restored");
            var restored = client.Call("wait_window", new() { ["query"] = "MQVD minimized", ["timeout"] = 5000 });
            Require((bool?)restored["matched"] == true, "minimize state lost");
            Console.WriteLine("Native minimize retained without false closure");

            Key("shift+f11");
            Thread.Sleep(220);
            try { Window(); throw new System.Diagnostics.UnreachableException("pinned window accepted"); }
            catch (InvalidOperationException e) when (e.Message.Contains(L.Get("DesktopIdentity").TrimEnd('。'))) { }
            var blocked = client.Call("capabilities");
            Require((bool?)blocked["paused"] == false && (string?)blocked["required"] == "list_windows" &&
                blocked["recoveryReason"] != null, "missing recovery state");
            Console.WriteLine($"Blocked conflict reason={blocked["recoveryReason"]}");
            void RejectInput(string reason)
            {
                try { Key("ctrl+a"); throw new System.Diagnostics.UnreachableException("input permitted"); }
                catch (InvalidOperationException e) when (e.Message.Contains(L.Get(reason).TrimEnd('。'))) { }
            }
            RejectInput("ObserveFirst");
            Thread.Sleep(2450);
            Require((string?)Window()["title"] == "MQVD unpinned", "pin not removed");
            RejectInput("InspectFirst");
            int first = Marker();
            Require(client.Call("capabilities")["required"] == null, "recovery incomplete");
            if (recoveryOnly)
            {
                Key("ctrl+a");
                Console.WriteLine("Pinned window blocked, list and inspect restored input without manual resume");
                run.Admin("pause", new() { ["key"] = key });
                try { Window(); throw new System.Diagnostics.UnreachableException("manual pause bypassed"); }
                catch (InvalidOperationException e) when (e.Message.Contains(L.Get("TaskStopped"))) { }
                var paused = client.Call("capabilities");
                Require((bool?)paused["paused"] == true && paused["required"] == null, "false recovery hint");
                Console.WriteLine("Manual pause remains effective");
                return 0;
            }

            var web = run.Connect("browser");
            Console.WriteLine($"download task={web.Key} hostStarted={run.Original["started"]}");
            var before = run.Admin();
            string desktop = (string)TestRun.TaskOf(before, key)["desktop"]!;
            string second = (string)TestRun.TaskOf(before, web.Key)["desktop"]!;
            Require(desktop != second, "shared desktop");
            string Page(string label)
            {
                var result = web.Client.Call("wait_window", new() { ["query"] = "MQVD " + label,
                    ["state"] = "responsive", ["pid"] = web.Pid, ["timeout"] = 8000 });
                Require((bool?)result["matched"] == true, "web page " + label);
                return (string)result["window"]!;
            }
            var body = web.Client.Call("inspect", new() { ["window"] = Page("ready"), ["maxDepth"] = ToolLimits.Depth,
                ["maxElements"] = 60 });
            var button = body["elements"]!.AsArray().Single(e => (string?)e?["name"] == "Export sample")!["bounds"]!;
            long started = Environment.TickCount64;
            web.Client.Call("click", new() { ["input"] = "message", ["x"] = (int)button["x"]! + 30,
                ["y"] = (int)button["y"]! + 15 });
            Page("exporting");
            int later = Marker();
            Require(later > first, "timer stopped while hidden");
            var file = Path.Combine(root, web.Key, $"MQVD-{web.Key}.txt");
            // 页面在收到点击 2200 毫秒后才绘制并导出。必须在此之前完成切换，不能用切回后的补画证明后台渲染。
            long switched = Environment.TickCount64 - started;
            Require(switched < 2200 && !File.Exists(file) && (string?)run.Admin()["activeKey"] == key, "not hidden before export");
            Require(SpinWait.SpinUntil(() => File.Exists(file), 15000) && File.ReadAllText(file) == TestSamples.WorkspaceExport(web.Key) &&
                (string?)run.Admin()["activeKey"] == key, "hidden canvas readback and download");
            var inactive = run.Admin("preview", new() { ["key"] = web.Key, ["format"] = "thumb" });
            Require((string?)inactive["kind"] == "inactive" && (string?)run.Admin()["activeKey"] == key, "preview stole desktop");
            Page("exported");
            Console.WriteLine($"Hidden timer {first} -> {later}, switched in {switched} ms, hidden canvas RGBA, download and inactive preview OK");

            run.Control("disconnect");
            run.WaitForState("disconnected", 8000);
            Thread.Sleep(1800);
            run.Control("reconnect");
            run.WaitForState("logged-in", 95000);
            var after = run.Admin();
            var editorTask = TestRun.TaskOf(after, key);
            var webTask = TestRun.TaskOf(after, web.Key);
            Require((string?)editorTask["desktop"] == desktop && (string?)webTask["desktop"] == second &&
                (bool?)editorTask["paused"] == true && (bool?)webTask["paused"] == true, "workspace changed");
            run.Admin("resume", new() { ["key"] = key });
            Require(Marker() > later, "lost marker");
            run.Admin("resume", new() { ["key"] = web.Key });
            web.Client.Call("list_windows");
            string page = Page("exported");
            web.Client.Call("inspect", new() { ["window"] = page, ["maxElements"] = 40 });
            Console.WriteLine("Physical RDP reconnect, original desktop identifiers, unsaved editor and completed export OK");
            return 0;
        }
        catch (Exception e) { Console.Error.WriteLine(e); throw; }
    }
}
