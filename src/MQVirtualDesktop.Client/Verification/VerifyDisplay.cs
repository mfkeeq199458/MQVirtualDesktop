using System.Diagnostics;
using System.Text.Json.Nodes;
using static MQVirtualDesktop.VerifyTools;

namespace MQVirtualDesktop;

/// <summary>实机验收仅在本进程新建的测试宿主中运行。仅接受自身已核对的任务和会话。</summary>
static class VerifyDisplay
{
    // 故障注入后的人工重接只传递给仍存活的原测试宿主。宿主独立核验原代理与任务表。
    public static int Reconnect(int hostPid, string launchId)
    {
        var original = Common.State.Read();
        if (!HostState.IsAlive(original) || (int?)original?["pid"] != hostPid || (bool?)original?["testing"] != true ||
            (string?)original?["launchId"] != launchId || (string?)original?["state"] is not ("disconnected" or "unknown"))
            throw new InvalidOperationException(L.Get("TestModeMismatch"));
        HostControl.Send(original!, "reconnect").GetAwaiter().GetResult();
        return 0;
    }

    public static int Adaptive()
    {
        using var run = new TestRun("--test-adaptive");
        void VerifySize(int count)
        {
            var state = run.Admin();
            Console.WriteLine($"tasks={count} {state["width"]} x {state["height"]} dpi={state["dpi"]}");
            Require((int?)state["width"] == (count < 2 ? 1920 : 3840) &&
                (int?)state["height"] == (count < 3 ? 1080 : 2160) &&
                (bool?)state["resizing"] == false && state["tasks"]!.AsArray().Count == count, "adaptive size");
        }
        VerifySize(0);
        var tasks = new List<(VerificationChannel Channel, int Pid, string Key)>();
        for (int i = 1; i <= 4; i++)
        {
            if (i == 2)
            {
                Require((bool?)run.Control("test_drop_scale")["armed"] == true, "arm timeout");
                try { run.Start(); throw new UnreachableException("missing final measurement accepted"); }
                catch (InvalidOperationException error)
                {
                    Console.WriteLine($"Injected timeout: {error.Message}");
                    Require(error.Message.Contains(L.Get("ScaleFailed").TrimEnd('。', '.')), "unexpected failure");
                }
                Require(SpinWait.SpinUntil(() => (bool?)run.Admin()["resizing"] == false, 7000), "timeout recovery");
                var recovered = run.Admin();
                Require((int?)recovered["width"] == 3840 && recovered["tasks"]!.AsArray().Count == 1, "no phantom task");
                Console.WriteLine("Dropped scale finish recovered, no phantom task.");
            }
            tasks.Add(run.Start());
            VerifySize(i);
            foreach (var task in tasks)
            {
                var window = task.Channel.Call("list_windows")["windows"]!.AsArray().Single()!;
                Require((int?)window["pid"] == task.Pid, "original task identity");
                if (task == tasks[^1]) task.Channel.Call("type", new() { ["text"] = $"MQ{i}" });
                var tree = task.Channel.Call("inspect", new() { ["window"] = (string?)window["window"] });
                Require(tree["elements"]!.AsArray().Any(e => (string?)e?["text"] == $"MQ{tasks.IndexOf(task) + 1}"), "original text");
            }
        }
        Console.WriteLine("All original PIDs and texts retained.");
        run.NextGroup();
        bool shrunk = SpinWait.SpinUntil(() => (int?)run.Admin()["width"] == 1920, 15000);
        Console.WriteLine($"Shrink confirmed: {shrunk}");
        Require(shrunk, "shrink");
        VerifySize(0);
        return 0;
    }

