using System.Diagnostics;
using System.Text.Json.Nodes;

namespace MQVirtualDesktop;

static partial class VerifyTools
{
    // 使用两个独立的 Windows 文件夹视图和同名空子目录。绝不按标题认领系统外壳。
    internal static int Explorer(TestRun run)
    {
        string root = run.PrepareSamples();

        static void Deny(TestRun.Connection client, string reference)
        {
            try { client.Call("inspect", new() { ["window"] = reference, ["document"] = true }); }
            catch (InvalidOperationException e) when (e.Message == L.Get("UnknownWindow")) { return; }
            throw new InvalidOperationException("Stale or foreign folder reference accepted");
        }

        (TestRun.Connection Client, string Key, string Window) Start()
        {
            var (client, pid, key) = run.Connect("folder");
            Console.WriteLine($"Explorer launch={client.StartState}");
            var ready = client.Call("wait_window", new() { ["pid"] = pid, ["state"] = "responsive", ["timeout"] = 7500 });
            Require((bool?)ready["matched"] == true && ready["windows"] is JsonArray { Count: 1 } &&
                (string?)ready["windows"]![0]!["window"] == (string?)ready["window"], "Explorer not in the test job");
            using var process = Process.GetProcessById(pid);
            // list_windows 会作废 wait_window 的引用。只以新列表中重新核验的唯一窗口做后续读取。
            var page = client.Call("list_windows");
            var review = run.Admin("review_close", new() { ["key"] = key });
            Require((bool?)page["truncated"] == false && page["windows"] is JsonArray { Count: 1 } &&
                page["windows"]![0] is JsonObject item && (string?)item["title"] == L.Get("FolderView") &&
                (int?)item["pid"] == pid && (bool?)item["ownedPopup"] == false && (bool?)item["enabled"] == true &&
                (int?)review["windowCount"] == 1 && review["processes"]!.AsArray()
                    .Any(p => (int?)p?["pid"] == pid && (int?)p["windows"] == 1), "unexpected Explorer window");
            string reference = (string)page["windows"]![0]!["window"]!;
            Require(process.SessionId == (int)run.Original["childSession"]! && !process.HasExited &&
                process.StartTime.ToUniversalTime().Ticks >= (long)run.Original["started"]! &&
                string.Equals(process.MainModule?.FileName, Path.Combine(AppContext.BaseDirectory,
                    "MQVirtualDesktop.Host.exe"), StringComparison.OrdinalIgnoreCase), "Explorer process mismatch");
            Deny(client, (string)ready["window"]!);
            Require(!client.Call("inspect", new() { ["window"] = reference }).ContainsKey("document"), "implicit excerpt");
            return (client, key, reference);
        }

        JsonObject Inspect((TestRun.Connection Client, string Key, string Window) task, int? count, string folder = "")
        {
            var expected = Path.Combine(root, task.Key, folder);
            JsonObject? tree = null, excerpt = null;
            int selected = -1;
            bool matched = SpinWait.SpinUntil(() =>
            {
                tree = task.Client.Call("inspect", new() { ["window"] = task.Window, ["document"] = true, ["maxElements"] = 100 });
                excerpt = tree["document"]!.AsObject();
                if ((string?)excerpt["location"] is string found)
                    Require(found == Path.Combine(root, task.Key) || found == Path.Combine(root, task.Key, "Selected"),
                        "wrong folder");
                var items = tree["elements"]!.AsArray().OfType<JsonObject>().Where(e =>
                    (string?)e["role"] == "ListItem" && (string?)e["name"] is "Selected" or "Other").ToArray();
                selected = items.Count(e => (bool?)e["selected"] == true);
                return (string?)excerpt["kind"] == "explorer" && (bool?)excerpt["truncated"] == false &&
                    (string?)excerpt["location"] == expected && (int?)excerpt["selectedCount"] == selected &&
                    items.Length == (folder == "" ? 2 : 0) && items.All(e => e["selected"] != null) &&
                    (count == null ? selected <= 1 : selected == count);
            }, 3600);
            Require(matched, $"Explorer subfolder={folder != ""} location={(string?)excerpt?["location"] == expected} " +
                $"expected={count} UIA={selected} actual={excerpt?["selectedCount"]} reason={excerpt?["reason"]}");
            return tree!;
        }

        var first = Start();
        var second = Start();
        Deny(first.Client, second.Window);
        Deny(second.Client, first.Window);
        Inspect(second, 0);
        void SelectFolder(JsonObject tree)
        {
            var item = tree["elements"]!.AsArray().Single(e => (string?)e?["name"] == "Selected" &&
                (string?)e["role"] == "ListItem")!;
            var bounds = item["bounds"]!;
            first.Client.Call("click", new() { ["x"] = (int)bounds["x"]! + 15,
                ["y"] = (int)bounds["y"]! + (int)bounds["height"]! / 2, ["input"] = "real" });
        }
        SelectFolder(Inspect(first, 0));
        Inspect(first, 1);
        first.Client.Call("key", new() { ["keys"] = "ctrl+a" });
        Inspect(first, 2);
        Inspect(second, 0);
        Console.WriteLine("Two owned Windows folder views, stale and cross-task references denied, counts 0/1/2 verified");
        // 不依赖系统的文件夹排序或 End 键在末项的行为，按当前元素坐标明确单选。
        SelectFolder(Inspect(first, 2));
        Inspect(first, 1);
        first.Client.Call("key", new() { ["keys"] = "enter" });
        Inspect(first, 0, "Selected");
        first.Client.Call("key", new() { ["keys"] = "alt+up" });
        // Windows 返回上层时可以重新选中刚离开的目录，按独立 UIA 状态逐项核对。
        var returned = Inspect(first, null);
        first.Client.Call("key", new() { ["keys"] = "alt+up" });
        Inspect(first, (int)returned["document"]!["selectedCount"]!);
        Inspect(second, 0);
        Console.WriteLine("Selected subdirectory, return to root and navigation boundary verified, neighbor unchanged");
        return 0;
    }
}
