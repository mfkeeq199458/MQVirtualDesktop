using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MQVirtualDesktop;

/// <summary>宿主独占写入，客户端和代理可以并发读取。状态文件不能代替进程身份检查。</summary>
internal sealed class HostState(string directory)
{
    // 启动时的布局意向只在代理初始化时读取。运行中的实际模式以代理状态为准。
    public bool Adaptive { get; set; }
    public bool StartExclusive { get; set; }
    public bool StartRotation { get; set; }
    public string StartupApps { get; set; } = "checking";
    public bool CleanupOnly { get; set; }
    public string LaunchId { get; } = Guid.NewGuid().ToString("N");
    public int Connection { get; set; } = 1;
    public int ShutdownAttempt { get; set; }
    public int AgentPid { get; set; }
    public long AgentStarted { get; set; }
    public int? BoundChild { get; set; }
    public JsonObject Timing { get; } = new();
    public string FilePath { get; } = Path.Combine(directory, "host.json");

    public void Write(string state, string? detail, int width, int height)
    {
        using var current = Process.GetCurrentProcess();
        var o = new JsonObject
        {
            ["pid"] = Environment.ProcessId,
            ["started"] = current.StartTime.ToUniversalTime().Ticks,
            ["parentSession"] = current.SessionId,
            // 只发布本轮宿主已绑定的编号，避免管道在首次身份核验前认领临时查询结果。
            ["childSession"] = BoundChild ?? -1,
            ["launchId"] = LaunchId,
            ["connection"] = Connection,
            ["shutdownAttempt"] = ShutdownAttempt,
            ["agentPid"] = AgentPid,
            ["agentStarted"] = AgentStarted,
            ["timing"] = Timing.DeepClone(),
            ["rotation"] = StartRotation,
            ["cleanupOnly"] = CleanupOnly,
            ["startupApps"] = StartupApps,
            ["state"] = state,
            ["detail"] = detail,
            ["width"] = width,
            ["height"] = height,
            ["testing"] = Common.Testing,
            ["adaptive"] = Adaptive,
            ["startExclusive"] = StartExclusive,
            ["uiLanguage"] = L.Language,
        };
        Directory.CreateDirectory(directory);
        var tmp = FilePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(tmp, o.ToJsonString());
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    if (File.Exists(FilePath)) File.Replace(tmp, FilePath, null);
                    else File.Move(tmp, FilePath);
                    break;
                }
                catch (IOException) when (attempt < 8) { Thread.Sleep(2); }
            }
        }
        finally { File.Delete(tmp); }
    }

    public JsonObject? Read()
    {
        // 查询不建目录。Windows 替换文件期间可能短暂返回找不到文件或共享冲突。
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using var file = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                // 状态快照仅含少量元数据。拒绝过大、重复字段或指向其他文件的快照。
                if (file.Length is <= 0 or > 1048576 || (File.GetAttributes(FilePath) & FileAttributes.ReparsePoint) != 0)
                    return null;
                return JsonNode.Parse(file, documentOptions: new() { AllowDuplicateProperties = false }) as JsonObject;
            }
            catch (DirectoryNotFoundException) { return null; }
            catch (IOException) when (attempt < 8) { Thread.Sleep(2); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                return null;
            }
        }
    }

    public static bool IsAlive(JsonObject? st)
    {
        if (st is null) return false;
        try
        {
            using var p = Process.GetProcessById((int)st["pid"]!);
            return !p.HasExited && p.SessionId == (int?)st["parentSession"] &&
                p.StartTime.ToUniversalTime().Ticks == (long?)st["started"] &&
                string.Equals(p.MainModule?.FileName, Path.Combine(AppContext.BaseDirectory, "MQVirtualDesktop.Host.exe"), StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }
}
