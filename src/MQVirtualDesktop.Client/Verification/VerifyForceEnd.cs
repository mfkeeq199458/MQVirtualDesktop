using System.Diagnostics;
using System.Text.Json.Nodes;

namespace MQVirtualDesktop;

static partial class VerifyTools
{
    internal static int ForceEnd(TestRun run)
    {
        int initialWidth = (int)run.Admin()["width"]!;
        var (client, pid, key) = run.Start();
        using var survivor = Process.GetProcessById(pid);
        JsonArray Tasks() => client.Call("list_tasks")["tasks"]!.AsArray();
        void CheckGone(string id, Process process)
        {
            Require(process.WaitForExit(5000) && SpinWait.SpinUntil(() =>
            {
                var status = run.Admin();
                return !status["tasks"]!.AsArray().Any(t => (string?)t?["key"] == id) &&
                    !status["layers"]!.AsArray().Any(k => (string?)k == id);
            }, 6000), "process or slot retained");
        }
        using var pipe = new AgentClient();
        var old = DesktopClient.Call(pipe, new() { ["op"] = "fixture", ["owner"] = "pipe:" + Guid.NewGuid().ToString("N") }, true);
        int oldPid = (int)old["pid"]!;
        string oldKey = run.TrackFixture(oldPid);
        using var orphan = Process.GetProcessById(oldPid);
        Require(Tasks().Single()?["taskId"]?.ToString() == key, "live neighbor exposed");
        pipe.Dispose();
        Require(SpinWait.SpinUntil(() => Tasks().Any(t => (string?)t?["taskId"] == oldKey &&
            (bool?)t?["detached"] == true && (bool?)t?["canEnd"] == true), 5000), "detached task not visible");
        client.Call("force_end_task", new() { ["taskId"] = oldKey });
        CheckGone(oldKey, orphan);
        Require(!survivor.HasExited && Tasks().Count == 1 && client.Call("list_windows")["windows"]!.AsArray().Count > 0, "neighbor lost");
        Console.WriteLine("MCP detached cleanup preserved live neighbor");
        run.Admin("pause", new() { ["key"] = key });
        client.Call("force_end_task", new() { ["taskId"] = key });
        CheckGone(key, survivor);
        WaitForInitialLayout();
        var restarted = client.Call("launch", new() { ["command"] = "fixture" });
        int newPid = (int)restarted["pid"]!;
        string newKey = run.TrackFixture(newPid);
        using var replacement = Process.GetProcessById(newPid);
        Require(newKey != key, "task ID reused");
        run.Admin("force_end_task", new() { ["key"] = newKey, ["version"] = (int)run.TaskOf(newKey)["version"]! });
        CheckGone(newKey, replacement);
        Require(Tasks().Count == 0, "tasks retained");
        Console.WriteLine("Paused task ended, same MCP connection relaunched, manager route reclaimed replacement");
        WaitForInitialLayout();
        Console.WriteLine($"Layout restored to {initialWidth}px, no task slots retained");
        return 0;

        // 任务表清空后宿主可能尚未开始缩容。重新启动和受保护注销都要等布局恢复。
        void WaitForInitialLayout() => Require(SpinWait.SpinUntil(() =>
        {
            var status = run.Admin();
            return (int?)status["width"] == initialWidth && (bool?)status["scaling"] == false &&
                (bool?)status["resizing"] == false && status["layers"] is JsonArray { Count: 0 };
        }, 15000), "desktop still resizing");
    }
}
