using System.Diagnostics;
using System.Text.Json.Nodes;

namespace MQVirtualDesktop;

static partial class VerifyTools
{
    static readonly string[] ChildStages = ["Creating", "unmatched", "hidden", "obscured"];
    static readonly string[] GeometryFields = ["width", "height", "x", "y"];

    internal static int Frames(TestRun run)
    {
        try
        {
            var clients = Enumerable.Range(0, 4).Select(_ => run.Start()).ToArray();
            var parent = clients[0].Channel;
            var guest = clients[1].Channel;
            var reference = (string)parent.Call("list_windows")["windows"]![0]!["window"]!;
            var edit = parent.Call("inspect", new() { ["window"] = reference })["elements"]!.AsArray()
                .Single(e => (string?)e?["automationId"] == "editor")!["bounds"]!;
            (int, int, int) Pixel() => VerificationImage.FirstPixel(Convert.FromBase64String((string)parent.Call("screenshot",
                new() { ["x"] = (int)edit["x"]! + 60, ["y"] = (int)edit["y"]! + 60, ["width"] = 1, ["height"] = 1 })["png"]!));
            var before = Pixel();
            Require(before != (25, 35, 52), "parent pixel already masked");
            guest.Call("key", new() { ["keys"] = "shift+f8" });
            if ((bool?)guest.Call("wait_window", new() { ["query"] = "MQVD Hosted child", ["timeout"] = 2000 })["matched"] != true)
            {
                var windows = guest.Call("list_windows")["windows"]!.AsArray();
                var stage = ChildStages
                    .FirstOrDefault(s => windows.Any(w => (string?)w?["title"] == "MQVD " + s + " child"));
                throw new InvalidOperationException("hosted child not visible " + (stage ?? "unknown") + " windows " + windows.Count);
            }
            var covered = Pixel();
            Require((bool?)guest.Call("wait_window", new() { ["query"] = "MQVD Child removed", ["timeout"] = 5000 })["matched"] == true,
                "hosted child still present");
            Require(covered == (25, 35, 52), "foreign child masking");
            Require(SpinWait.SpinUntil(() => Pixel() == before, 1800), "parent pixel not restored");
            Console.WriteLine("Foreign child in a task window masked and original pixel restored after removal");
            foreach (var (c, _, _) in clients) c.Call("key", new() { ["keys"] = "shift+f3" });
            JsonObject Read(string key, string? since, string format = "thumb") =>
                run.Admin("preview", new() { ["key"] = key, ["format"] = format, ["since"] = since });
            Thread.Sleep(450);
            var captured = clients.Select(area => Read(area.Key, null)).ToArray();
            Require(captured.All(frame => (string?)frame["kind"] == "full" && (int?)frame["width"] is > 0 and <= 384 &&
                (int?)frame["height"] is > 0 and <= 240 && (long?)frame["encodes"] == 1 &&
                (string?)frame["png"] is { Length: > 0 } && (string?)frame["frameId"] is { Length: 32 }), "initial thumbnails");
            var observations = new List<int>();
            for (int repeat = 0; repeat < 8; repeat++)
                for (int i = 0; i < clients.Length; i++)
                {
                    var frame = Read(clients[i].Key, (string?)captured[i]["frameId"]);
                    Require((long?)frame["encodes"] == 1 && !frame.ContainsKey("png") && (int?)frame["imageBytes"] == 0 &&
                        (string?)frame["kind"] == "unchanged" && (long?)frame["captured"] > (long?)captured[i]["captured"],
                        $"static thumbnail {i} {repeat} {frame["kind"]} {frame["encodes"]}");
                    observations.Add((int)frame["captureMs"]!);
                }
            observations.Sort();
            Console.WriteLine($"Static samples={observations.Count} imageBytes=0 additionalEncodes=0 " +
                $"medianMs={observations[15]} p95Ms={observations[30]} maxMs={observations.Last()}");
            // 操作最后一个已激活的窗口，单独测局部像素变化，避免同时改变整个窗框的激活样式。
            var (client, _, key) = clients[^1];
            client.Call("key", new() { ["keys"] = "space" });
            Thread.Sleep(350);
            var delta = Read(key, (string?)captured[^1]["frameId"]);
            Require((string?)delta["kind"] == "delta" && (long?)delta["encodes"] == 2, "missing delta " + delta["kind"]);
            var full = Read(key, (string?)captured[1]["frameId"]);
            var shared = Read(key, null);
            Require((string?)full["kind"] == "full" && (long?)full["encodes"] == 3 &&
                (long?)shared["encodes"] == 3 && (string?)full["png"] is { Length: > 0 } baselinePng &&
                (string?)shared["png"] == baselinePng, "full image recovery");
            var detail = Read(key, (string?)delta["frameId"], "detail");
            Require((string?)detail["kind"] == "full" && (int?)detail["width"] > (int?)full["width"], "different format");
            Console.WriteLine($"Delta={delta["imageBytes"]} full={full["imageBytes"]} sharedEncodes={shared["encodes"]} " +
                $"initialMs={string.Join(',', captured.Select(f => f["captureMs"]))}");
            using (var start = new Barrier(3))
            {
                // 两路有底图，另一路没有。使用独立管道向同一任务同时申请相同规格。
                var readers = Enumerable.Range(0, 3).Select(i => Task.Run(() =>
                {
                    using var observer = new AgentClient();
                    DesktopClient.Call(observer, new() { ["op"] = "ping" }, true);
                    if (!start.SignalAndWait(5000)) throw new TimeoutException();
                    return DesktopClient.Call(observer, new() { ["op"] = "preview", ["key"] = key,
                        ["format"] = "detail", ["since"] = i == 0 ? null : (string?)detail["frameId"] }, true);
                })).ToArray();
                var frames = Task.WhenAll(readers).GetAwaiter().GetResult();
                Require(frames.Select(f => (long?)f["capture"]).Distinct().Count() == 1 &&
                    frames.Select(f => (long?)f["captured"]).Distinct().Count() == 1 &&
                    frames.All(f => (string?)f["frameId"] == (string?)detail["frameId"]) &&
                    frames.Count(f => (bool?)f["shared"] == true) == 2 && frames[0].ContainsKey("png") &&
                    !frames.Skip(1).Any(f => f.ContainsKey("png")), "concurrent preview capture");
                Console.WriteLine("Three simultaneous observers shared one masked capture with independent baselines");
            }
            // 同一批静止窗口，交替测保留的 fitWindows 全帧协议和相同尺寸的 detail 协议。
            // 两边都包括建连与传输时间，初次索取基线不计入静止样本。
            var baselines = clients.Select(area => Read(area.Key, null, "detail")).ToArray();
            List<double> previousMs = [], currentMs = [];
            long pngBytes = 0;
            for (int pass = 0; pass < 8; pass++)
                for (int i = 0; i < clients.Length; i++)
                {
                    var basis = baselines[i];
                    var task = clients[i].Key;
                    void Full()
                    {
                        var now = Stopwatch.GetTimestamp();
                        var old = run.Admin("preview", new() { ["key"] = task, ["fitWindows"] = true });
                        previousMs.Add(Stopwatch.GetElapsedTime(now).TotalMilliseconds);
                        Require(GeometryFields.All(field => (int?)old[field] is int value && value == (int?)basis[field]) &&
                            (string?)old["png"] is { Length: > 0 }, "full preview geometry");
                        pngBytes += Convert.FromBase64String((string)old["png"]!).Length;
                    }
                    void Incremental()
                    {
                        var now = Stopwatch.GetTimestamp();
                        var frame = Read(task, (string?)basis["frameId"], "detail");
                        currentMs.Add(Stopwatch.GetElapsedTime(now).TotalMilliseconds);
                        Require((string?)frame["kind"] == "unchanged" && !frame.ContainsKey("png") &&
                            (long?)frame["encodes"] == (long?)basis["encodes"] && (int?)frame["imageBytes"] == 0,
                            "static detail was re-encoded");
                    }
                    if ((pass + i) % 2 == 0) { Full(); Incremental(); }
                    else { Incremental(); Full(); }
                }
            string Stats(List<double> values)
            {
                values.Sort();
                return $"median={((values[15] + values[16]) / 2):F1} p95={values[30]:F1} max={values[^1]:F1}";
            }
            Console.WriteLine($"Same-size static previews n=32 full PNGs=32 bytes={pngBytes} ms {Stats(previousMs)} " +
                $"detail PNGs=0 bytes=0 ms {Stats(currentMs)}");
            var window = (string)client.Call("list_windows")["windows"]![0]!["window"]!;
            JsonObject Button(int count) => client.Call("wait", new() { ["window"] = window, ["name"] = "Count " + count })
                ["elements"]!.AsArray().OfType<JsonObject>().Single(e => (string?)e["automationId"] == "counter")["bounds"]!.AsObject();
            var box = Button(1);
            int x = (int)box["x"]! + (int)box["width"]! / 2, y = (int)box["y"]! + (int)box["height"]! / 2;
            var crop = client.Call("screenshot", new()
                { ["x"] = x - 25, ["y"] = y - 15, ["width"] = 50, ["height"] = 30, ["zoom"] = 4, ["labels"] = true });
            Require((int?)crop["width"] == 200 && (int?)crop["height"] == 120 && crop["labels"] is JsonArray { Count: 1 },
                "zoom or labels");
            string source = (string)crop["observation"]!;
            Blocked(() => clients[0].Channel.Call("wait_stable", new() { ["observation"] = source }));
            Blocked(() => client.Call("wait_stable", new() { ["observation"] = source,
                ["x"] = x - 24, ["y"] = y - 15, ["width"] = 50, ["height"] = 30 }));
            var still = client.Call("wait_stable", new() { ["observation"] = source, ["timeout"] = 650 });
            Require((bool?)still["changed"] == false && (bool?)still["stable"] == false &&
                (string?)still["state"] == "unchanged", "unchanged zoomed baseline " + still);
            Blocked(() => client.Call("click", new() { ["x"] = x, ["y"] = y }));
            Blocked(() => clients[0].Channel.Call("click", new() { ["observation"] = source, ["label"] = 1 }));
            client.Call("click", new() { ["observation"] = source, ["label"] = 1 });
            Button(2);
            var changed = client.Call("wait_stable", new() { ["observation"] = source, ["timeout"] = 2500 });
            Require((bool?)changed["changed"] == true && (bool?)changed["stable"] == true &&
                (string?)changed["state"] == "changed_stable", "missed change from screenshot " + changed);
            Console.WriteLine("4x labeled pre-action baseline: unchanged, changed then stable, cross-task and shifted crop denied");
            Blocked(() => client.Call("click", new() { ["observation"] = source, ["label"] = 1 }));
            var zoomed = client.Call("screenshot", new()
                { ["x"] = x - 25, ["y"] = y - 15, ["width"] = 50, ["height"] = 30, ["zoom"] = 3 });
            var observed = (string)zoomed["observation"]!;
            client.Call("click", new() { ["observation"] = observed, ["space"] = "image", ["x"] = 75, ["y"] = 45 });
            Button(3);
            Blocked(() => client.Call("click", new() { ["observation"] = observed, ["space"] = "image", ["x"] = 150, ["y"] = 45 }));
            var picture = client.Call("inspect", new() { ["window"] = window, ["includeScreenshot"] = true, ["labels"] = true });
            Require(picture["screenshot"]?["labels"] is JsonArray { Count: > 0 }, "inspect labels");
            client.Call("key", new() { ["keys"] = "f9" });
            Thread.Sleep(250);
            Blocked(() => client.Call("click", new() { ["observation"] = observed, ["space"] = "image", ["x"] = 75, ["y"] = 45 }));
            Thread.Sleep(4600);
            Button(3);
            client.Call("window", new() { ["window"] = window, ["action"] = "set_bounds",
                ["x"] = 50, ["y"] = 50, ["width"] = 1000, ["height"] = 700 });
            Blocked(() => client.Call("click", new() { ["observation"] = observed, ["space"] = "image", ["x"] = 75, ["y"] = 45 }));
            Button(3);
            Console.WriteLine("4x labels, 3x image coordinates, cross-task, changed control, popup, crop boundary and moved window OK");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); throw; }
    }
}
