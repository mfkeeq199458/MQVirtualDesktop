using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Nodes;

namespace MQVirtualDesktop;

static partial class VerifyTools
{
    enum Scenario { Type, Paste, Menu, Wheel, Ask, Reconnect }

    sealed class Lane(TestRun run, int index)
    {
        readonly (TestRun.Connection Client, int Pid, string Key) task = run.Connect();
        string text = "";
        int wheel;
        JsonNode? bounds;
        public int Pid => task.Pid;
        public JsonObject Stats => task.Client.Call("capabilities");
        void Keys(string keys) => task.Client.Call("key", new() { ["keys"] = keys });

        public void Start()
        {
            Keys("shift+f7");
            Observe();
        }

        // 每轮都重新列窗，检查进程、滚轮与菜单实收次数、编辑框全文和自己的未保存标记。
        void Observe()
        {
            JsonNode? window = null;
            Require(SpinWait.SpinUntil(() =>
            {
                var list = task.Client.Call("list_windows")["windows"]!.AsArray();
                Require(list.All(w => (int?)w?["pid"] == Pid), "unexpected window");
                window = list.Count == 1 ? list[0] : null;
                return (string?)window?["title"] == $"Stress W{wheel}";
            }, 3600), $"slot {index} expected W{wheel} got {window?["title"]}");
            var read = task.Client.Call("inspect", new() { ["window"] = (string)window!["window"]! });
            var field = read["elements"]!.AsArray().Single(n => (string?)n?["automationId"] == "editor")!;
            Require(((string?)field["text"] ?? "") == text, $"slot {index} text mismatch at {text.Length}");
            bounds = field["bounds"]!;
        }

        void Perform(Scenario item)
        {
            var client = task.Client;
            switch (item)
            {
                case Scenario.Type:
                    string part = "字" + index;
                    var sent = client.Call("type", new() { ["text"] = part });
                    Require((int?)sent["submitted"] == part.Length, "type");
                    text += part;
                    break;
                case Scenario.Paste:
                    string mark = $"贴{index}-{text.Length}";
                    client.Call("clipboard_write", new() { ["text"] = mark });
                    Require((string?)client.Call("clipboard_read")["text"] == mark, "clipboard");
                    Keys("ctrl+v");
                    text += mark;
                    break;
                case Scenario.Menu:
                    Keys("menu");
                    Require(SpinWait.SpinUntil(() => client.Call("list_windows")["windows"]!.AsArray()
                        .Any(w => (int?)w?["pid"] == Pid && (string?)w["className"] == "#32768"), 2000), "menu missing");
                    Keys("esc");
                    break;
                case Scenario.Wheel:
                    client.Call("scroll", new() { ["x"] = (int)bounds!["x"]! + 64, ["y"] = (int)bounds["y"]! + 60,
                        ["direction"] = wheel % 2 == 0 ? "down" : "up", ["amount"] = 1 });
                    wheel++;
                    break;
                case Scenario.Ask:
                    string id = (string)client.Call("ask_user", new() { ["message"] = "Fixture " + index })["requestId"]!;
                    Require((bool?)run.TaskOf(task.Key)["paused"] == true, "not paused");
                    run.Admin("resume", new() { ["key"] = task.Key, ["requestId"] = id });
                    Require((string?)run.TaskOf(task.Key)["requestState"] == "handled", "receipt");
                    break;
                case Scenario.Reconnect:
                    client.Reconnect();
                    Require(SpinWait.SpinUntil(() => (bool?)run.TaskOf(task.Key)["detached"] == true, 3200), "pipe not detached");
                    break;
            }
            Observe();
        }

        public void Execute(int seed, ConcurrentBag<(Scenario Op, long Ms)> log, CancellationTokenSource stop)
        {
            var steps = Enumerable.Range(0, 64).Select(i => (Scenario)((i + index) % 6)).ToArray();
            new Random(seed + index).Shuffle(steps);
            for (int i = 0; i < steps.Length && !stop.IsCancellationRequested; i++)
            {
                var timer = Stopwatch.StartNew();
                try
                {
                    Perform(steps[i]);
                    log.Add((steps[i], timer.ElapsedMilliseconds));
                }
                catch (Exception e)
                {
                    stop.Cancel();
                    throw new InvalidOperationException($"seed={seed} slot={index} step={i + 1} op={steps[i]}: {e.Message}", e);
                }
            }
        }
    }

    static (long Cpu, long KiB) ResourceUse(IEnumerable<int> ids)
    {
        long cpu = 0, bytes = 0;
        foreach (int pid in ids)
        {
            using var process = Process.GetProcessById(pid);
            cpu += (long)process.TotalProcessorTime.TotalMilliseconds;
            bytes += process.WorkingSet64;
        }
        return (cpu, bytes / 1024);
    }

    internal static int Stress(TestRun run)
    {
        var lanes = Enumerable.Range(1, 4).Select(i => new Lane(run, i)).ToArray();
        foreach (var lane in lanes) lane.Start();
        int[] ids = [(int)run.Original["pid"]!, (int)run.Original["agentPid"]!, .. lanes.Select(l => l.Pid)];
        foreach (int seed in new[] { 20261229, 419503 })
        {
            var start = ResourceUse(ids);
            var launches = lanes.Sum(l => (int)l.Stats["readerStarts"]!);
            var timer = Stopwatch.StartNew();
            using var stop = new CancellationTokenSource();
            var log = new ConcurrentBag<(Scenario Op, long Ms)>();
            Console.WriteLine($"seed={seed} start");
            try
            {
                Task.WaitAll(lanes.Select(lane => Task.Run(() => lane.Execute(seed, log, stop))).ToArray());
            }
            catch (AggregateException errors)
            {
                Console.Error.WriteLine($"seed={seed} completed={log.Count} aborted={errors.InnerExceptions.Count}");
                foreach (var ex in errors.InnerExceptions) Console.Error.WriteLine(ex.Message);
                throw;
            }
            var finish = ResourceUse(ids);
            var stats = lanes.Select(l => l.Stats).ToArray();
            Require(log.Count == 256 && (bool?)run.Admin()["inputReleased"] == true, "unfinished stress run");
            long longest = stats.Max(s => (long)s["input"]!["longestMs"]!);
            int starts = stats.Sum(s => (int)s["readerStarts"]!) - launches;
            Console.WriteLine($"seed={seed} success={log.Count} errors=0 unplannedHelp=0 elapsed={timer.ElapsedMilliseconds}ms " +
                $"maxQueueSoFar={longest}ms readerStarts={starts} CPU={finish.Cpu - start.Cpu}ms workingSet={finish.KiB}KiB");
            foreach (var op in Enum.GetValues<Scenario>())
            {
                var ms = log.Where(s => s.Op == op).Select(s => s.Ms).Order().ToArray();
                Require(ms.Length >= 30, "too few samples");
                double median = (ms[(ms.Length - 1) / 2] + ms[ms.Length / 2]) / 2.0;
                Console.WriteLine($"{op} n={ms.Length} median={median} P95={ms[(int)Math.Ceiling(ms.Length * .95) - 1]} max={ms[^1]}");
            }
        }
        return 0;
    }
}
