using System.Diagnostics;

namespace MQVirtualDesktop;

static partial class VerifyTools
{
    // 在同一登录中反复关闭带延迟格式的作业。新任务必须能取得输入权，且看不到上一任务的内容。
    public static int ClipboardCycles()
    {
        using var run = new TestRun("--dual");
        for (int i = 0; i <= 30; i++)
        {
            var (client, _, _) = run.Connect();
            client.Call("type", new() { ["text"] = "新" });
            string window = (string)client.Call("list_windows")["windows"]!.AsArray().Single()!["window"]!;
            Require((bool?)client.Call("wait", new() { ["window"] = window, ["text"] = "新" })["matched"] == true &&
                (string?)client.Call("clipboard_read")["text"] == "", "input or clipboard " + i);
            if (i == 30) break;
            client.Call("key", new() { ["keys"] = "ctrl+f1" });
            var result = client.Call("wait_window", new() { ["query"] = "MQVD rich copy", ["timeout"] = 4500 });
            Require((bool?)result["matched"] == true && (string?)client.Call("clipboard_read")["text"] == "复制Ａ",
                "delay owner " + i);
            run.NextGroup();
            if (i % 5 == 4) Console.WriteLine($"Released {i + 1} delayed clipboard owners");
        }
        Console.WriteLine("30 delayed clipboard owners released and reassigned to fresh tasks");
        return 0;
    }

