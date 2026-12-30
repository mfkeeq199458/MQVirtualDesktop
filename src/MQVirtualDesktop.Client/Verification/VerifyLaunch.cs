using System.Text.Json.Nodes;

namespace MQVirtualDesktop;

static partial class VerifyTools
{
    internal static int Launch(TestRun run)
    {
        var (other, otherPid, _) = run.Connect();
        var (client, launcher, key) = run.Connect("launcher");
        Console.WriteLine($"launcher={launcher} start={client.StartState}");
        Require(client.StartState == "child_running", "launcher state " + client.StartState);
        var early = client.Call("wait_window", new() { ["timeout"] = 180 });
        Require((bool?)early["matched"] == false && (int?)early["activeProcesses"] == 1 &&
            (string?)early["windowState"] == "timeout",
            $"premature relaunch state={early["windowState"]} processes={early["activeProcesses"]}");
        var watch = Task.Run(() => client.Call("wait_window", new()
            { ["query"] = L.Get("FixtureTitle"), ["state"] = "responsive", ["timeout"] = 8500 }));
        other.Call("type", new() { ["text"] = "同名" });
        var found = watch.GetAwaiter().GetResult();
        Require((bool?)found["matched"] == true && found["windows"] is JsonArray { Count: 1 },
            $"delayed window state={found["windowState"]} count={found["windows"]?.AsArray().Count}");
        var w = found["windows"]![0]!;
        int child = (int)w["pid"]!;
        string id = (string)w["window"]!;
        Require(child != otherPid && child != launcher && (bool?)found["matched"] == true &&
            (string?)found["window"] == id, "wrong child");
        run.RegisterChild(key, child);
        Console.WriteLine($"launcher={launcher} exited, child={child} appeared, identical title in PID={otherPid}");
        client.Call("key", new() { ["keys"] = "f10" });
        var busy = client.Call("wait_window", new() { ["query"] = "MQVirtualDesktop Busy", ["timeout"] = 1500 });
        Require((bool?)busy["matched"] == true && (int?)busy["windows"]?[0]?["pid"] == child, "hung window not found");
        id = (string)busy["window"]!;
        var timer = System.Diagnostics.Stopwatch.StartNew();
        var shortWait = client.Call("wait_window", new() { ["window"] = id, ["state"] = "responsive", ["timeout"] = 65 });
        var elapsed = timer.ElapsedMilliseconds;
        Require((bool?)shortWait["matched"] == false && (string?)shortWait["windowState"] == "timeout" &&
            elapsed < 1000, "hung window falsely reported ready or ignored deadline");
        other.Call("type", new() { ["text"] = "仍可输入" });
        var again = client.Call("wait_window", new() { ["window"] = id, ["state"] = "responsive", ["timeout"] = 8500 });
        Require((bool?)again["matched"] == true && (string?)again["window"] == id, "wrong recovery target");
        Console.WriteLine($"Hung window timed out in {elapsed} ms, independent input and same reference recovery OK");
        client.Call("key", new() { ["keys"] = "shift+f5" });
        var closed = client.Call("wait_window", new() { ["window"] = id, ["state"] = "closed" });
        Require((bool?)closed["matched"] == true && (string?)closed["windowState"] == "closed", "close timeout");
        Require(SpinWait.SpinUntil(() => (int?)client.Call("capabilities")["activeProcesses"] == 0, 4000), "job active");
        client.Reconnect();
        Require(SpinWait.SpinUntil(() => run.Admin()["tasks"]!.AsArray()
            .Any(t => (string?)t?["key"] == key && (bool?)t["detached"] == true), 4000), "waiting for disconnect");
        var empty = client.Call("list_windows");
        Require((string?)empty["required"] == "launch" && empty["windows"]!.AsArray().Count == 0, "restart hint");
        var adjacent = other.Call("list_windows")["windows"]!.AsArray().Single()!;
        var accepted = other.Call("inspect", new() { ["window"] = (string)adjacent["window"]! });
        Require((int?)adjacent["pid"] == otherPid && accepted["elements"]!.AsArray()
            .Any(t => (string?)t?["text"] == "同名仍可输入"), "neighbor");
        Console.WriteLine("Window instance closed, job empty, confirmation required, independent input preserved");
        return 0;
    }
}
