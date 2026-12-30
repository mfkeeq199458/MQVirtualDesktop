using System.Diagnostics;
using System.Text.Json.Nodes;

namespace MQVirtualDesktop;

static class VerifyRotation
{
    public static int Run(bool adaptive = false)
    {
        using var run = new TestRun(adaptive ? "--rotation --test-adaptive" : "--rotation --single");
        if (adaptive)
        {
            var state = run.Admin();
            if ((bool?)state["rotation"] != true || (int?)state["width"] != 3840 || (int?)state["height"] != 2160)
                throw new InvalidOperationException("4K rotation");
            Console.WriteLine("3840 x 2160 rotation OK");
        }
        try
        {
            var samples = new List<long>();
            var frame = new List<long>();
            var ready = new List<long>();
            var tasks = new[] { run.Start(), run.Start() };
            var first = tasks[0].Channel.Call("clipboard_write", new() { ["text"] = "A" });
            var second = tasks[1].Channel.Call("clipboard_write", new() { ["text"] = "B" });
            if ((bool?)first["pending"] != true || (bool?)second["pending"] != false ||
                (string?)run.Admin()["activeKey"] != tasks[1].Key) throw new InvalidOperationException("inactive transfer");
            var desktops = new Dictionary<string, string>();
            for (int turn = 0; turn < 100; turn++)
            {
                var item = tasks[turn % 2];
                var sw = Stopwatch.StartNew();
                var window = item.Channel.Call("list_windows")["windows"]!.AsArray().Single()!;
                var bounds = window["bounds"]!;
                var current = run.Admin();
                var task = TestRun.TaskOf(current, item.Key);
                var desktop = (string)task["desktop"]!;
                if ((int?)window["pid"] != item.Pid || (string?)current["activeKey"] != item.Key ||
                    desktops.TryGetValue(item.Key, out var previous) && previous != desktop ||
                    desktops.Any(kv => kv.Key != item.Key && kv.Value == desktop)) throw new InvalidOperationException("identity");
                desktops[item.Key] = desktop;
                frame.Add((long)task["switchFrameMs"]!);
                ready.Add((long)task["switchReadyMs"]!);
                int x = (int)bounds["x"]! + 20, y = (int)bounds["y"]! + 45;
                long deadline = Environment.TickCount64 + 2000;
                while (true)
                {
                    var pixel = item.Channel.Call("screenshot", new() { ["x"] = x, ["y"] = y, ["width"] = 1, ["height"] = 1 });
                    var rgb = VerificationImage.FirstPixel(Convert.FromBase64String((string)pixel["png"]!));
                    if (rgb == (30, item.Pid >> 8 & 255, item.Pid & 255)) break;
                    if (Environment.TickCount64 > deadline) throw new TimeoutException($"marker {item.Pid} expected, got {rgb} at {x},{y}");
                    Thread.Sleep(40);
                }
                samples.Add(sw.ElapsedMilliseconds);
                if (turn is 0 or 1 or 98 or 99)
                {
                    var active = item.Channel.Call("clipboard_read");
                    var idle = tasks[1 - turn % 2].Channel.Call("clipboard_read");
                    if ((string?)active["route"] != "clipboard" || (string?)idle["route"] != "memory" ||
                        (string?)active["text"] != (turn % 2 == 0 ? "A" : "B") ||
                        (string?)idle["text"] != (turn % 2 == 0 ? "B" : "A") ||
                        (string?)run.Admin()["activeKey"] != item.Key) throw new InvalidOperationException("clipboard ownership");
                }
                item.Channel.Call("type", new() { ["text"] = (turn % 2 == 0 ? "甲" : "乙") });
                if (turn is 0 or 1 or 98 or 99)
                {
                    var obs = item.Channel.Call("inspect", new() { ["window"] = (string?)window["window"] });
                    var edit = obs["elements"]!.AsArray().Single(e => (string?)e!["role"] == "Edit")!;
                    if ((string?)edit["text"] != new string(turn % 2 == 0 ? '甲' : '乙', turn / 2 + 1)) throw new InvalidOperationException("text");
                    Console.WriteLine($"turn={turn} {obs["elements"]!.AsArray().Select(e => (string?)e?["name"]).FirstOrDefault(s => s?.StartsWith("Task ", StringComparison.Ordinal) == true)}");
                }
                if (turn == 2 || turn == 8) item.Channel.Call("key", new() { ["keys"] = "f11" });
                if (turn % 20 == 19) Console.WriteLine($"verified {turn + 1} switches");
            }
            // 两个独立通道同时申请观察。不得在控件读取和相应截图之间切到另一桌面。
            var references = tasks.Select(t => (string)t.Channel.Call("list_windows")["windows"]![0]!["window"]!).ToArray();
            Parallel.For(0, tasks.Length, i =>
            {
                for (int iteration = 0; iteration < 6; iteration++)
                {
                    var result = tasks[i].Channel.Call("inspect", new() { ["window"] = references[i],
                        ["includeScreenshot"] = true, ["document"] = true });
                    var editor = result["elements"]!.AsArray().Single(e => (string?)e?["role"] == "Edit")!;
                    if ((int?)result["window"]?["pid"] != tasks[i].Pid || result["document"] == null ||
                        (string?)editor["text"] != new string(i == 0 ? '甲' : '乙', 50) ||
                        result["screenshot"] is not JsonObject picture || result["window"]?["bounds"] is not JsonObject bounds)
                        throw new InvalidDataException("inconsistent observation");
                    var png = Convert.FromBase64String((string)picture["png"]!);
                    var size = VerificationImage.Size(png);
                    if (size.Width != (int?)bounds["width"] || size.Height != (int?)bounds["height"] ||
                        (int?)picture["x"] != (int?)bounds["x"] || (int?)picture["y"] != (int?)bounds["y"])
                        throw new InvalidDataException("inconsistent observation bounds");
                }
            });
            Console.WriteLine("Two concurrent channels, 12 observations with original PID, text and window crop OK");
            // 接管期间另一个任务的刷新不能切走。挂起后先释放接管，再由管理端确认交还。
            using (var takeover = new AgentClient())
            {
                var active = tasks[1];
                // 并发观察的完成顺序不固定。先切到另一桌面，和接管窗口一样在授权后请求首帧。
                tasks[0].Channel.Call("list_windows");
                if ((string?)run.Admin()["activeKey"] != tasks[0].Key) throw new InvalidOperationException("initial desktop");
                var cmd = new JsonObject { ["op"] = "takeover", ["key"] = active.Key };
                TestRun.ReadVersion(takeover, cmd);
                var grant = DesktopClient.Call(takeover, cmd, true);
                var control = DesktopClient.Call(takeover, new() { ["op"] = "preview", ["key"] = active.Key, ["format"] = "control" }, true);
                var status = run.Admin();
                var owner = TestRun.TaskOf(status, active.Key);
                if ((string?)status["activeKey"] != active.Key || (string?)owner["desktop"] != desktops[active.Key] ||
                    (bool?)owner["manual"] != true || (bool?)owner["paused"] != true ||
                    (string?)control["key"] != active.Key || (int?)control["connection"] != (int)status["connection"]! ||
                    (int?)control["version"] != (int)grant["version"]! || (int?)owner["version"] != (int)grant["version"]! ||
                    (string?)control["format"] != "control" || (string?)control["kind"] != "full" ||
                    string.IsNullOrEmpty((string?)control["observation"]) || string.IsNullOrEmpty((string?)control["png"]))
                    throw new InvalidOperationException("inactive desktop takeover frame");
                try { tasks[0].Channel.Call("list_windows"); throw new UnreachableException("switched during takeover"); }
                catch (InvalidOperationException e) when (e.Message.Contains(L.Get("TakeoverLocked").TrimEnd('。'))) { }
                try
                {
                    Activate(run, tasks[0].Key);
                    throw new UnreachableException("switched by manager during takeover");
                }
                catch (InvalidOperationException e) when (e.Message.Contains(L.Get("TakeoverLocked").TrimEnd('。'))) { }
                if ((string?)run.Admin()["activeKey"] != active.Key) throw new InvalidOperationException("manual lock");
            }
            if (!SpinWait.SpinUntil(() => run.Admin()["tasks"]!.AsArray().All(t => (bool?)t?["manual"] == false), 2500))
                throw new TimeoutException("takeover release");
            run.Admin("resume", new() { ["key"] = tasks[1].Key });
            VerifyTabs(run, tasks, desktops);
            tasks[0].Channel.Call("key", new() { ["keys"] = "f9" });
            Thread.Sleep(350);
            tasks[1].Channel.Call("list_windows");
            var modal = tasks[0].Channel.Call("list_windows")["windows"]!.AsArray();
            if (!modal.Any(w => (bool?)w?["ownedPopup"] == true)) throw new InvalidOperationException("modal missing");
            Console.WriteLine("Takeover lock and modal group OK");
            static string Metrics(List<long> values)
            {
                values.Sort();
                return $"median={values[49]} p95={values[94]} max={values[^1]}";
            }
            Console.WriteLine("Frame ms " + Metrics(frame) + ", input ready ms " + Metrics(ready) + ", marker ms " + Metrics(samples));
            return 0;
        }
        catch (Exception e) { Console.Error.WriteLine(e); throw; }
    }