    public static int Run(TestRun run)
    {
        var started = run.Original;
        Console.WriteLine(started["timing"]);
        void Size(string preset, int capacity, bool initial = false)
        {
            if (!initial) run.Control("resize", preset);
            var target = Canvas.For(preset);
            long until = Environment.TickCount64 + 10000;
            JsonObject reply;
            do
            {
                Thread.Sleep(200);
                reply = run.Admin();
                if ((bool?)reply["resizing"] != true) break;
            } while (Environment.TickCount64 < until);
            Console.WriteLine($"{preset}: {reply["width"]} × {reply["height"]}, DPI={reply["dpi"]}, capacity={reply["capacity"]}");
            Require((bool?)reply["resizing"] == false && (int?)reply["width"] == target.Width &&
                (int?)reply["height"] == target.Height && (int?)reply["capacity"] == capacity, "display");
        }
        try
        {
            Size("single", 1, true);
            int Updates() => (int)run.Control("test_resize_state")["updates"]!;
            run.Control("test_reject", "quad");
            Size("single", 1, true);
            Require(Updates() == 0 && (int?)run.Snapshot()["height"] == Canvas.For("quad").Height, "rejected dimensions");
            run.Control("test_partial", "quad");
            Size("dual", 2, true);
            Require(Updates() == 1 && (int?)run.Snapshot()["height"] == Canvas.For("quad").Height, "partial dimensions");
            var sample = run.Start().Channel;
            var shot = sample.Call("screenshot");
            Require((int?)shot["width"] == Common.TileWidth && (int?)shot["height"] == Common.TileHeight,
                "measured tile screenshot");
            try { sample.Call("click", new() { ["x"] = Common.TileWidth, ["y"] = 10 }); throw new UnreachableException("invalid pixel"); }
            catch (InvalidOperationException ex) when (ex.Message.Contains(L.Format("Bounds", "x", Common.TileWidth - 1))) { }
            run.NextGroup();
            Console.WriteLine("Rejected and partial size simulated. Real capacity, tile and bounds checked.");
            run.Control("resize", "quad");
            run.Control("resize", "dual");
            run.Control("resize", "single");
            Require(SpinWait.SpinUntil(() => Updates() >= 2, 4000) && Updates() == 2, "rapid debounce");
            // 同一尺寸的前一个异步回调仍在等待。最后一个回读不确定时必须继续拒绝新任务。
            run.Control("test_unconfirmed", "single");
            Require(SpinWait.SpinUntil(() => (bool?)run.Control("test_resize_state")["active"] == false, 6000) &&
                (bool?)run.Admin()["resizing"] == true && Updates() == 3, "stale measurement");
            try { run.Admin("layout", new() { ["exclusive"] = true }); throw new UnreachableException("layout during resize"); }
            catch (InvalidOperationException ex) when (ex.Message == L.Get("LayoutBusy")) { }
            run.Control("measure");
            Size("single", 1, true);
            Require(Updates() == 3, "remeasure issued another resize");
            Console.WriteLine("Coalescing, same-size revision, unconfirmed result and read-only remeasure OK");
            Size("dual", 2);
            Size("quad", 4);
            var (channel, pid, key) = run.Start();
            var old = channel.Call("list_windows")["windows"]![0]!;
            var token = "保留未保存内容" + Guid.NewGuid().ToString("N");
            channel.Call("type", new() { ["text"] = token });
            channel.Call("wait", new() { ["window"] = (string?)old["window"], ["text"] = token });
            try { run.Control("resize", "single"); throw new UnreachableException("resize while occupied"); }
            catch (InvalidOperationException ex) when (ex.Message == L.Get("LayoutBusy")) { }
            run.Control("disconnect");
            run.WaitForState("disconnected", 10000);
            Thread.Sleep(1800);
            run.Control("reconnect");
            var after = run.WaitForState("logged-in", 95000);
            var status = run.Admin();
            Require((int?)after["connection"] == (int)started["connection"]! + 1 &&
                (int?)status["connection"] == (int?)after["connection"] && (bool?)status["resizing"] == false &&
                status["tasks"] is JsonArray { Count: 1 } && (string?)status["tasks"]![0]!["key"] == key &&
                (bool?)status["tasks"]![0]!["paused"] == true && (bool?)status["inputReleased"] == true, "reconnect identity");
            run.Admin("resume", new() { ["key"] = key });
            var item = channel.Call("list_windows")["windows"]![0]!;
            Require((int?)item["pid"] == pid && (string?)item["window"] != (string?)old["window"], "window binding");
            var obs = channel.Call("inspect", new() { ["window"] = (string?)item["window"] });
            Require(obs["elements"]!.AsArray().Any(e => (string?)e?["text"] == token), "unsaved marker");
            Console.WriteLine($"Reconnected after {after["timing"]!["reconnect"]} ms. Same process, task and unsaved text.");
        }
        catch (Exception error) when (!run.KeepForReview)
        {
            // 故障可能让尺寸回读停在未确认状态。只在原会话补测，失联或复测失败保留现场。
            try
            {
                if ((string?)run.Snapshot()["state"] != "logged-in")
                    throw new InvalidOperationException(L.Get("RetainSession"));
                if (!SpinWait.SpinUntil(() => (bool?)run.Admin()["resizing"] == false, 5000))
                {
                    run.Control("measure");
                    Require(SpinWait.SpinUntil(() => (bool?)run.Admin()["resizing"] == false, 5000), "unable to remeasure");
                }
            }
            catch (Exception cleanup)
            {
                run.KeepForReview = true;
                throw new AggregateException(error, cleanup);
            }
            throw;
        }
        return 0;
    }
}
