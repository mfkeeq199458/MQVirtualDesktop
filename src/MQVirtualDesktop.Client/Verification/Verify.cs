using System.Diagnostics;
using System.Text.Json.Nodes;

namespace MQVirtualDesktop;

static class Verify
{
    static void Check(bool good, string reason)
    {
        if (!good) throw new InvalidOperationException(reason);
    }

    static JsonObject Call(AgentClient c, string op, JsonObject? q = null)
    {
        q ??= new();
        if (op == "close") q["ticket"] = (string?)Call(c, "review_close", new() { ["key"] = (string?)q["key"] })["ticket"];
        q["op"] = op;
        TestRun.ReadVersion(c, q);
        return DesktopClient.Call(c, q, true);
    }

    // 失败现场只读取代理复核过的作业清单，不发出关闭或注销请求。
    public static int Audit(string launch)
    {
        var info = Common.State.Read();
        Check(Guid.TryParseExact(launch, "N", out _) && HostState.IsAlive(info) && (bool?)info!["testing"] == true &&
            (string?)info!["launchId"] == launch, L.Get("TestModeMismatch"));
        using var admin = new AgentClient();
        var ping = Call(admin, "ping");
        Check((string?)ping["launchId"] == launch && (int?)ping["session"] == (int?)info!["childSession"], L.Get("TestModeMismatch"));
        foreach (var task in ping["tasks"]!.AsArray().OfType<JsonObject>())
        {
            var list = Call(admin, "review_close", new() { ["key"] = (string?)task["key"] });
            list.Remove("ticket");
            list["key"] = (string?)task["key"];
            list["desktop"] = (string?)task["desktop"];
            list["detached"] = (bool?)task["detached"];
            list["manual"] = (bool?)task["manual"];
            list["busy"] = (bool?)task["busy"];
            Console.WriteLine(list.ToJsonString());
        }
        return 0;
    }

    // 仅结束指定测试宿主的自有窗口，注销前仍由代理检查其他可见应用。
    public static int Finish(int pid, IReadOnlySet<int> launched, bool signOut = true)
    {
        using var host = Process.GetProcessById(pid);
        var st = Common.State.Read();
        Check(HostState.IsAlive(st) && (int?)st!["pid"] == pid && (bool?)st!["testing"] == true, L.Get("TestModeMismatch"));
        using var admin = new AgentClient((string?)st!["launchId"], (int)st["connection"]!);
        // app-server 退出后管道可能稍晚断开。仍有连接、执行或人工接管时绝不自动结束。
        JsonObject[] tasks = [];
        string? active = null;
        Check(SpinWait.SpinUntil(() =>
        {
            var report = Call(admin, "ping");
            active = (string?)report["activeKey"];
            tasks = report["tasks"]!.AsArray().OfType<JsonObject>().ToArray();
            return tasks.All(t => (bool?)t["detached"] == true && (bool?)t["manual"] == false && (bool?)t["busy"] == false);
        }, 5000), L.Get("TestOccupied"));
        // 校验完整列表后才关闭第一个任务。即使是已断线的测试窗口也不能由其他测试代为清理。
        bool Known(string? values, bool allowEmpty) =>
            values == "" ? allowEmpty : values != null && values.Split(',').All(value =>
                int.TryParse(value, out int id) && id > 0 && launched.Contains(id));
        Check(tasks.All(t => Known((string?)t["pids"], false) && Known((string?)t["windowPids"], true)), L.Get("TestUnowned"));
        // 先关闭当前桌面，避免其瞬时工具窗影响对其他工作区的空闲核验。
        foreach (var t in tasks.OrderByDescending(task => (string?)task["key"] == active))
            Call(admin, "close", new() { ["key"] = (string?)t["key"], ["detachedOnly"] = true });
        Thread.Sleep(800);
        var closed = Call(admin, "ping");
        Check(closed["tasks"] is JsonArray { Count: 0 } && closed["layers"] is JsonArray { Count: 0 } &&
            (bool?)closed["inputReleased"] == true && closed["activeKey"] == null, L.Get("TestOccupied"));
        if ((int?)closed["pendingDesktops"] is > 0)
        {
            var retry = Call(admin, "review_desktops");
            Console.WriteLine($"All test jobs ended. Unverified desktops retained: {retry["pendingDesktops"]}");
        }
        if (!signOut) return 0;
        SignOut(host, st!, admin);
        return 0;
    }

