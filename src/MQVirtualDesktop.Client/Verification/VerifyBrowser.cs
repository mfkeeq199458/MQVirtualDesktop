using System.Diagnostics;
using System.Text.Json.Nodes;

namespace MQVirtualDesktop;

static partial class VerifyTools
{
    internal static int Browser(TestRun run)
    {
        var root = run.PrepareSamples();
        var profile = Path.Combine(root, "parent");
        var browser = InstalledApplications.Executable("chrome.exe");
        // 主会话只开无界面的空白测试副本，绝不连接用户浏览器。
        using var parent = Process.Start(new ProcessStartInfo(browser)
        {
            WindowStyle = ProcessWindowStyle.Hidden, CreateNoWindow = true, UseShellExecute = false,
            Arguments = $"--headless --no-first-run --user-data-dir=\"{profile}\" {TestSamples.BrowserOptions} about:blank"
        })!;
        try
        {
            Require(SpinWait.SpinUntil(() => File.Exists(Path.Combine(profile, "Local State")), 12000)
                && !parent.HasExited && parent.SessionId == (int)run.Original["parentSession"]!, "parent browser");
            var (other, otherPid, _) = run.Connect();
            var (client, pid, key) = run.Connect("browser");
            Require(pid != parent.Id && Directory.Exists(Path.Combine(root, "profiles", "chrome-" + key)), "profile");
            Console.WriteLine($"headless parent={parent.Id} separate child={pid} startup={client.StartState}");
            string Title(string title)
            {
                var match = client.Call("wait_window", new() { ["state"] = "responsive", ["query"] = "MQVD " + title,
                    ["pid"] = pid, ["timeout"] = 5500 });
                Require((bool?)match["matched"] == true, "web event missing " + title);
                return (string)match["window"]!;
            }

            var window = Title("ready");
            JsonObject Observe(int maximum = 60) => client.Call("inspect", new() { ["window"] = window,
                ["maxDepth"] = ToolLimits.Depth, ["maxElements"] = maximum });
            JsonObject Find(JsonObject tree, string name)
            {
                var matches = tree["elements"]!.AsArray().OfType<JsonObject>()
                    .Where(e => (string?)e["name"] == name && e["bounds"] != null).ToList();
                if (matches.Count == 1) return matches[0];
                var summary = string.Join(" ", tree["elements"]!.AsArray().GroupBy(n => (string?)n?["role"])
                    .Select(g => $"{g.Key}:{g.Count()}"));
                throw new InvalidOperationException($"{name} matches={matches.Count} truncated={tree["truncated"]} roles={summary}");
            }
            (int X, int Y) Center(string name)
            {
                var rect = Find(Observe(), name)["bounds"]!;
                return ((int)rect["x"]! + (int)rect["width"]! / 2, (int)rect["y"]! + (int)rect["height"]! / 2);
            }
            void Pointer(string op, (int X, int Y) point)
            {
                var reply = client.Call(op, new() { ["x"] = point.X, ["y"] = point.Y, ["input"] = "message" });
                Require((string?)reply["route"] == "message", "route " + op);
            }

            var tree = Observe(40);
            var input = Find(tree, "Sample field");
            Require(tree["elements"]!.AsArray().Any(e => (string?)e?["role"] == "Document"), "web document missing");
            Console.WriteLine($"UIA document in {tree["elements"]!.AsArray().Count} nodes, field actions={input["actions"]}");
            const string stamp = "Test042";
            client.Call("element", new() { ["element"] = (string)input["element"]!, ["action"] = "set_value", ["value"] = stamp });
            Require((string?)Find(Observe(), "Sample field")["text"] == stamp, "field value");
            Pointer("mouse_move", Center("Apply sample"));
            window = Title("hover");
            Pointer("click", Center("Apply sample"));
            window = Title("form " + stamp + " 1");
            Console.WriteLine("Web form set and read back, message hover and one click OK");
            // 同一个渲染窗口内切到另一个普通输入框，HWND 不变，后续字符仍必须停下。
            var first = Center("First part");
            client.Call("click", new() { ["x"] = first.X, ["y"] = first.Y, ["input"] = "real" });
            var focus = Observe();
            Console.WriteLine("Focus roles " + string.Join(",", focus["elements"]!.AsArray().OfType<JsonObject>()
                .Where(element => (bool?)element["focused"] == true).Select(e => (string?)e["role"])));
            Require((bool?)Find(focus, "First part")["focused"] == true, "browser did not focus first field");
            bool stopped = false;
            try { client.Call("type", new() { ["text"] = "前段后段", ["intervalMs"] = 180 }); }
            catch (InvalidOperationException error) when (error.Message.Contains(L.Format("TypePartial", 2)) &&
                error.Message.Contains(L.Get("FocusLost"))) { stopped = true; }
            var observed = Observe();
            var before = Find(observed, "First part");
            var after = Find(observed, "Next part");
            Console.WriteLine($"Web focus changed, stopped={stopped}, prefix={before["text"]?.ToString().Length ?? 0}, following={after["text"]?.ToString().Length ?? 0}");
            Require(stopped && (string?)before["text"] == "前段" && string.IsNullOrEmpty((string?)after["text"]) &&
                (bool?)after["focused"] == true, "same window web focus changed");
            var receipt = client.Call("capabilities")["operations"]!.AsArray().Last()!;
            Require((string?)receipt["operation"] == "type" && (int?)receipt["submitted"] == 2 &&
                (string?)receipt["delivery"] == "pending", "web focus partial receipt");
            window = Title("switched");
            var where = Center("Sample list");
            other.Call("clipboard_write", new() { ["text"] = "first" });
            other.Call("key", new() { ["keys"] = "menu" });
            bool HasMenu() => other.Call("list_windows")["windows"]!.AsArray().Any(w =>
                (int?)w?["pid"] == otherPid && (string?)w["className"] == "#32768");
            Require(SpinWait.SpinUntil(HasMenu, 2000), "menu missing");
            try
            {
                var clip = client.Call("clipboard_write", new() { ["text"] = "second" });
                Require((bool?)clip["pending"] == true && (string?)client.Call("clipboard_read")["text"] == "second"
                    && (string?)other.Call("clipboard_read")["text"] == "first", "clipboard lease");
                var pending = Task.Run(() => Pointer("scroll", where));
                Require(SpinWait.SpinUntil(() => pending.IsCompleted || run.Admin()["tasks"]!.AsArray()
                    .Any(t => (string?)t?["key"] == key && (string?)t["input"]?["reason"] == "capture"), 3500),
                    "capture not reported");
                Require(HasMenu(), "menu lost");
                var held = !pending.IsCompleted;
                other.Call("key", new() { ["keys"] = "esc" });
                pending.GetAwaiter().GetResult();
                window = Title("scroll");
                Console.WriteLine($"Inactive clipboard, native menu, captured={held}, message scroll verified");
            }
            finally { if (HasMenu()) other.Call("key", new() { ["keys"] = "esc" }); }

            var top = Center("Sample list");
            other.Call("key", new() { ["keys"] = "shift+f6" });
            bool HasDropdown() => other.Call("list_windows")["windows"]!.AsArray().Any(w =>
                (int?)w?["pid"] == otherPid && (string?)w["title"] == "MQVD dropdown" && (bool?)w["foreground"] == true);
            Require(SpinWait.SpinUntil(HasDropdown, 2000), "modeless menu not open");
            try
            {
                var moving = Task.Run(() => client.Call("scroll", new()
                    { ["x"] = top.X, ["y"] = top.Y, ["input"] = "message", ["direction"] = "up" }));
                Require(moving.Wait(4000) && (string?)moving.Result["route"] == "message", "modeless menu hold");
                window = Title("top");
                Require(HasDropdown(), "modeless menu lost");
            }
            finally { other.Call("key", new() { ["keys"] = "esc" }); }
            Console.WriteLine("Background wheel, retained focus and open modeless menu OK");
            var (x, y) = Center("Sample pad");
            client.Call("drag", new() { ["path"] = new JsonArray(new JsonArray(x - 100, y),
                new JsonArray(x - 30, y + 35), new JsonArray(x + 70, y - 20)) });
            window = Title("stroke");
            Pointer("click", Center("Export sample"));
            window = Title("exporting");
            other.Call("type", new() { ["text"] = "后台" });
            var output = Path.Combine(root, key, $"MQVD-{key}.txt");
            Require(SpinWait.SpinUntil(() => File.Exists(output), 12000), "download missing");
            Require(File.ReadAllText(output) == key + "," + stamp + ",1", "download content");
            Require(!parent.HasExited && (string?)other.Call("clipboard_read")["text"] == "first", "parent or clipboard");
            var secondWindow = other.Call("list_windows")["windows"]![0]!;
            Require((bool?)secondWindow["foreground"] == true, "unexpected focus transfer");
            Console.WriteLine("Real web canvas drag, background export file, neighboring foreground and independent parent OK");
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); throw; }
        finally
        {
            if (!parent.HasExited)
            {
                Require(parent.SessionId == (int)run.Original["parentSession"]! &&
                    string.Equals(parent.MainModule?.FileName, browser, StringComparison.OrdinalIgnoreCase), "unexpected parent");
                parent.Kill(); // 仅刚创建的无界面空白测试进程，使用原进程句柄。
                Require(parent.WaitForExit(6000), "headless cleanup");
            }
        }
    }
}
