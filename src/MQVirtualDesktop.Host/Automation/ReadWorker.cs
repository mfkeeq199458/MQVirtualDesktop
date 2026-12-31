using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MQVirtualDesktop;

/// <summary>每个实例一个只读 MTA 工作进程。请求与回应按编号配对；任何失步、超时或取消都回收原进程。</summary>
sealed class ReadWorker : IDisposable
{
    const int LifetimeRequests = 200, IdleMs = 60000;
    readonly Lock gate = new();
    readonly System.Threading.Timer timer;
    Process? process;
    WorkerReply? replies;
    int sequence, generation, workerGeneration;
    long lastUse;
    bool disposed;
    public int Starts { get; private set; }

    readonly bool previewOnly;
    const int PreviewRequests = 3600;
    public ReadWorker(bool previewOnly = false)
    {
        this.previewOnly = previewOnly;
        timer = new(_ => RetireIdle());
    }
    public void Reset()
    {
        Interlocked.Increment(ref generation);
        if (gate.TryEnter())
        {
            try { Stop(); }
            finally { gate.Exit(); }
        }
    }

    void RetireIdle()
    {
        lock (gate)
        {
            if (disposed || process == null) return;
            long left = IdleMs - (Environment.TickCount64 - lastUse);
            if (left > 0) timer.Change(left, Timeout.Infinite);
            else Stop();
        }
    }

    void Stop()
    {
        if (process == null) return;
        var old = process;
        process = null;
        replies = null;
        try { WorkerReply.Stop(old); }
        finally { old.Dispose(); }
    }

    public void Dispose()
    {
        Reset();
        lock (gate)
        {
            disposed = true;
            timer.Dispose();
            Stop();
        }
    }

    public JsonObject Read(WindowTarget target, JsonObject request, Action check, CancellationToken cancel = default)
    {
        cancel.ThrowIfCancellationRequested();
        long begin = Environment.TickCount64;
        var id = Volatile.Read(ref generation);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(8000);
        var token = timeout.Token;
        void Guard()
        {
            check();
            if (id != Volatile.Read(ref generation)) throw new InvalidOperationException(L.Get("TaskStopped"));
            token.ThrowIfCancellationRequested();
        }
        string Receive(int maximum) => replies!.Read(maximum, token, Guard) ?? throw new IOException(L.Get("WorkerSilent"));
        // 排队和管道读写共用截止时间。等待同一任务的预览释放读取进程时也能中断。
        while (!gate.TryEnter(50))
        {
            if (timeout.IsCancellationRequested && !cancel.IsCancellationRequested)
                throw new TimeoutException(L.Get("ControlTimeout"));
            Guard();
        }
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            try
            {
                Guard();
                bool warm = process is { HasExited: false } && sequence < (previewOnly ? PreviewRequests : LifetimeRequests) && workerGeneration == id &&
                    Environment.TickCount64 - lastUse < IdleMs;
                if (!warm)
                {
                    Stop();
                    process = Process.Start(new ProcessStartInfo(Application.ExecutablePath, previewOnly ? "reader --preview" : "reader")
                    {
                        UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
                        StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8
                    }) ?? throw new IOException(L.Get("WorkerSilent"));
                    Starts++;
                    replies = new WorkerReply(process.StandardOutput.BaseStream);
                    sequence = 0;
                    workerGeneration = id;
                    if (Receive(32) != "reader") throw new IOException(L.Get("WorkerSilent"));
                }
                long start = Environment.TickCount64;
                int number = ++sequence;
                var message = JsonSerializer.Serialize(new { number, target, request });
                if (message.Length > WorkerReply.RequestLimit) throw new InvalidDataException(L.Get("InvalidToolArgs"));
                Guard();
                process!.StandardInput.WriteLineAsync(message.AsMemory(), token).GetAwaiter().GetResult();
                process.StandardInput.FlushAsync(token).GetAwaiter().GetResult();
                if (Receive(32) != "read " + number) throw new IOException(L.Get("WorkerSilent"));
                long received = Environment.TickCount64;
                var response = JsonNode.Parse(Receive(WorkerReply.Limit), documentOptions: new() { AllowDuplicateProperties = false })!.AsObject();
                Guard();
                if ((int?)response["number"] != number || response["result"] is not JsonObject result)
                    throw new InvalidOperationException(L.Get("ControlUnavailable"));
                response.Remove("result");
                lastUse = Environment.TickCount64;
                result["worker"] = new JsonObject
                {
                    ["reused"] = warm, ["starts"] = Starts, ["startMs"] = start - begin,
                    ["receiveMs"] = received - start, ["workMs"] = lastUse - received
                };
                timer.Change(IdleMs, Timeout.Infinite);
                return result;
            }
            catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
            { Stop(); throw new TimeoutException(L.Get("ControlTimeout")); }
            catch { Stop(); throw; }
            finally { if (id != Volatile.Read(ref generation)) Stop(); }
        }
        finally { gate.Exit(); }
    }

    // 读取端没有 ready/apply 分支，即使收到伪造的 action 也不会走写路径。
    public static int Run(bool previewOnly = false)
    {
        if (!Agent.InAgentSession() || !Console.IsInputRedirected || !Console.IsOutputRedirected) return 2;
        var thread = new Thread(() =>
        {
            try
            {
                Console.WriteLine("reader");
                using var input = Console.OpenStandardInput();
                var requests = new WorkerReply(input);
                string? key = null;
                for (int expected = 1; expected <= (previewOnly ? PreviewRequests : LifetimeRequests); expected++)
                {
                    var line = requests.Read(WorkerReply.RequestLimit, default);
                    if (line == null) break;
                    var job = JsonNode.Parse(line, documentOptions: new() { AllowDuplicateProperties = false })!.AsObject();
                    if ((int?)job["number"] != expected) break;
                    var target = job["target"]!.Deserialize<WindowTarget>()!;
                    if ((key ??= target.Key) != target.Key) break;
                    Console.WriteLine("read " + expected);
                    var q = job["request"]!.AsObject();
                    if (previewOnly && (bool?)q["_safety"] != true) break;
                    var result = (bool?)q["_safety"] == true ? SensitivePolicy.Probe(target, (bool?)q["typing"] == true) :
                        (bool?)q["_focus"] == true ? SensitivePolicy.FocusIdentity(target, manual: true) :
                        Common.Testing && (bool?)q["_testWpsIdle"] == true ? DocumentExcerpt.TestWpsIdle(target) :
                        (bool?)q["_excerpt"] == true ? DocumentExcerpt.Read(target,
                            q["_views"]?.Deserialize<OwnerIdentity[]>() ?? []) : AccessibilityReader.Observe(target, q);
                    var answer = new JsonObject { ["number"] = expected, ["result"] = result }.ToJsonString();
                    if (answer.Length > WorkerReply.Limit) break;
                    Console.WriteLine(answer);
                }
            }
            catch { Console.WriteLine("{}"); }
        });
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
        thread.Join();
        return 0;
    }
}
