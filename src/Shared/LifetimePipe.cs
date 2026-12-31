using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;

namespace MQVirtualDesktop;

// A lease is independent of the agent's display connection. EOF is observable even after a client crash.
internal sealed class LifetimePipe : IDisposable
{
    [DllImport("kernel32.dll")] static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out int pid);
    [DllImport("kernel32.dll")] static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out int pid);
    static string Name(int session) => "MQVirtualDesktop-Lifetime-" + session;
    readonly NamedPipeClientStream pipe;
    readonly StreamReader reader;
    readonly StreamWriter writer;
    internal string Launch { get; }
    internal string? Token { get; private set; }

    internal LifetimePipe(NamedPipeClientStream pipe, string launch)
    {
        this.pipe = pipe;
        Launch = launch;
        reader = new(pipe, Encoding.UTF8, leaveOpen: true);
        writer = new(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
    }

    internal static async Task<LifetimePipe> Open(string? expected, CancellationToken stop)
    {
        using var self = Process.GetCurrentProcess();
        var pipe = new NamedPipeClientStream(".", Name(self.SessionId), PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            await pipe.ConnectAsync(stop).ConfigureAwait(false);
            AccountPipe.VerifyOwner(pipe);
            var host = Common.State.Read();
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out int pid) || !HostState.IsAlive(host) ||
                pid != (int?)host?["pid"] || (int?)host?["parentSession"] != self.SessionId ||
                (string?)host?["launchId"] is not string launch || !Guid.TryParseExact(launch, "N", out _) ||
                expected != null && expected != launch) throw new IOException(L.Get("HostLost"));
            return new(pipe, launch);
        }
        catch { pipe.Dispose(); throw; }
    }

    internal async Task<JsonObject> Send(string op, string? owner = null, int timeout = 3000)
    {
        using var limit = new CancellationTokenSource(timeout);
        var q = new JsonObject { ["launch"] = Launch, ["op"] = op, ["owner"] = owner };
        await writer.WriteLineAsync(q.ToJsonString().AsMemory(), limit.Token).ConfigureAwait(false);
        var line = await reader.ReadLineAsync(limit.Token).ConfigureAwait(false) ?? throw new IOException(L.Get("HostLost"));
        var reply = JsonNode.Parse(line)!.AsObject();
        if (reply["error"] != null) throw new InvalidOperationException((string)reply["error"]!);
        if (op is "join" or "resume") Token = (string)reply["token"]!;
        return reply;
    }

    internal async Task<bool> WaitForExit(CancellationToken stop) =>
        await reader.ReadLineAsync(stop).ConfigureAwait(false) == "ended";

    public void Dispose() => pipe.Dispose();

    // Never trust a role, a PID or a launch ID supplied by the caller alone.
    internal static async Task Listen(int session, Func<NamedPipeServerStream, bool, Task> serve, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = AccountPipe.Create(Name(session), NamedPipeServerStream.MaxAllowedServerInstances);
                await pipe.WaitForConnectionAsync(stop);
                if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out int id)) continue;
                using var peer = Process.GetProcessById(id);
                var path = peer.MainModule?.FileName;
                bool manager = string.Equals(path, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase);
                if (peer.HasExited || peer.SessionId != session || !manager && !string.Equals(path,
                    Path.Combine(AppContext.BaseDirectory, "MQVirtualDesktop.exe"), StringComparison.OrdinalIgnoreCase)) continue;
                _ = serve(pipe, manager);
                pipe = null;
            }
            catch (Exception) when (!stop.IsCancellationRequested) { await Task.Delay(100); }
            catch (Exception) when (stop.IsCancellationRequested) { return; }
            finally { pipe?.Dispose(); }
        }
    }
}
