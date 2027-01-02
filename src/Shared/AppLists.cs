using System.Text.Json;

namespace MQVirtualDesktop;

internal sealed record AppLists(AllowedApps.Item[] Allow, AppLists.Blocked[] Block)
{
    internal sealed record Blocked(string Name, string? Exe = null);
    // 合并后的 JSON 还包含黑名单和缩进，预留旧名单迁移及字符转义空间。
    const int MaxBytes = 1024 * 1024;
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.General)
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true
    };

    internal static string ProcessFile(string input)
    {
        string name = input.Trim();
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        if (name.Length is 0 or > 255 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new InvalidDataException(L.Get("BlocklistInvalid"));
        return name + ".exe";
    }

    // 允许另一个窗口在读取期间原子替换文件。只有文件确实不存在时才回退到旧配置。
    static FileStream? Open(string file, int limit = MaxBytes)
    {
        try
        {
            var stream = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            try
            {
                if (stream.Length > limit) throw new InvalidDataException(L.Get("AppListsInvalid"));
                return stream;
            }
            catch { stream.Dispose(); throw; }
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    static IEnumerable<string> Lines(Stream stream)
    {
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is string line)
            if (!string.IsNullOrWhiteSpace(line)) yield return line;
    }

    internal static AppLists Read(string? directory = null)
    {
        directory ??= Common.DataDir;
        var file = Path.Combine(directory, "apps.json");
        AppLists? lists;
        try
        {
            using var current = Open(file);
            if (current != null)
                lists = JsonSerializer.Deserialize<AppLists>(current, Json);
            else
            {
                // 旧配置只读，首次编辑任一名单时一并保存。
                using var allow = Open(Path.Combine(directory, "allowed-apps.json"), 65536);
                using var block = Open(Path.Combine(directory, "blocked-apps.txt"));
                lists = new(allow == null ? [] : JsonSerializer.Deserialize<AllowedApps.Item[]>(allow, Json)!,
                    block == null ? [] : Lines(block).Select(ProcessFile)
                        .Distinct(StringComparer.OrdinalIgnoreCase).Select(n => new Blocked(n)).ToArray());
            }
        }
        catch (JsonException e) { throw new InvalidDataException(L.Get("AppListsInvalid"), e); }
        if (lists?.Allow == null || lists.Block == null ||
            lists.Allow.Any(i => i == null || string.IsNullOrWhiteSpace(i.Exe)) ||
            lists.Block.Any(i => i == null || string.IsNullOrWhiteSpace(i.Name)))
            throw new InvalidDataException(L.Get("AppListsInvalid"));
        return lists with { Block = lists.Block.Select(i => i with { Name = ProcessFile(i.Name) }).ToArray() };
    }

    internal static HashSet<string> BlockedNames(string? directory = null) => Read(directory).Block
        .Select(i => Path.GetFileNameWithoutExtension(i.Name)).ToHashSet(StringComparer.OrdinalIgnoreCase);

    internal static void RequirePermitted(string exe, string? directory = null)
    {
        if (BlockedNames(directory).Contains(Path.GetFileNameWithoutExtension(exe)))
            throw new InvalidOperationException(L.Get("AppBlocked"));
    }

    internal AllowedApps.Item[] Items(bool blocked) => blocked
        ? Block.Select(i => new AllowedApps.Item(i.Exe ?? "") { BlockName = i.Name }).ToArray()
        : Allow;

    internal static void Update(bool blocked, AllowedApps.Item item, bool add, bool remove, bool auto,
        string? directory = null)
    {
        directory ??= Common.DataDir;
        Directory.CreateDirectory(directory);
        string file = Path.Combine(directory, "apps.json");
        using var mutex = new Mutex(false, @"Local\MQVirtualDesktop.AppLists");
        try { if (!mutex.WaitOne(2000)) throw new IOException(L.Get("AppChanged")); }
        catch (AbandonedMutexException) { }
        string tmp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var lists = Read(directory);
            var entries = lists.Items(blocked).ToList();
            if (!add && !entries.Contains(item)) throw new IOException(L.Get("AppChanged"));
            // 再次按名称添加时保留选文件时记录的图标路径。
            if (blocked && add && item.Exe.Length == 0 &&
                entries.Any(i => string.Equals(i.BlockName, item.BlockName, StringComparison.OrdinalIgnoreCase))) return;
            entries.RemoveAll(i => string.Equals(blocked ? i.BlockName : i.Exe,
                blocked ? item.BlockName : item.Exe, StringComparison.OrdinalIgnoreCase));
            if (!remove) entries.Add(item with { Auto = !blocked && auto });
            lists = blocked
                ? lists with { Block = entries.Select(i => new Blocked(ProcessFile(i.BlockName!), i.Exe)).ToArray() }
                : lists with { Allow = entries.ToArray() };
            var bytes = JsonSerializer.SerializeToUtf8Bytes(lists, Json);
            if (bytes.Length > MaxBytes) throw new InvalidDataException(L.Get("AppListsInvalid"));
            File.WriteAllBytes(tmp, bytes);
            File.Move(tmp, file, true);
        }
        finally { mutex.ReleaseMutex(); File.Delete(tmp); }
    }
}
