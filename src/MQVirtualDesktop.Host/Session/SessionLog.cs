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

    // 复用进程快照检查黑名单，登录前和退出时只记日志。
    internal sealed class Watch(int parent)
    {
        HashSet<(int Session, int Id, string Name)>? previous;
        long next;
        internal void Sample(int? child, bool final = false, Func<bool>? sameLogin = null)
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
                            if (session == child)
                                current.Add((session, p.Id, p.ProcessName));
                        }
                        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                    }
                }
                if (previous != null)
                {
                    foreach (var p in current.Except(previous))
                        Write("child-start", child, p.Name, p.Id);
                }
                previous = current;
                if (!final && child is int id && sameLogin != null)
                {
                    HashSet<string> names;
                    try { names = AppLists.BlockedNames(); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                    {
                        Write("blocklist-read-failed", child);
                        return;
                    }
                    if (names.Count == 0) return;
                    foreach (var p in current)
                        if (AppBlocklist.Matches(names, parent, id, p.Session, p.Name))
                            AppBlocklist.Enforce(names, parent, id, p.Id, sameLogin);
                }
            }
            catch { Write("sample-failed", child); }
        }
    }
}
