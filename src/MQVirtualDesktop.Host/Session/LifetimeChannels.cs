using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;

namespace MQVirtualDesktop;

// The transport verifies the OS account, peer process and role before passing a stream here.
internal sealed class LifetimeChannels(string launch, DesktopLifetime lifetime, Func<bool> closing,
    Func<JsonObject> status, Func<DesktopLifetime.Use, Task<string?>> release,
    Action changed, Action windowOpened, CancellationToken stop)
{
    readonly HashSet<StreamWriter> managers = [];

    // The listener and continuations run on the host UI context. No client waits on the heartbeat thread.
    internal async Task Serve(NamedPipeServerStream pipe, bool manager)
    {
        using var owned = pipe;
        using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
        var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        var id = Guid.NewGuid();
        DesktopLifetime.Use? use = null;
        bool receipt = false;
        try
        {
            while (await reader.ReadLineAsync(stop) is string line)
            {
                var q = JsonNode.Parse(line)!.AsObject();
                if (closing() || (string?)q["launch"] != launch) return;
                JsonObject reply;
                switch ((string?)q["op"])
                {
                    case "status": reply = status(); break;
                    case "window" when manager && lifetime.Window(id, true):
                        managers.Add(writer);
                        windowOpened();
                        reply = status();
                        break;
                    case "join" or "resume" when !manager && use == null && !receipt && (string?)q["owner"] is { Length: > 0 and < 128 } owner:
                        use = lifetime.Join(owner, (string?)q["op"] == "resume");
                        reply = use != null ? new() { ["token"] = use.Task, ["requiresId"] = use.RequiresId } :
                            new() { ["error"] = L.Get(lifetime.Closing ? "EndRequested" : (string?)q["op"] == "resume" ? "LaunchFirst" : "AlreadyBound") };
                        break;
                    case "check" when use != null && !lifetime.Closing: reply = new(); break;
                    case "finish" when use != null && lifetime.BeginRelease(use):
                        lifetime.HoldReceipt();
                        receipt = true;
                        var failure = await release(use);
                        if (failure is null or "finish_pending_unlock")
                        {
                            use = null;
                        }
                        else
                        {
                            lifetime.ReleaseReceipt();
                            receipt = false;
                        }
                        reply = status();
                        reply["finished"] = failure == null;
                        // The desktop's first blocker can belong to a different conversation.
                        if (failure != null) reply["reason"] = failure;
                        break;
                    default: reply = new() { ["error"] = L.Get("EndRequested") }; break;
                }
                await writer.WriteLineAsync(reply.ToJsonString().AsMemory(), stop);
                if (receipt)
                {
                    // A blocked stdout is still an in-flight response. Only flush/peer EOF or
                    // host shutdown can end this barrier; elapsed time is not an acknowledgement.
                    await reader.ReadLineAsync(stop);
                    break;
                }
            }
        }
        catch (Exception) { /* EOF, cancelled reader or invalid peer: release only this channel. */ }
        finally
        {
            if (receipt) lifetime.ReleaseReceipt();
            if (use != null) lifetime.Leave(use);
            if (managers.Remove(writer)) lifetime.Window(id, false);
            // 已经收到 EOF，Windows 可能在 Dispose 的最后一次 Flush 报管道断开。
            try { writer.Dispose(); } catch (IOException) { }
            if (!closing() && (use != null || receipt || manager)) changed();
        }
    }

    internal async Task CloseManagers()
    {
        foreach (var writer in managers.ToArray())
        {
            try { await writer.WriteLineAsync("ended").WaitAsync(TimeSpan.FromMilliseconds(300)); }
            catch { /* Manager may already be closed. */ }
        }
    }
}
