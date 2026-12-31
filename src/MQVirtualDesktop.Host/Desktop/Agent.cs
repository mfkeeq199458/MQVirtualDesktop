using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;

namespace MQVirtualDesktop;

/// <summary>仅在经验证的子会话监听管道。每条连接独立绑定任务，逐条处理请求。</summary>
static class Agent
{
    static string? _launch;
    static int _parentSession = -1;
    static int _hostPid;
    static long _hostStarted;

    internal static bool InAgentSession()
    {
        using var self = Process.GetCurrentProcess();
        // 先等宿主确认当前子会话编号，再访问桌面。
        for (int attempt = 0; attempt < 100; attempt++)
        {
            var st = Common.State.Read();
            if (st is null || !HostState.IsAlive(st) || (int?)st["parentSession"] == self.SessionId ||
                _launch != null && (string?)st["launchId"] != _launch ||
                (string?)st["state"] is not ("connecting" or "connected" or "logged-in")) return false;
            if ((int?)st["childSession"] == self.SessionId)
            {
                if (self.SessionId <= 0 || (int?)st["parentSession"] is not > 0) return false;
                // 已在运行的代理不得因为状态文件被替换而改认其他宿主或改变运行模式。
                if (_hostPid != 0)
                    return (int?)st["pid"] == _hostPid && (long?)st["started"] == _hostStarted &&
                        (int?)st["parentSession"] == _parentSession && (bool?)st["testing"] == Common.Testing;
                L.UseHostLanguage((string?)st["uiLanguage"]);
                Common.Testing = (bool?)st["testing"] == true;
                Common.State.Adaptive = (bool?)st["adaptive"] == true;
                Common.State.StartExclusive = (bool?)st["startExclusive"] == true;
                Common.State.StartRotation = (bool?)st["rotation"] == true;
                _parentSession = (int)st["parentSession"]!;
                _hostStarted = (long)st["started"]!;
                _hostPid = (int)st["pid"]!;
                return true;
            }
            Thread.Sleep(100);
        }
        return false;
    }

    public static int Run(string launch, string? testSource = null)
    {
        _launch = launch;
        if (!InAgentSession()) return 0;
        if (testSource != null)
        {
            if (!Common.Testing) return 2;
            using var witnesses = new StartupWitness(launch, false);
            witnesses.Signal(testSource);
        }

        using var single = new Mutex(true, @"Local\MQVirtualDesktop-Agent", out var first);
        if (!first) return 0;

        using var self = Process.GetCurrentProcess();
        SessionLink.Initialize(launch, _hostPid, _hostStarted, _parentSession, self.SessionId);
        if (!WaitForDesktop() || !Containment.Start()) return 1;
        Layers.SetLayout(Common.State.StartExclusive, Common.State.StartRotation);
        SessionShutdown.Listen();

        while (true)
        {
            var pipe = AccountPipe.Create(Common.AgentPipe, NamedPipeServerStream.MaxAllowedServerInstances);
            // 探针可能在服务端接受连接前断开。
            try { pipe.WaitForConnection(); }
            catch (IOException) { pipe.Dispose(); continue; }
            new Thread(() => Serve(pipe)) { IsBackground = true }.Start();
        }
    }

    static void Serve(NamedPipeServerStream pipe)
    {
        try
        {
            using (pipe)
            {
                if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out int pid)) return;
                using var peer = Process.GetProcessById(pid);
                var path = peer.MainModule?.FileName;
                bool admin = string.Equals(path, Application.ExecutablePath, StringComparison.OrdinalIgnoreCase);
                if (peer.SessionId != _parentSession || (!admin && !string.Equals(path,
                    Path.Combine(AppContext.BaseDirectory, "MQVirtualDesktop.exe"), StringComparison.OrdinalIgnoreCase))) return;
                using var host = Process.GetProcessById(_hostPid);
                if (host.StartTime.ToUniversalTime().Ticks != _hostStarted || host.SessionId != _parentSession ||
                    !string.Equals(host.MainModule?.FileName, Application.ExecutablePath, StringComparison.OrdinalIgnoreCase)) return;
                using var router = new Router(_parentSession, () => !peer.HasExited && !host.HasExited &&
                    PeekNamedPipe(pipe.SafePipeHandle, 0, 0, 0, 0, 0));
                using var reader = new StreamReader(pipe, Encoding.UTF8);
                using var writer = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true };
                while (reader.ReadLine() is { } line)
                {
                    JsonObject result;
                    bool checkReply = false;
                    try
                    {
                        var envelope = JsonNode.Parse(line)!.AsObject();
                        if ((string?)envelope["launch"] != _launch || peer.HasExited || host.HasExited ||
                            (int?)envelope["connection"] is not int connection || envelope["request"] is not JsonObject q)
                            throw new InvalidOperationException(L.Get("HostLost"));
                        var op = (string)q["op"]!;
                        // 管理器和托盘共用可执行文件，使用权与托盘复核只由本轮父宿主签发。
                        if (op is "finish_owned" or "finish_reviewed" && (!admin || peer.Id != _hostPid))
                            throw new InvalidOperationException(L.Get("AgentInvalid"));
                        if (admin && peer.Id == _hostPid && op.StartsWith("host_", StringComparison.Ordinal))
                            result = SessionLink.Handle(op, connection, q);
                        else
                        {
                            if (op != "ping") SessionLink.Require(connection);
                            result = router.Route(q, admin, connection);
                            checkReply = true;
                            if (op != "ping" && op != "logoff") SessionLink.Require(connection);
                        }
                        result["ok"] = true;
                    }
                    catch (Exception e)
                    {
                        string detail = Input.FailureDetail(e);
                        if (e.Data["operationId"] is string id && e.Data["delivery"] is string delivery)
                            detail += " " + L.Format("ActionReceipt", id, delivery);
                        if (e.Data["observe"] is true) detail += " " + L.Get("ObserveFirst");
                        result = new() { ["ok"] = false, ["error"] = detail };
                    }
                    var serialized = result.ToJsonString();
                    if (checkReply)
                    {
                        try { router.CheckReply(); }
                        catch { serialized = new JsonObject { ["ok"] = false, ["error"] = L.Get("TaskStopped") }.ToJsonString(); }
                    }
                    writer.WriteLine(serialized);
                }
            }
        }
        catch (Exception) { pipe.Dispose(); }
    }

    // 登录脚本先于桌面运行。等截图和任务栏就绪后才开放管道。
    static bool WaitForDesktop()
    {
        long deadline = Environment.TickCount64 + 60_000;
        while (Environment.TickCount64 < deadline)
        {
            try
            {
                using var probe = new Bitmap(1, 1);
                using var g = Graphics.FromImage(probe);
                g.CopyFromScreen(0, 0, 0, 0, new Size(1, 1));
                if (FindWindow("Shell_TrayWnd", null) != IntPtr.Zero) return true;
            }
            catch (System.ComponentModel.Win32Exception) { }
            Thread.Sleep(250);
        }
        return false;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr FindWindow(string cls, string? title);

    [DllImport("kernel32.dll")] static extern bool GetNamedPipeClientProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out int pid);
    [DllImport("kernel32.dll")] static extern bool PeekNamedPipe(Microsoft.Win32.SafeHandles.SafePipeHandle pipe,
        nint buffer, uint size, nint read, nint available, nint remaining);
}
