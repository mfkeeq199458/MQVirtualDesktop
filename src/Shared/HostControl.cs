using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;

namespace MQVirtualDesktop;

// 提升令牌的默认 Owner 可能是 Administrators。按账户 SID 限定管道并验证所有者，
// 不授予管理员组访问权。对端仍须通过进程、路径及会话检查。
internal static class AccountPipe
{
    static SecurityIdentifier User()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User ?? throw new UnauthorizedAccessException();
    }

    internal static NamedPipeServerStream Create(string name, int instances)
    {
        var user = User();
        var security = new PipeSecurity();
        security.SetOwner(user);
        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.FullControl, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, instances, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous, 0, 0, security);
    }

    internal static void VerifyOwner(NamedPipeClientStream pipe)
    {
        if (!User().Equals(pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier))))
            throw new UnauthorizedAccessException(L.Get("AgentInvalid"));
    }
}

/// <summary>仅供同一父会话的管理器控制原宿主，重接时不依赖已断开的代理管道。</summary>
internal static class HostControl
{
    [DllImport("user32.dll")] static extern bool AllowSetForegroundWindow(int pid);
    [DllImport("kernel32.dll")] static extern bool GetNamedPipeClientProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out int id);
    [DllImport("kernel32.dll")] static extern bool GetNamedPipeServerProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out int id);
    static string Pipe(string launch) => "MQVirtualDesktop-Display-" + launch;

    public static async Task<JsonObject> Send(JsonObject host, string op, string? preset = null)
    {
        var launch = (string)host["launchId"]!;
        if (!Guid.TryParseExact(launch, "N", out _) || !HostState.IsAlive(host)) throw new IOException(L.Get("HostLost"));
        using var pipe = new NamedPipeClientStream(".", Pipe(launch), PipeDirection.InOut, PipeOptions.Asynchronous);
        using var limit = new CancellationTokenSource(12000);
        await pipe.ConnectAsync(2000, limit.Token);
        AccountPipe.VerifyOwner(pipe);
        if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out int id) || id != (int?)host["pid"] ||
            !HostState.IsAlive(host)) throw new IOException(L.Get("HostLost"));
        // 仅在用户点击手动控制后，允许已核实的宿主显示控制窗口。
        if (op == "control") AllowSetForegroundWindow(id);
        using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
        var request = new JsonObject { ["op"] = op, ["preset"] = preset, ["launchId"] = launch, ["connection"] = (int?)host["connection"] };
        await writer.WriteLineAsync(request.ToJsonString().AsMemory(), limit.Token);
        var response = JsonNode.Parse(await reader.ReadLineAsync(limit.Token) ?? throw new IOException(L.Get("HostLost")))!.AsObject();
        if (response["error"] is { } error) throw new InvalidOperationException((string)error!);
        return response;
    }

    public static async Task Listen(Func<string, string?, Task<JsonObject>> apply, CancellationToken stop)
    {
        using var self = Process.GetCurrentProcess();
        while (!stop.IsCancellationRequested)
        {
            try
            {
                using var pipe = AccountPipe.Create(Pipe(Common.State.LaunchId), 1);
                await pipe.WaitForConnectionAsync(stop);
                if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var id)) continue;
                using var peer = Process.GetProcessById(id);
                if (peer.SessionId != self.SessionId || peer.HasExited) continue;
                string? path = peer.MainModule?.FileName;
                bool manager = string.Equals(path, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase);
                if (!manager && !(Common.Testing && string.Equals(path, Path.Combine(AppContext.BaseDirectory, "MQVirtualDesktop.exe"),
                    StringComparison.OrdinalIgnoreCase))) continue;
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
                limit.CancelAfter(3500);
                using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
                using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                var q = JsonNode.Parse(await reader.ReadLineAsync(limit.Token) ?? "")!.AsObject();
                if (peer.HasExited || (string?)q["launchId"] != Common.State.LaunchId ||
                    (int?)q["connection"] != Common.State.Connection) continue;
                JsonObject result;
                try { result = await apply((string)q["op"]!, (string?)q["preset"]); }
                catch (Exception e) { result = new() { ["error"] = e.Message }; }
                await writer.WriteLineAsync(result.ToJsonString().AsMemory(), stop);
            }
            catch (Exception) when (!stop.IsCancellationRequested) { await Task.Delay(100, stop); }
            catch (Exception) when (stop.IsCancellationRequested) { return; }
        }
    }
}