    // 默认拒绝即失败。显式启用等待只增加观察时间，不创建例外、不代替用户处理外窗、不再次提交注销。
    static void SignOut(Process host, JsonObject original, AgentClient admin)
    {
        bool wait = Environment.GetEnvironmentVariable("MQVD_TEST_WAIT_SIGNOUT") == "1";
        var expected = new JsonObject { ["hostPid"] = host.Id, ["expectedSession"] = (int)original["childSession"]! };
        // verify-end 通过 PID 取得宿主。必须在注销前持有原进程句柄，退出后才可核实退出码。
        _ = host.SafeHandle;
        Check(!host.HasExited && host.StartTime.ToUniversalTime().Ticks == (long?)original["started"] &&
            (bool?)original["testing"] == true && (int?)original["agentPid"] == admin.ServerPid &&
            (long?)original["agentStarted"] == admin.ServerStarted, L.Get("TestModeMismatch"));
        bool separate = false;
        try { Call(admin, "logoff", expected); }
        catch (InvalidOperationException ex) when (wait && ex.Message.StartsWith(L.Get("NotIdle"), StringComparison.Ordinal))
        {
            var after = Call(admin, "ping");
            Check((string?)after["shutdown"] == "cancelled" && (string?)after["launchId"] == (string?)original["launchId"] &&
                (int?)after["session"] == (int?)original["childSession"] && (bool?)after["available"] == true &&
                after["tasks"] is JsonArray { Count: 0 } && after["layers"] is JsonArray { Count: 0 } &&
                (bool?)after["inputReleased"] == true && (bool?)after["ctrlDragging"] == false &&
                after["activeKey"] == null, L.Get("TestOccupied"));
            Console.WriteLine(ex.Message);
            Console.WriteLine($"Protected sign-out blocked. Awaiting separate review: {original["launchId"]}");
            separate = true;
        }
        Check(host.WaitForExit(separate ? 120000 : 30000) && host.ExitCode == 0 &&
            SpinWait.SpinUntil(() => Common.NoChild() && !Common.SeatReserved(), 10000) &&
            TestSamples.Ended(original, Common.State.Read()), L.Get("CheckSession"));
        Console.WriteLine(separate ? "Original test session ended after separate review." : "Protected sign-out verified.");
    }