    static JsonObject Activate(TestRun run, string key) => run.Admin("preview",
        new() { ["key"] = key, ["format"] = "detail", ["activate"] = true });

    // 和管理器点选标签使用同一种请求。第三项有两个同名的独立窗口，最后一项关闭再复用位置。
    static void VerifyTabs(TestRun run, (VerificationChannel Channel, int Pid, string Key)[] original,
        Dictionary<string, string> desktops)
    {
        var third = run.Connect();
        int sibling = (int)third.Client.Call("fixture")["pid"]!;
        run.RegisterChild(third.Key, sibling);
        var fourth = run.Connect();
        var keys = new[] { original[0].Key, original[1].Key, third.Key, fourth.Key };
        var initial = run.Admin();
        if ((int?)initial["capacity"] != 4 || initial["tasks"] is not JsonArray { Count: 4 } ||
            (bool?)initial["rotation"] != true) throw new InvalidOperationException("workspace count");
        foreach (var key in keys)
        {
            var desktop = (string)TestRun.TaskOf(initial, key)["desktop"]!;
            if (!Guid.TryParseExact(desktop, "N", out var id) || id == Guid.Empty ||
                desktops.TryGetValue(key, out var prior) && prior != desktop ||
                desktops.Any(pair => pair.Key != key && pair.Value == desktop)) throw new InvalidOperationException("workspace changed");
            desktops[key] = desktop;
        }

        var frames = new Dictionary<string, string>();
        void Select(string key, string idle)
        {
            var picture = Activate(run, key);
            var current = run.Admin();
            var task = TestRun.TaskOf(current, key);
            if ((string?)current["activeKey"] != key || (string?)task["desktop"] != desktops[key] ||
                (string?)picture["key"] != key || (int?)picture["version"] != (int?)task["version"] ||
                (int?)picture["connection"] != (int?)current["connection"] || (string?)picture["kind"] != "full" ||
                (string?)picture["format"] != "detail" || (string?)picture["frameId"] is not { Length: 32 } frame ||
                frames.TryGetValue(frame, out var seen) && seen != key) throw new InvalidDataException("tab preview identity");
            frames[frame] = key;
            var png = Convert.FromBase64String((string)picture["png"]!);
            var size = VerificationImage.Size(png);
            if (png.Length != (int?)picture["imageBytes"] || size.Width != (int?)picture["width"] ||
                size.Height != (int?)picture["height"]) throw new InvalidDataException("tab image");
            var thumbnail = run.Admin("preview", new() { ["key"] = idle, ["format"] = "thumb" });
            if ((string?)thumbnail["kind"] != "inactive" || thumbnail.ContainsKey("png") ||
                (string?)run.Admin()["activeKey"] != key) throw new InvalidOperationException("background thumbnail switched desktop");
        }

        foreach (int i in new[] { 0, 2, 1, 3 }) Select(keys[i], keys[(i + 1) % 4]);
        var windows = third.Client.Call("list_windows")["windows"]!.AsArray();
        var pair = new HashSet<int> { third.Pid, sibling };
        if (windows.Count != 2 || !pair.SetEquals(windows.Select(w => (int)w!["pid"]!))) throw new InvalidOperationException("window group");
        var review = run.Admin("review_close", new() { ["key"] = third.Key });
        if ((int?)review["processCount"] != 2 || (int?)review["windowCount"] != 2 ||
            !pair.SetEquals(review["processes"]!.AsArray().Select(p => (int)p!["pid"]!))) throw new InvalidOperationException("group review");
        fourth.Client.Call("release");
        var released = run.Admin();
        if ((int?)released["pendingDesktops"] != 0 || released["tasks"] is not JsonArray { Count: 3 })
            throw new InvalidOperationException("fourth desktop retained");
        var replacement = run.Connect();
        var row = run.TaskOf(replacement.Key);
        if (keys.Contains(replacement.Key) || (int?)row["slot"] != (int?)TestRun.TaskOf(initial, fourth.Key)["slot"] ||
            (string?)row["desktop"] is not { Length: 32 } fresh || desktops.ContainsValue(fresh))
            throw new InvalidOperationException("desktop reused");
        desktops.Add(replacement.Key, fresh);
        Select(replacement.Key, third.Key);
        for (int i = 0; i < original.Length; i++)
        {
            var item = original[i];
            Select(item.Key, replacement.Key);
            var window = item.Channel.Call("list_windows")["windows"]!.AsArray().Single()!;
            var tree = item.Channel.Call("inspect", new() { ["window"] = (string?)window["window"] });
            var edit = tree["elements"]!.AsArray().Single(e => (string?)e?["role"] == "Edit")!;
            if ((int?)window["pid"] != item.Pid || (string?)edit["text"] != new string(i == 0 ? '甲' : '乙', 50))
                throw new InvalidOperationException("tab lost unsaved text");
        }
        Console.WriteLine("Four live desktop previews, inactive thumbnails, two-window group, fresh replacement and unsaved text OK");
    }
}
