using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MQVirtualDesktop;

/// <summary>一次请求启动一个 MTA 工作进程。超时仅终止该进程，不重放动作。</summary>
static class AutomationWorker
{
    public static JsonObject Execute(WindowTarget target, JsonObject request, ElementTarget? node,
        Action checkTarget, Layer? layer, Action? after = null, CancellationToken cancel = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(8000);
        cancel.ThrowIfCancellationRequested();
        checkTarget();
        using var worker = Process.Start(new ProcessStartInfo(Application.ExecutablePath, "worker")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8
        })!;
        try
        {
            var line = JsonSerializer.Serialize(new { target, request, node });
            var answer = Exchange(worker.StandardInput, worker.StandardOutput.BaseStream, line, node != null,
                checkTarget, timeout.Token, layer?.Actions, after,
                layer == null ? null : () => SensitivePolicy.Check(layer, checkTarget, cancel: timeout.Token));
            // 应用可在收到动作后立即跳到认证框。只在取得最终应答后复核，避免每次管道轮询都扫描界面。
            if (layer != null && node != null)
                SensitivePolicy.Check(layer, after ?? checkTarget, cancel: timeout.Token);
            return answer;
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested) { throw new TimeoutException(L.Get("ControlTimeout")); }
        finally { WorkerReply.Stop(worker, 150); }
    }

    // 查找控件和获取模式可能阻塞。写入前必须由代理重新确认，断线或超时不重发。
    internal static JsonObject Exchange(TextWriter input, Stream output, string job, bool action,
        Action checkTarget, CancellationToken cancel, ActionJournal? journal = null, Action? after = null, Action? authorize = null)
    {
        if (job.Length > WorkerReply.RequestLimit) throw new InvalidDataException(L.Get("InvalidToolArgs"));
        input.WriteLineAsync(job.AsMemory(), cancel).GetAwaiter().GetResult();
        input.FlushAsync(cancel).GetAwaiter().GetResult();
        var replies = new WorkerReply(output);
        string? result = replies.Read(action ? 64 : WorkerReply.Limit, cancel, checkTarget);
        bool ready = result == "ready";
        if (action && ready)
        {
            authorize?.Invoke();
            checkTarget();
            cancel.ThrowIfCancellationRequested();
            journal?.Sending();
            input.WriteLineAsync("apply".AsMemory(), cancel).GetAwaiter().GetResult();
            input.FlushAsync(cancel).GetAwaiter().GetResult();
            result = replies.Read(WorkerReply.Limit, cancel, after ?? checkTarget);
        }
        if (ready && after != null) after(); else checkTarget();
        cancel.ThrowIfCancellationRequested();
        if (result is null or "ready") throw new IOException(L.Get("WorkerSilent"));
        var answer = JsonNode.Parse(result, documentOptions: new() { AllowDuplicateProperties = false })!.AsObject();
        if (answer["error"] != null || action != ready) throw new InvalidOperationException(L.Get("ControlUnavailable"));
        if (ready) journal?.Acknowledged();
        return answer;
    }

    public static int Run()
    {
        if (!Agent.InAgentSession() || !Console.IsInputRedirected || !Console.IsOutputRedirected) return 2;
        var t = new Thread(() =>
        {
            try
            {
                using var input = Console.OpenStandardInput();
                var requests = new WorkerReply(input);
                var job = JsonNode.Parse(requests.Read(WorkerReply.RequestLimit, default)!,
                    documentOptions: new() { AllowDuplicateProperties = false })!.AsObject();
                var target = job["target"]!.Deserialize<WindowTarget>()!;
                var q = job["request"]!.AsObject();
                var answer = job["node"]?.Deserialize<ElementTarget>() is { } node
                    ? AccessibilityReader.Act(target, node, q, () =>
                    {
                        Console.WriteLine("ready");
                        if (requests.Read(5, default) != "apply") throw new OperationCanceledException();
                    })
                    : AccessibilityReader.Observe(target, q);
                Console.WriteLine(answer.ToJsonString());
            }
            catch { Console.WriteLine("{\"error\":true}"); }
        });
        t.SetApartmentState(ApartmentState.MTA);
        t.Start();
        t.Join();
        return 0;
    }
}