    public static int Run()
    {
        using var host = TestRun.StartHost();
        var until = Environment.TickCount64 + 105000;
        JsonObject? st;
        do
        {
            Thread.Sleep(300);
            st = Common.State.Read();
            if (host.HasExited) throw new InvalidOperationException(L.Get("TestHostExit") + host.ExitCode + " " + st?["detail"]);
            Check(Environment.TickCount64 < until, L.Get("HostTimeout"));
        } while ((int?)st?["pid"] != host.Id || (string?)st?["state"] != "logged-in");
        Check((bool?)st["testing"] == true, L.Get("TestModeMismatch"));
        Console.WriteLine(L.Format("SessionInfo", st["parentSession"], st["childSession"], host.Id));
        using var admin = new AgentClient();
        Check(Call(admin, "ping")["layers"]!.AsArray().Count == 0, L.Get("TestOccupied"));
        var clients = new List<VerificationChannel>();
        var ids = new int[4];
        var windows = new string[4];
        try
        {
            for (int i = 0; i < 4; ++i)
            {
                clients.Add(new VerificationChannel());
                var r = clients[i].Call("launch", new() { ["command"] = "fixture" });
                ids[i] = (int)r["pid"]!;
                using var proc = Process.GetProcessById(ids[i]);
                Check(proc.SessionId == (int)st["childSession"]!, L.Get("TestSessionMismatch"));
                for (int n = 0; n < 25; n++)
                {
                    Thread.Sleep(160);
                    var item = clients[i].Call("list_windows")["windows"]!.AsArray().FirstOrDefault(w =>
                        (int?)w?["pid"] == ids[i] && (string?)w?["title"] == L.Get("FixtureTitle"));
                    if (item == null) continue;
                    windows[i] = (string)item["window"]!;
                    break;
                }
                Check(windows[i] != null, L.Format("MissingFixture", i + 1, r));
                Console.WriteLine(L.Format("AreaPid", i + 1, ids[i]));
            }
            Check(ids.Distinct().Count() == 4, L.Get("DuplicateProcess"));
            try
            {
                Call(admin, "layout", new() { ["exclusive"] = true });
                throw new InvalidOperationException(L.Get("LayoutUnexpected"));
            }
            catch (InvalidOperationException e) when (e.Message.Contains(L.Get("LayoutBusy"))) { }
            void Denied(VerificationChannel c, string operation, JsonObject q, string expectedError)
            {
                try { c.Call(operation, q); }
                catch (InvalidOperationException e) when (e.Message.Contains(expectedError, StringComparison.Ordinal)) { return; }
                throw new InvalidOperationException(L.Get("NotBlocked") + operation);
            }
            var old = clients[0].Call("wait", new() { ["window"] = windows[0], ["role"] = "Edit", ["state"] = "enabled" });
            var oldId = old["elements"]!.AsArray().First(n => (string?)n!["role"] == "Edit")!["element"]!.GetValue<string>();
            Denied(clients[1], "element", new() { ["element"] = oldId, ["action"] = "focus" }, L.Get("UnknownSnapshot").TrimEnd('。'));
            clients[0].Call("element", new() { ["element"] = oldId, ["action"] = "focus" });
            Denied(clients[0], "element", new() { ["element"] = oldId, ["action"] = "focus" }, L.Get("UnknownSnapshot").TrimEnd('。'));
            Denied(clients[0], "click", new() { ["x"] = 1440, ["y"] = 0 }, L.Format("Bounds", "x", 1439));
            var taskList = Call(admin, "ping")["tasks"]!.AsArray();
            string firstKey = (string)taskList.First(t => (int?)t!["slot"] == 1)!["key"]!;
            string secondKey = (string)taskList.First(t => (int?)t!["slot"] == 2)!["key"]!;
            // 先确认输入权和排队位置，再暂停等待者，不依靠猜测时延。
            var editBounds = old["elements"]!.AsArray().First(n => (string?)n!["role"] == "Edit")!["bounds"]!;
            int x = (int)editBounds["x"]! + 60, y = (int)editBounds["y"]! + 60;
            var path = new JsonArray(Enumerable.Range(0, 14).Select(i => (JsonNode)new JsonArray(x + i % 2 * 40, y)).ToArray());
            var dragging = Task.Run(() => clients[0].Call("drag", new() { ["path"] = path }));
            Check(SpinWait.SpinUntil(() => (int?)TestRun.TaskOf(Call(admin, "ping"), firstKey)["holdMs"] > 0, 3000), "drag lease");
            var queued = Task.Run(() => Denied(clients[1], "type", new() { ["text"] = "排队后暂停" }, L.Get("TaskStopped").TrimEnd('。')));
            Check(SpinWait.SpinUntil(() => (int?)TestRun.TaskOf(Call(admin, "ping"), secondKey)["queue"] > 0, 3000), "input queue");
            Call(admin, "pause", new() { ["key"] = secondKey });
            Task.WaitAll(dragging, queued);
            var released = Call(admin, "ping");
            Check((bool?)released["inputReleased"] == true && (int?)TestRun.TaskOf(released, secondKey)["queue"] == 0, "input release");
            Call(admin, "resume", new() { ["key"] = secondKey });
            Denied(clients[1], "type", new() { ["text"] = "未列窗" }, "list_windows");
            windows[1] = (string)clients[1].Call("list_windows")["windows"]![0]!["window"]!;
            Denied(clients[1], "type", new() { ["text"] = "未观察" }, "inspect");
            var afterPause = clients[1].Call("inspect", new() { ["window"] = windows[1] });
            Check(string.IsNullOrEmpty((string?)afterPause["elements"]!.AsArray().OfType<JsonObject>().First(e => (string?)e["role"] == "Edit")["text"]),
                "paused input reached the editor");
            Console.WriteLine(L.Get("QueueChecked"));
            try
            {
                Call(admin, "logoff", new() { ["hostPid"] = -1, ["expectedSession"] = -1 });
                throw new InvalidOperationException(L.Get("LogoffUnexpected"));
            }
            catch (InvalidOperationException e) when (e.Message.Contains(L.Get("TasksRemain"))) { }
            Console.WriteLine(L.Get("GuardsPassed"));
            Parallel.For(0, 4, i =>
            {
                var c = clients[i];
                string window = windows[i];
                Denied(c, "inspect", new() { ["window"] = windows[(i + 1) % 4] }, L.Get("UnknownWindow").TrimEnd('。'));
                JsonObject Editor(string? expected = null)
                {
                    var result = c.Call(expected == null ? "inspect" : "wait",
                        expected == null ? new() { ["window"] = window } : new() { ["window"] = window, ["text"] = expected, ["timeout"] = 5000 });
                    return result["elements"]!.AsArray().OfType<JsonObject>().FirstOrDefault(n => (string?)n["role"] == "Edit")
                        ?? throw new InvalidOperationException(L.Get("NoEditor") + result);
                }
                var edit = Editor();
                string expected = "";
                for (int j = 1; j <= 12; ++j)
                {
                    string text = $"区域{i + 1}第{j}轮";
                    expected += text;
                    if (j == 1)
                        c.Call("element", new() { ["element"] = (string)edit["element"]!, ["action"] = "set_value", ["value"] = text });
                    else
                    {
                        c.Call("key", new() { ["keys"] = "ctrl+end" });
                        c.Call("type", new() { ["text"] = text });
                    }
                    edit = Editor(expected);
                    Check((string?)edit["text"] == expected, L.Format("Mismatch", i + 1, j));
                    c.Call("clipboard_write", new() { ["text"] = text });
                    Check((string?)c.Call("clipboard_read")["text"] == text, L.Get("ClipboardMismatch"));
                    var png = Convert.FromBase64String((string)c.Call("screenshot")["png"]!);
                    Check(VerificationImage.Size(png) == (Common.TileWidth, Common.TileHeight), L.Get("ImageBounds"));
                    Console.WriteLine(L.Format("Passed", i + 1, j));
                }
            });
            clients[1].Call("key", new() { ["keys"] = "f8" });
            Thread.Sleep(300);
            try
            {
                Denied(clients[1], "list_windows", new(), L.Get("OutsideArea").TrimEnd('。'));
                Denied(clients[1], "screenshot", new(), L.Get("ObserveFirst").TrimEnd('。'));
                var first = clients[0].Call("list_windows")["windows"]!.AsArray();
                Check(first.Count != 0 && first.All(w => (int)w!["pid"]! == ids[0]), L.Get("OutsideArea"));
            }
            finally
            {
                Thread.Sleep(2000);
            }
            clients[1].Call("list_windows");
            // 上一次列窗时起点仍被跨任务弹窗遮挡。撤除遮挡不使旧坐标自动获得输入许可。
            Denied(clients[0], "mouse_move", new() { ["x"] = x, ["y"] = y, ["input"] = "real" },
                L.Get("OldFrame").TrimEnd('。'));
            clients[0].Call("screenshot");
            Console.WriteLine(L.Get("PopupChecked"));
            clients[3].Dispose();
            clients.RemoveAt(3);
            CheckInterruptedInput(admin, clients[0], firstKey, x, y);
            foreach (var c in clients) c.Dispose();
            clients.Clear();
            Call(admin, "layout", new() { ["exclusive"] = true });
            using (var single = new VerificationChannel())
            {
                single.Call("launch", new() { ["command"] = "fixture" });
                var state = Call(admin, "ping");
                string key = (string)state["layers"]![0]!;
                Call(admin, "pause", new() { ["key"] = key });
                try
                {
                    Denied(single, "type", new() { ["text"] = "暂停" }, L.Get("TaskStopped"));
                    var preview = Call(admin, "preview", new() { ["key"] = key });
                    Check((int)preview["width"]! == (int)state["width"]! && (int)preview["height"]! > 900, L.Get("ExclusiveBounds"));
                }
                finally { Call(admin, "resume", new() { ["key"] = key }); }
                var item = single.Call("list_windows")["windows"]!.AsArray().First(w => (string?)w?["title"] == L.Get("FixtureTitle"));
                single.Call("inspect", new() { ["window"] = (string)item!["window"]! });
                single.Call("type", new() { ["text"] = "独占恢复" });
                single.Call("wait", new() { ["window"] = (string)item!["window"]!, ["text"] = "独占恢复" });
                var stable = single.Call("wait_stable", new() { ["timeout"] = 3500 });
                Check((bool?)stable["stable"] == true && (int?)stable["samples"] >= 3, L.Get("WaitStable"));
                var help = single.Call("ask_user", new() { ["message"] = "fixture" });
                Check((bool?)help["paused"] == true && (string?)help["requestState"] == "pending", L.Get("NeedsHelp"));
                var receipt = (string)help["requestId"]!;
                using (var human = new AgentClient())
                {
                    var grant = Call(human, "takeover", new() { ["key"] = key, ["requestId"] = receipt });
                    Denied(single, "type", new() { ["text"] = "自动" }, L.Get("TaskStopped"));
                    try
                    {
                        Call(admin, "resume", new() { ["key"] = key });
                        throw new InvalidOperationException(L.Get("NotBlocked") + "resume");
                    }
                    catch (InvalidOperationException e) when (e.Message == L.Get("Busy")) { }
                    Call(human, "manual_input", new() { ["key"] = key, ["version"] = (int)grant["version"]!, ["input"] = new JsonObject
                        { ["op"] = "type", ["text"] = "人工" } });
                }
                Check(SpinWait.SpinUntil(() => (bool?)Call(admin, "ping")["tasks"]![0]!["manual"] == false, 3000), L.Get("Busy"));
                Denied(single, "type", new() { ["text"] = "自动" }, L.Get("TaskStopped"));
                Call(admin, "resume", new() { ["key"] = key, ["requestId"] = receipt });
                Check((string?)single.Call("capabilities")["requestState"] == "handled", "help not handled");
                Denied(single, "type", new() { ["text"] = "未观察" }, "list_windows");
                var restored = single.Call("list_windows")["windows"]![0]!;
                single.Call("wait", new() { ["window"] = (string)restored["window"]!, ["text"] = "独占恢复人工" });
                Denied(single, "type", new() { ["text"] = "未观察" }, "inspect");
                var observed = single.Call("inspect", new() { ["window"] = (string)restored["window"]! });
                var bounds = observed["elements"]!.AsArray().First(n => n?["name"]?.ToString() == "Count 0")!["bounds"]!;
                var click = single.Call("click", new() { ["input"] = "message",
                    ["x"] = (int)bounds["x"]! + 20, ["y"] = (int)bounds["y"]! + 15 });
                Check((string?)click["route"] == "message", L.Get("MessageUnknown"));
                single.Call("wait", new() { ["window"] = (string)restored["window"]!, ["name"] = "Count 1" });
                // 消息已到达且目标长时间没有返回，auto 不得再补发真实鼠标点击。
                single.Call("key", new() { ["keys"] = "f6" });
                Denied(single, "click", new() { ["input"] = "auto",
                    ["x"] = (int)bounds["x"]! + 20, ["y"] = (int)bounds["y"]! + 15 }, L.Get("MessageUnknown").TrimEnd('。'));
                Thread.Sleep(1200);
                single.Call("wait", new() { ["window"] = (string)restored["window"]!, ["name"] = "Count 2" });
                Console.WriteLine(L.Get("HumanPassed"));
                CheckControls(single, (string)restored["window"]!);
                single.Call("key", new() { ["keys"] = "f5" });
                Check(SpinWait.SpinUntil(() => single.Call("list_windows")["windows"]!.AsArray()
                    .Any(w => (string?)w?["title"] == "MQVirtualDesktop Untitled Guard"), 3000), "untitled sign-out guard");
                Console.WriteLine(L.Get("UntitledChecked"));
                Call(admin, "close", new() { ["key"] = key });
                using var replacement = new VerificationChannel();
                replacement.Call("launch", new() { ["command"] = "fixture" });
                Denied(single, "type", new() { ["text"] = "旧连接" }, L.Get("TaskStopped"));
            }
            Call(admin, "layout", new() { ["exclusive"] = false });
            Check((int?)Call(admin, "ping")["session"] == (int?)st["childSession"], L.Get("SessionChanged"));
            Console.WriteLine(L.Get("LayoutPassed"));

            // 测试程序以第二实例模式无窗口退出。断线后只有确认作业为空才能重新启动。
            string emptyOwner = Guid.NewGuid().ToString("N");
            using (var first = new AgentClient())
                Call(first, "fixture", new() { ["owner"] = emptyOwner, ["second"] = true });
            Check(SpinWait.SpinUntil(() => Call(admin, "ping")["tasks"]!.AsArray() is { Count: 1 } tasks &&
                (bool?)tasks[0]!["detached"] == true, 3000), L.Get("TestOccupied"));
            using var retry = new AgentClient();
            var list = Call(retry, "list_windows", new() { ["owner"] = emptyOwner });
            try
            {
                Check((string?)list["required"] == "launch" && list["windows"]!.AsArray().Count == 0, L.Get("LaunchFirst"));
                try { Call(retry, "type", new() { ["owner"] = emptyOwner, ["text"] = "禁止提交" }); throw new UnreachableException("empty job accepted input"); }
                catch (InvalidOperationException e) when (e.Message == L.Get("LaunchFirst")) { }
                var started = Call(retry, "fixture", new() { ["owner"] = emptyOwner });
                try { Call(retry, "type", new() { ["owner"] = emptyOwner, ["text"] = "禁止提交" }); throw new UnreachableException("relaunch accepted input"); }
                catch (InvalidOperationException e) when (e.Message == L.Get("ObserveFirst")) { }
                list = Call(retry, "list_windows", new() { ["owner"] = emptyOwner });
                Check((string?)list["required"] == "inspect", L.Get("InspectFirst"));
                var current = list["windows"]!.AsArray().Single(w => (int?)w!["pid"] == (int?)started["pid"])!;
                var check = Call(retry, "inspect", new() { ["owner"] = emptyOwner, ["window"] = (string?)current["window"] });
                Check(check["elements"]!.AsArray().Count != 0, L.Get("ControlUnavailable"));
                Console.WriteLine(L.Get("EmptyRecoveryChecked"));

                // 首个字符后测试窗主动切换焦点，剩余文本不能进入另一个输入框。
                Call(retry, "key", new() { ["owner"] = emptyOwner, ["keys"] = "f4" });
                Call(retry, "wait", new() { ["owner"] = emptyOwner, ["window"] = (string?)current["window"], ["automationId"] = "alternate" });
                try
                {
                    Call(retry, "type", new() { ["owner"] = emptyOwner, ["text"] = "原目标后续不得写入" });
                    throw new InvalidOperationException("focus change not detected");
                }
                catch (InvalidOperationException ex) when (ex.Message.Contains(L.Get("FocusLost"))) { }
                check = Call(retry, "inspect", new() { ["owner"] = emptyOwner, ["window"] = (string?)current["window"] });
                var alternate = check["elements"]!.AsArray().Single(e => (string?)e!["automationId"] == "alternate")!;
                Check((bool?)alternate["focused"] == true && string.IsNullOrEmpty((string?)alternate["text"]), L.Get("FocusLost"));
                Console.WriteLine(L.Get("FocusChangeChecked"));
            }
            finally { Call(retry, "release", new() { ["owner"] = emptyOwner }); }
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            throw;
        }
        finally
        {
            foreach (var c in clients) c.Dispose();
            Thread.Sleep(700);
            var ping = Call(admin, "ping");
            Check(ping["layers"]!.AsArray().Count == 0 && (int?)ping["session"] == (int?)st["childSession"] &&
                !host.HasExited && (int?)Common.State.Read()?["pid"] == host.Id, L.Get("RetainSession"));
            Console.WriteLine(L.Get("Empty"));
            SignOut(host, st, admin);
            Console.WriteLine(L.Get("TestEnded"));
        }
        return 0;
    }

