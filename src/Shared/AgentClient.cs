using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;

namespace MQVirtualDesktop;

/// <summary>一条连接对应一个客户端进程。验证代理进程后发送请求，断线时不自动重放。</summary>
internal sealed class AgentClient(string? expectedLaunch = null, int expectedConnection = 0) : IDisposable
{
    internal const int PingTimeoutMs = 2500;
    volatile bool disposed;
    NamedPipeClientStream? _pipe;
    StreamReader? _reader;
    StreamWriter? _writer;
    public int ServerPid { get; private set; }
    public long ServerStarted { get; private set; }
    string? pinnedLaunch = expectedLaunch;
    internal string? BoundLaunch => pinnedLaunch;
    int pinnedConnection;

    public static bool Reachable(int timeoutMs)
    {
        try
        {
            using var c = new AgentClient();
            c.Connect(timeoutMs);
            return true;
        }
        catch { return false; }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetNamedPipeServerProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle handle, out uint pid);

    bool IsExpectedAgent(NamedPipeClientStream pipe)
    {
        if (!Common.WTSGetChildSessionId(out var id) || id == uint.MaxValue ||
            !GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var pid)) return false;
        using var current = Process.GetCurrentProcess();
        using var agent = Process.GetProcessById((int)pid);
        long started = agent.StartTime.ToUniversalTime().Ticks;
        if (ServerPid != 0 && (ServerPid != pid || ServerStarted != started)) return false;
        ServerPid = agent.Id;
        ServerStarted = started;
        return id != current.SessionId && agent.SessionId == id && !agent.HasExited &&
            string.Equals(agent.MainModule?.FileName, Path.Combine(AppContext.BaseDirectory, "MQVirtualDesktop.Host.exe"), StringComparison.OrdinalIgnoreCase);
    }

    void Connect(int timeoutMs)
    {
        var p = new NamedPipeClientStream(".", Common.AgentPipe, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            p.Connect(timeoutMs);
            AccountPipe.VerifyOwner(p);
            if (!IsExpectedAgent(p)) throw new InvalidOperationException(L.Get("AgentInvalid"));
        }
        catch { p.Dispose(); throw; }
        _pipe = p;
        var utf8 = new UTF8Encoding(false);
        _reader = new StreamReader(p, utf8);
        _writer = new StreamWriter(p, utf8) { AutoFlush = true, NewLine = "\n" };
    }

    public JsonObject Call(JsonObject request, int connectTimeoutMs = 2000, int? responseTimeoutMs = null, Action? beforeWrite = null)
    {
        bool staleGeneration = false;
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (_pipe is null || !_pipe.IsConnected) { Reset(); Connect(connectTimeoutMs); }
            // 切换标签或退出接管可与后台连接重叠。已取消的连接即使刚刚建立，也不能发出请求。
            ObjectDisposedException.ThrowIf(disposed, this);
            var snapshot = Common.State.Read();
            var op = (string?)request["op"];
            if (!HostState.IsAlive(snapshot) || snapshot?["launchId"] is not JsonValue id ||
                id.GetValue<string>() is not string launch || !Guid.TryParseExact(launch, "N", out _) ||
                (int?)snapshot["connection"] is not int connection ||
                pinnedLaunch != null && pinnedLaunch != launch ||
                (int?)snapshot["agentPid"] > 0 && ((int?)snapshot["agentPid"] != ServerPid ||
                    (long?)snapshot["agentStarted"] != ServerStarted))
                throw new InvalidOperationException(L.Get("AgentInvalid"));
            // 由某次界面快照发起的管理命令不能通过 ping 自动转移到新连接。
            if (expectedConnection != 0 && expectedConnection != connection)
                throw new InvalidOperationException(L.Get("ConnectionChanged"));
            pinnedLaunch ??= launch;
            if (pinnedConnection == 0 || op is "ping" or "list_windows") pinnedConnection = connection;
            if (connection != pinnedConnection)
            {
                // 尚未写管道。保留同一共享客户端的其他任务，等待 list_windows 重新绑定。
                staleGeneration = true;
                throw new InvalidOperationException(L.Get("ConnectionChanged"));
            }
            var envelope = new JsonObject { ["launch"] = launch, ["connection"] = connection, ["request"] = request.DeepClone() };
            // 写入和读回共享时限。超时无法证明操作未执行，断开后禁止重发。
            using var limit = new CancellationTokenSource(responseTimeoutMs ?? (op == "ping" ? PingTimeoutMs : 45000));
            var reader = _reader ?? throw new IOException(L.Get("PipeClosed"));
            var writer = _writer ?? throw new IOException(L.Get("PipeClosed"));
            var payload = envelope.ToJsonString();
            // Failures before this boundary cannot have reached the agent. Even a partial write is uncertain.
            beforeWrite?.Invoke();
            writer.WriteLineAsync(payload.AsMemory(), limit.Token).GetAwaiter().GetResult();
            var line = reader.ReadLineAsync(limit.Token).AsTask().GetAwaiter().GetResult();
            if (line is null) throw new IOException(L.Get("PipeClosed"));
            return (JsonObject)JsonNode.Parse(line)!;
        }
        catch { if (!staleGeneration) Reset(); throw; }
    }

    void Reset()
    {
        try { Interlocked.Exchange(ref _pipe, null)?.Dispose(); } catch { }
        _reader = null;
        _writer = null;
    }

    public void Dispose()
    {
        disposed = true;
        Reset();
    }
}