    internal static int InputRecovery(TestRun run)
    {
        var (client, _, key) = run.Connect();
        string Read()
        {
            var window = (string)client.Call("list_windows")["windows"]![0]!["window"]!;
            var tree = client.Call("inspect", new() { ["window"] = window, ["maxTextChars"] = 4096 });
            return (string?)tree["elements"]!.AsArray().Single(e => (string?)e?["automationId"] == "editor")!["text"] ?? "";
        }

        try
        {
            string text = string.Concat(Enumerable.Repeat("ＭＱ中文、e\u0301😀", 48));
            Blocked(() => client.Call("type", new() { ["text"] = text, ["intervalMs"] = 500 }));
            Require(Read() == "", "over-budget input was sent");
            var accepted = client.Call("type", new() { ["text"] = text, ["intervalMs"] = 1 });
            Require((int?)accepted["submitted"] == text.EnumerateRunes().Count() && Read() == text, "long text");
            Console.WriteLine($"Full-width, combining marks, emoji, budget and {accepted["submitted"]} scalars read back");
            foreach (bool disconnect in new[] { false, true })
            {
                client.Call("key", new() { ["keys"] = "ctrl+a backspace" });
                Require(Read() == "", "clear sample");
                string slow = "甲乙丙丁戊己庚辛壬癸" + Guid.NewGuid().ToString("N");
                var pending = Task.Run(() =>
                {
                    try { client.Call("type", new() { ["text"] = slow, ["intervalMs"] = 180 }); }
                    catch (Exception ex) when (ex is IOException or InvalidOperationException or OperationCanceledException)
                    { return ex.Message; }
                    throw new UnreachableException("uninterrupted input");
                });
                string? id = null;
                Require(SpinWait.SpinUntil(() =>
                {
                    var action = run.TaskOf(key)["operation"];
                    id = (string?)action?["operationId"];
                    return id != null && (int?)action?["submitted"] >= 3;
                }, 4500), "no progress receipt");
                if (disconnect) client.Dispose();
                else run.Admin("pause", new() { ["key"] = key });
                string message = pending.GetAwaiter().GetResult();
                Require(SpinWait.SpinUntil(() =>
                {
                    var task = run.TaskOf(key);
                    return (bool?)task["busy"] == false && (bool?)task[disconnect ? "detached" : "paused"] == true;
                }, 3500), "request not stopped");
                if (disconnect) client.Reconnect();
                else run.Admin("resume", new() { ["key"] = key });
                Blocked(() => client.Call("type", new() { ["text"] = "wrong" }));
                string received = Read();
                var receipt = client.Call("capabilities")["operations"]!.AsArray()
                    .Single(r => (string?)r?["operationId"] == id)!;
                int count = (int)receipt["submitted"]!;
                Require(count >= 3 && count < slow.Length && received == slow[..count] &&
                    (string?)receipt["delivery"] == "pending" && !receipt.ToJsonString().Contains(received) &&
                    (disconnect || message.Contains(L.Format("TypePartial", count))), "submitted prefix mismatch");
                Require((bool?)run.Admin()["inputReleased"] == true, "held input");
                Console.WriteLine($"Paused={(!disconnect)} disconnected={disconnect} prefix={count}, verified without replay");
            }
            VerifyClipboard(run, client);
            // 必须先结束延迟提供剪贴板数据的整个作业，再在同一子会话重新分配输入权。
            run.NextGroup();
            var (next, _, nextKey) = run.Connect();
            next.Call("type", new() { ["text"] = "新任务" });
            Require((string?)next.Call("clipboard_read")["text"] == "", "previous clipboard not isolated");
            var current = (string)next.Call("list_windows")["windows"]![0]!["window"]!;
            Require((bool?)next.Call("wait", new() { ["window"] = current, ["text"] = "新任务" })["matched"] == true,
                "new task did not receive input");
            Console.WriteLine("Fresh task typed successfully after delayed clipboard owner exited, no inherited text");
            VerifyCompetingCopy(run, next, nextKey);
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); throw; }
    }
    static void VerifyCompetingCopy(TestRun run, TestRun.Connection current, string key)
    {
        var other = run.Connect().Client;
        other.Call("key", new() { ["keys"] = "ctrl+f3" });
        current.Call("key", new() { ["keys"] = "ctrl+home" });
        var wait = other.Call("wait_window", new() { ["query"] = "MQVD competing", ["timeout"] = 5000 });
        Require((bool?)wait["matched"] == true, "delayed competition not observed");
        try { current.Call("clipboard_read"); throw new UnreachableException("competing clipboard accepted"); }
        catch (InvalidOperationException error) when (error.Message.Contains(L.Get("ClipboardBusy"))) { }
        using var admin = new AgentClient();
        var approval = DesktopClient.Call(admin, new() { ["op"] = "review_close", ["key"] = key }, true);
        DesktopClient.Call(admin, new() { ["op"] = "close", ["key"] = key, ["ticket"] = (string?)approval["ticket"] }, true);
        var read = other.Call("wait", new() { ["window"] = (string?)wait["window"], ["automationId"] = "verifyCopy" });
        var button = read["elements"]!.AsArray().Single(e => (string?)e?["automationId"] == "verifyCopy")!;
        var b = button["bounds"]!;
        Require((bool?)button["enabled"] == true && (int?)b["width"] > 0 && (int?)b["height"] > 0, "owner check unavailable");
        var click = other.Call("click", new() { ["input"] = "message",
            ["x"] = (int)b["x"]! + (int)b["width"]! / 2, ["y"] = (int)b["y"]! + (int)b["height"]! / 2 });
        Require((string?)click["route"] == "message" && (bool?)other.Call("wait_window", new()
            { ["query"] = "MQVD copy kept", ["timeout"] = 3000 })["matched"] == true, "another task's clipboard changed at close");
        other.Call("type", new() { ["text"] = "可继续" });
        Console.WriteLine("Competing version and owner unchanged across job termination, original writer cleared its own copy");
    }

    static void VerifyClipboard(TestRun run, TestRun.Connection client)
    {
        var (neighbor, _, _) = run.Connect();
        static void Key(TestRun.Connection c, string keys) => c.Call("key", new() { ["keys"] = keys });
        static void Title(TestRun.Connection c, string expected)
        {
            var result = c.Call("wait_window", new() { ["query"] = "MQVD " + expected, ["timeout"] = 4500 });
            if ((bool?)result["matched"] != true)
            {
                string? title = (string?)c.Call("list_windows")["windows"]?[0]?["title"];
                throw new InvalidOperationException("clipboard state " + expected + " / " +
                    (title?.StartsWith("MQVD ", StringComparison.Ordinal) == true ? title : "not reported"));
            }
        }
        void Conflict(Action action)
        {
            try { action(); }
            catch (InvalidOperationException e) when (e.Message.Contains(L.Get("ClipboardBusy")) ||
                e.Message.Contains(L.Get("ClipboardWriteFailed"))) { return; }
            throw new UnreachableException("clipboard conflict ignored");
        }
        Key(client, "ctrl+a backspace");
        Key(client, "ctrl+f1");
        Title(client, "rich copy");
        Require((string?)client.Call("clipboard_read")["text"] == "复制Ａ", "rich text");
        Key(client, "ctrl+f2");
        Title(client, "restored");
        Console.WriteLine("Verified five native clipboard formats before switching");
        Key(client, "ctrl+f1");
        Title(client, "rich copy");
        var held = neighbor.Call("clipboard_write", new() { ["text"] = "乙" });
        Require((bool?)held["pending"] == true, "inactive write");
        Key(neighbor, "shift+insert");
        var target = (string)neighbor.Call("list_windows")["windows"]![0]!["window"]!;
        neighbor.Call("wait", new() { ["window"] = target, ["text"] = "乙", ["matchesOnly"] = true });
        Key(client, "ctrl+f2");
        Title(client, "restored");
        Console.WriteLine("HTML, RTF, Unicode text, file list and bitmap restored. Shift+Insert isolated.");

        Key(client, "ctrl+f5");
        Title(client, "occupied");
        Conflict(() => client.Call("clipboard_read"));
        Conflict(() => client.Call("clipboard_write", new() { ["text"] = "wrong" }));
        Conflict(() => Key(client, "ctrl+v"));
        Title(client, "unlocked");
        var prior = client.Call("clipboard_read");
        Require((string?)prior["text"] == "复制Ａ", "locked clipboard changed");
        Key(neighbor, "ctrl+f3");
        Title(neighbor, "delayed");
        Key(client, "ctrl+home");
        Title(neighbor, "competing");
        Conflict(() => client.Call("clipboard_read"));
        Conflict(() => Key(client, "shift+insert"));
        var state = client.Call("capabilities");
        Require((bool?)state["clipboardConflict"] == true && (long?)state["clipboardVersion"] == (long?)prior["version"],
            "clipboard version changed");
        string window = (string)client.Call("list_windows")["windows"]![0]!["window"]!;
        var editor = client.Call("inspect", new() { ["window"] = window })["elements"]!.AsArray()
            .Single(e => (string?)e?["automationId"] == "editor");
        Require(string.IsNullOrEmpty((string?)editor!["text"]), "neighbor text pasted");
        Key(client, "ctrl+f1");
        Title(client, "rich copy");
        Require((string?)client.Call("clipboard_read")["text"] == "复制Ａ" &&
            (bool?)client.Call("capabilities")["clipboardConflict"] == false, "conflict not recovered");
        Console.WriteLine("Occupied and competing clipboard owner both refused. Original version preserved, keys released.");
    }
}