    // 关闭本测试自己的排队管道，同时打断另一任务的 Ctrl 拖动。复用原测试标识检查实际文本。
    static void CheckInterruptedInput(AgentClient admin, VerificationChannel holder, string key, int x, int y)
    {
        using var pending = new AgentClient();
        string owner = Guid.NewGuid().ToString("N");
        int pid = (int)Call(pending, "fixture", new() { ["owner"] = owner })["pid"]!;
        JsonObject WaitingTask() => Call(admin, "ping")["tasks"]!.AsArray().OfType<JsonObject>()
            .Single(t => (string?)t["pids"] == pid.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var victimKey = (string)WaitingTask()["key"]!;
        try
        {
            var path = new JsonArray(Enumerable.Range(0, 22).Select(i => (JsonNode)new JsonArray(x + i % 2 * 160, y)).ToArray());
            var drag = Task.Run(() =>
            {
                try { holder.Call("drag", new() { ["path"] = path, ["modifiers"] = "ctrl" }); }
                catch (InvalidOperationException e) when (e.Message.Contains(L.Get("TaskStopped").TrimEnd('。'))) { return true; }
                return false;
            });
            try
            {
                Check(SpinWait.SpinUntil(() => (bool?)Call(admin, "ping")["ctrlDragging"] == true, 3000), "Ctrl drag");
                var queued = Task.Run(() =>
                {
                    try { Call(pending, "type", new() { ["owner"] = owner, ["text"] = "断线后不得写入" }); }
                    catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException) { return true; }
                    return false;
                });
                Check(SpinWait.SpinUntil(() => (int?)WaitingTask()["queue"] > 0, 2000), "disconnect queue");
                pending.Dispose();
                Check(queued.GetAwaiter().GetResult() && SpinWait.SpinUntil(() => (bool?)WaitingTask()["detached"] == true, 2000),
                    "queued client still connected");
                Check((bool?)Call(admin, "ping")["ctrlDragging"] == true, "drag finished before pause");
            }
            finally
            {
                Call(admin, "pause", new() { ["key"] = key });
                Check(drag.GetAwaiter().GetResult() && (bool?)Call(admin, "ping")["inputReleased"] == true, "interrupted drag");
            }
            using var resumed = new AgentClient();
            var window = Call(resumed, "list_windows", new() { ["owner"] = owner })["windows"]!.AsArray()
                .OfType<JsonObject>().Single(w => (int?)w["pid"] == pid);
            var elements = Call(resumed, "inspect", new() { ["owner"] = owner, ["window"] = (string?)window["window"] })["elements"]!;
            Check(string.IsNullOrEmpty((string?)elements.AsArray().OfType<JsonObject>().First(e => (string?)e["role"] == "Edit")["text"]),
                "disconnected input reached the editor");
            Console.WriteLine(L.Get("InterruptedInputChecked"));
        }
        finally
        {
            pending.Dispose();
            Check(SpinWait.SpinUntil(() => (bool?)WaitingTask()["detached"] == true, 3000), L.Get("TestOccupied"));
            Call(admin, "close", new() { ["key"] = victimKey, ["detachedOnly"] = true });
        }
    }

