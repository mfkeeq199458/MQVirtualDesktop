using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;

namespace MQVirtualDesktop;

/// <summary>实机用例只管理本次启动的测试宿主及明确记录的夹具 PID。</summary>
sealed class TestRun : IDisposable
{
    readonly Process host;
    readonly long hostStarted;
    readonly HashSet<int> ids = [];
    readonly List<IDisposable> clients = [];
    public JsonObject Original { get; }
    public bool KeepForReview { get; set; }
    string? samples;
    readonly Dictionary<string, string> sampleKeys = [];
    readonly Dictionary<string, byte[]> sealedDocuments = [], readOnlyOriginals = [];

    public string PrepareSamples()
    {
        var root = TestSamples.Root((string)Original["launchId"]!);
        var temp = new DirectoryInfo(root).Parent!;
        if (Directory.Exists(root) || !temp.Exists || temp.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidOperationException(L.Get("Occupied"));
        Directory.CreateDirectory(root);
        samples = root;
        return root;
    }

    // 应用正常退出并验证保存结果后固定文件内容。未完成验证时保留副本。
    public void SealDocument(string key, Action<Stream> verify)
    {
        if (samples == null || !sampleKeys.TryGetValue(key, out string? kind) || kind is not ("word" or "sheet"))
            throw new InvalidOperationException(L.Get("TestModeMismatch"));
        string name = TestSamples.SampleName((string)Original["launchId"]!, kind == "sheet");
        var path = Path.Combine(samples, key, name);
        SampleCleanup.CheckPath(samples, path);
        using var stream = File.OpenRead(path);
        if (stream.Length is <= 0 or > SampleCleanup.MaxDocumentBytes) throw new IOException(L.Get("TestUnowned"));
        verify(stream);
        stream.Position = 0;
        var hash = System.Security.Cryptography.SHA256.HashData(stream);
        if (readOnlyOriginals.TryGetValue(key, out var source) && !source.AsSpan().SequenceEqual(hash))
            throw new IOException(L.Get("TestUnowned"));
        sealedDocuments.Add(key, hash);
        Console.WriteLine($"Verified sample {kind} task={key} sha256={Convert.ToHexString(hash)}");
    }

    void RemoveSamples(string root)
    {
        string launch = (string)Original["launchId"]!;
        if (!host.HasExited || root != TestSamples.Root(launch) || (long?)Original["started"] != hostStarted)
            throw new InvalidOperationException(L.Get("TestModeMismatch"));
        SampleCleanup.Check(launch, host.Id, (long)Original["started"]!, (bool)Original["rotation"]!,
            sampleKeys, sealedDocuments, clean: true);
    }

    internal static Process StartHost(string options = "")
    {
        if (!Common.NoChild() || Common.SeatReserved()) throw new InvalidOperationException(L.Get("ChildBusy"));
        return Process.Start(Path.Combine(AppContext.BaseDirectory, "MQVirtualDesktop.Host.exe"), "test-host " + options)!;
    }

    public TestRun(string options, Action? duringStartup = null)
    {
        host = StartHost(options);
        try
        {
            hostStarted = host.StartTime.ToUniversalTime().Ticks;
            long end = Environment.TickCount64 + 100000;
            while (!host.HasExited && Environment.TickCount64 < end)
            {
                var s = Common.State.Read();
                if (HostState.IsAlive(s) && (bool?)s?["testing"] == true && (int?)s?["pid"] == host.Id && (long?)s?["started"] == hostStarted)
                {
                    if ((string?)s?["state"] != "logged-in")
                    {
                        duringStartup?.Invoke();
                        Thread.Sleep(200);
                        continue;
                    }
                    Original = s;
                    Console.WriteLine($"host={host.Id} agent={s["agentPid"]} session={s["childSession"]} launch={s["launchId"]}");
                    return;
                }
                Thread.Sleep(200);
            }
            throw new InvalidOperationException(L.Get("HostTimeout") + " " + Common.State.Read()?["detail"]);
        }
        catch { host.Dispose(); throw; }
    }

    public JsonObject Snapshot()
    {
        var s = Common.State.Read();
        if (host.HasExited || !HostState.IsAlive(s) || (int?)s?["pid"] != host.Id || (long?)s?["started"] != hostStarted ||
            (bool?)s?["testing"] != true ||
            (int?)s?["childSession"] != (int?)Original["childSession"] || (string?)s?["launchId"] != (string?)Original["launchId"] ||
            (int?)s?["agentPid"] != (int?)Original["agentPid"] || (long?)s?["agentStarted"] != (long?)Original["agentStarted"])
            throw new InvalidOperationException(L.Get("TestModeMismatch"));
        return s!;
    }

    public JsonObject Control(string operation, string? preset = null) =>
        HostControl.Send(Snapshot(), operation, preset).GetAwaiter().GetResult();

    public JsonObject WaitForState(string state, int timeoutMs = 5000)
    {
        long end = Environment.TickCount64 + timeoutMs;
        JsonObject current;
        do
        {
            current = Snapshot();
            if ((string?)current["state"] == state) return current;
            Thread.Sleep(100);
        } while (Environment.TickCount64 < end);
        throw new TimeoutException(state + " / " + current["state"]);
    }

    // 多任务的联合断言使用同一份状态。缺失或重复的任务键不能当成管理命令被拒绝。
    public static JsonObject TaskOf(JsonObject status, string key)
    {
        if (!string.IsNullOrEmpty(key) && status["tasks"] is JsonArray tasks &&
            tasks.OfType<JsonObject>().Where(row => (string?)row["key"] == key).Take(2).ToArray() is [var task])
            return task;
        throw new InvalidDataException(L.Get("InvalidResponse"));
    }

    public JsonObject TaskOf(string key) => TaskOf(Admin(), key);

    // 模拟管理器在给出确认前读取任务版本。显式提供的旧版本原样送检。
    internal static void ReadVersion(AgentClient client, JsonObject command)
    {
        if ((string?)command["op"] is not ("resume" or "reject" or "takeover") || command.ContainsKey("version")) return;
        var status = DesktopClient.Call(client, new() { ["op"] = "ping" }, true);
        command["version"] = (int)TaskOf(status, (string)command["key"]!)["version"]!;
    }

    public JsonObject Admin(string op = "ping", JsonObject? q = null)
    {
        var state = Snapshot();
        using var c = new AgentClient((string)state["launchId"]!, (int)state["connection"]!);
        q ??= new();
        q["op"] = op;
        ReadVersion(c, q);
        return DesktopClient.Call(c, q, true);
    }

    internal string TrackFixture(int pid)
    {
        if (pid <= 0) throw new InvalidOperationException(L.Get("TestUnowned"));
        string id = pid.ToString(CultureInfo.InvariantCulture);
        Console.WriteLine($"fixture={id}");
        string key = (string)Admin()["tasks"]!.AsArray().Single(t => (string?)t?["pids"] == id)!["key"]!;
        ids.Add(pid);
        return key;
    }

    public (VerificationChannel Channel, int Pid, string Key) Start()
    {
        var channel = new VerificationChannel();
        clients.Add(channel);
        int pid = (int)channel.Call("launch", new() { ["command"] = "fixture" })["pid"]!;
        return (channel, pid, TrackFixture(pid));
    }
    // 与 verify-stdio 不同，关闭本条管道会保留任务。使用测试内生成的固定身份验证重接。
    public sealed class Connection : IDisposable
    {
        readonly string owner = Guid.NewGuid().ToString("N");
        AgentClient pipe = new();
        public string? StartState { get; internal set; }
        public JsonObject Call(string op, JsonObject? q = null)
        {
            q ??= new();
            q["op"] = op;
            q["owner"] = owner;
            return DesktopClient.Call(pipe, q, true);
        }
        public void Reconnect()
        {
            pipe.Dispose();
            pipe = new();
        }
        public void Dispose() => pipe.Dispose();
    }

    public (Connection Client, int Pid, string Key) Connect(string? sample = null)
    {
        var client = new Connection();
        clients.Add(client);
        var launch = client.Call("fixture", new() { ["sample"] = sample });
        client.StartState = (string?)launch["windowState"];
        int pid = (int)launch["pid"]!;
        string key = TrackFixture(pid);
        if (sample is not (null or "launcher"))
        {
            sampleKeys.Add(key, sample switch { "wps" => "word", "et" => "sheet", _ => sample });
            Console.WriteLine($"sample={sample} task={key} hostStarted={hostStarted}");
            if (sample is "word" or "sheet" or "wps" or "et")
            {
                if ((string?)launch["sampleHash"] is not { Length: 64 } initial) throw new IOException(L.Get("TestUnowned"));
                // Word 要另存改写后的摘要。其余副本只读，必须与启动应用前的每个字节一致。
                if (sample != "word") readOnlyOriginals.Add(key, Convert.FromHexString(initial));
                Console.WriteLine($"Created sample {sampleKeys[key]} task={key} sha256={initial}");
            }
        }
        return (client, pid, key);
    }

    public void RegisterChild(string key, int child)
    {
        using var process = Process.GetProcessById(child);
        var review = Admin("review_close", new() { ["key"] = key });
        if (process.SessionId != (int)Original["childSession"]! || process.StartTime < host.StartTime ||
            !string.Equals(process.MainModule?.FileName, Path.Combine(AppContext.BaseDirectory, "MQVirtualDesktop.Host.exe"),
                StringComparison.OrdinalIgnoreCase) ||
            !review["processes"]!.AsArray().Any(p => (int?)p?["pid"] == child && (int?)p["windows"] > 0))
            throw new InvalidOperationException(L.Get("TestUnowned"));
        ids.Add(child);
    }

    void Disconnect()
    {
        foreach (var client in clients) client.Dispose();
        clients.Clear();
    }

    public void NextGroup()
    {
        if (KeepForReview || samples != null || sampleKeys.Count != 0 || (string?)Snapshot()["state"] != "logged-in")
            throw new InvalidOperationException(L.Get("TestModeMismatch"));
        // 清理失败不在 Dispose 中重试。最后一组才能有待注销后清理的副本。
        KeepForReview = true;
        Disconnect();
        Verify.Finish(host.Id, ids, signOut: false);
        var status = Admin();
        if ((bool?)status["available"] != true || (bool?)status["inputReleased"] != true ||
            (bool?)status["ctrlDragging"] != false || status["tasks"] is not JsonArray { Count: 0 } ||
            status["layers"] is not JsonArray { Count: 0 } || (int?)status["pendingDesktops"] != 0 ||
            (string?)status["launchId"] != (string?)Original["launchId"] || (int?)status["session"] != (int?)Original["childSession"])
            throw new InvalidOperationException(L.Get("TestOccupied"));
        ids.Clear();
        KeepForReview = false;
        Console.WriteLine("Same test session, empty jobs and input released");
    }

    public void Dispose()
    {
        try
        {
            Disconnect();
            if (KeepForReview)
            {
                Console.Error.WriteLine(L.Get("TestUnowned"));
                return;
            }
            if ((string?)Snapshot()["state"] != "logged-in") throw new InvalidOperationException(L.Get("RetainSession"));
            Verify.Finish(host.Id, ids);
            if (samples != null) RemoveSamples(samples);
        }
        finally { host.Dispose(); }
    }
}
