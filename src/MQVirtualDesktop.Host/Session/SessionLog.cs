using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace MQVirtualDesktop;

// 只记事件、进程名和编号，不保存窗口标题、命令行、图像或输入。
static class SessionLog
{
    internal static string FileName => Path.Combine(Common.DataDir, "session.log");

    internal static void Write(string action, int? child = null, string? app = null, int? pid = null)
    {
        try
        {
            using var mutex = new Mutex(false, @"Local\MQVirtualDesktop.SessionLog");
            try { if (!mutex.WaitOne(50)) return; }
            catch (AbandonedMutexException) { }
            try
            {
                Directory.CreateDirectory(Common.DataDir);
                var file = new FileInfo(FileName);
                if (file.Exists && file.Length >= 1024 * 1024) File.Move(FileName, FileName + ".1", true);
                var row = JsonSerializer.Serialize(new { time = DateTimeOffset.Now, action, child, app, pid });
                File.AppendAllText(FileName, row + "\n", Encoding.UTF8);
            }
            finally { mutex.ReleaseMutex(); }
        }
        catch { /* 日志故障不能中断登录或注销。 */ }
    }

    // 对比启动前后两个会话的进程，不终止或重启用户应用。
    internal sealed class Watch(int parent)
    {
        internal bool Conflict { get; private set; }
        HashSet<(int Session, int Id, string Name)>? previous;
        long next;
        internal void Sample(int? child, bool final = false)
        {
            if (!final && Environment.TickCount64 < next) return;
            next = Environment.TickCount64 + 2500;
            var current = new HashSet<(int Session, int Id, string Name)>();
            try
            {
                foreach (var p in Process.GetProcesses())
                {
                    using (p)
                    {
                        try
                        {
                            int session = p.SessionId;
                            if (session == child || session == parent && IsWatched(p.ProcessName))
                                current.Add((session, p.Id, p.ProcessName));
                        }
                        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                    }
                }
                if (previous != null)
                {
                    foreach (string name in new[] { "DingTalk", "Raycast" })
                    {
                        if (!previous.Any(p => p.Session == parent && p.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) continue;
                        if (current.Any(p => p.Session == parent && p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) &&
                            !current.Any(p => p.Session == child && p.Name.Equals(name, StringComparison.OrdinalIgnoreCase))) continue;
                        if (!Conflict) Write("parent-conflict", child, name);
                        Conflict = true;
                    }
                    foreach (var p in previous.Except(current))
                        if (p.Session == parent) Write("parent-exit", child, p.Name, p.Id);
                    foreach (var p in current.Except(previous))
                        Write(p.Session == parent ? "parent-start" : "child-start", child, p.Name, p.Id);
                }
                previous = current;
            }
            catch { Write("sample-failed", child); }
        }
    }

    internal static bool IsWatched(string name) => name.Equals("DingTalk", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Raycast", StringComparison.OrdinalIgnoreCase);
}