    static void CheckControls(VerificationChannel client, string window)
    {
        client.Call("key", new() { ["keys"] = "f7" });
        string longName = new('名', 501), longId = new('i', 257);
        var full = client.Call("wait", new()
        {
            ["window"] = window, ["name"] = longName, ["automationId"] = longId, ["timeout"] = 5000
        });
        var clipped = full["elements"]!.AsArray().OfType<JsonObject>().Single(e => (string?)e["name"] == longName[..500]);
        Check((string?)clipped["automationId"] == longId[..256] && (bool?)clipped["identityTruncated"] == true &&
            !clipped.ContainsKey("nameExact") && !clipped.ContainsKey("automationIdExact") &&
            clipped["actions"] is JsonArray { Count: 0 }, "clipped identity");
        try
        {
            client.Call("wait", new() { ["window"] = window, ["name"] = longName[..500], ["timeout"] = 0 });
            throw new InvalidOperationException("matched a clipped prefix");
        }
        catch (InvalidOperationException e) when (e.Message.Contains(L.Get("WaitFailed"))) { }

        JsonObject Read(string action)
        {
            var r = client.Call("wait", new() { ["window"] = window, ["automationId"] = "items", ["timeout"] = 5000 });
            Check(!r.ToJsonString().Contains("MQVD-private-fixture") && !r.ToJsonString().Contains("protectedBox"), "protected control");
            return r["elements"]!.AsArray().OfType<JsonObject>().FirstOrDefault(e =>
                (string?)e["role"] == (action == "set_range" ? "ScrollBar" : "List") &&
                e["actions"]!.AsArray().Any(a => (string?)a == action)) ?? throw new InvalidOperationException("Missing " + action);
        }
        var scale = Read("set_range");
        Check((double)scale["range"]!["value"]! == 0, "initial range");
        try
        {
            client.Call("element", new() { ["element"] = (string?)scale["element"], ["action"] = "set_range", ["number"] = -1 });
            throw new InvalidOperationException("Accepted out-of-range value");
        }
        catch (InvalidOperationException e) when (e.Message.Contains(L.Get("ControlUnavailable").TrimEnd('。'))) { }
        scale = Read("set_range");
        Check((double)scale["range"]!["value"]! == 0, "invalid value changed range");
        client.Call("element", new() { ["element"] = (string?)scale["element"], ["action"] = "set_range", ["number"] = 7 });
        Check((double)Read("set_range")["range"]!["value"]! == 7, "set_range");
        var list = Read("scroll");
        double before = (double)list["scroll"]!["verticalPercent"]!;
        client.Call("element", new() { ["element"] = (string?)list["element"], ["action"] = "scroll",
            ["direction"] = "down", ["amount"] = "large" });
        var after = client.Call("inspect", new() { ["window"] = window });
        Check(after["elements"]!.AsArray().OfType<JsonObject>().Any(e => (string?)e["automationId"] == "items" &&
            (double?)e["scroll"]?["verticalPercent"] > before),
            "control scroll");
        Console.WriteLine(L.Get("ControlsChecked"));
    }
}
