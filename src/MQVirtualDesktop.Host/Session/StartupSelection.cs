using Microsoft.Win32;
using System.Security.Cryptography;
using System.Text.Json;

namespace MQVirtualDesktop;

/// <summary>仅在本次登录期间暂存用户选中的启动项。快照受当前 Windows 用户保护。</summary>
sealed class StartupSelection(IRunEntries run, string shortcuts, string directory)
{
    internal sealed record Item(string Name, RegistryValueKind Kind, string? Value, string? Hash)
    {
        public override string ToString() => (Hash == null ? "Run   " : ".lnk   ") + Name;
    }

    public static StartupSelection Current() => new(new RunEntries(Common.AutostartKey),
        Environment.GetFolderPath(Environment.SpecialFolder.Startup), Common.DataDir);
    string Journal => Path.Combine(directory, "startup.pending");
    // 快照丢失也不能把暂存中的快捷方式当作已恢复。
    public bool Pending => File.Exists(Journal) || Directory.Exists(Journal) ||
        Directory.Exists(directory) && Directory.EnumerateFiles(directory, "*.lnk.held").Any();
    static string Fingerprint(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException(L.Get("ChangedStartup"));
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    public IEnumerable<Item> Entries()
    {
        foreach (var entry in run.List()) yield return entry;
        if (!Directory.Exists(shortcuts)) yield break;
        foreach (var file in new DirectoryInfo(shortcuts).EnumerateFiles("*.lnk"))
            if (!file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                yield return new(file.Name, RegistryValueKind.None, null, Fingerprint(file.FullName));
    }

    (string path, string held) Paths(Item item)
    {
        if (Path.GetFileName(item.Name) != item.Name || !item.Name.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException();
        return (Path.Combine(shortcuts, item.Name), Path.Combine(directory, item.Name + ".held"));
    }

    public void Hold(Item[] selected)
    {
        if (selected.Length == 0) return;
        if (Pending) throw new InvalidOperationException(L.Get("PendingStartup"));
        var now = Entries().ToHashSet();
        if (selected.Distinct().Count() != selected.Length ||
            selected.Any(item => !now.Contains(item) || (item.Hash != null && File.Exists(Paths(item).held))))
            throw new InvalidOperationException(L.Get("ChangedStartup"));
        // 先记录即将操作的项。尚未处理的后续项目不能在中断后被当作已暂存。
        WriteJournal(selected[..1], replace: false);
        int applied = 0;
        try
        {
            foreach (var item in selected)
            {
                if (applied > 0) WriteJournal(selected[..(applied + 1)], replace: true);
                if (item.Hash == null)
                {
                    if (!run.Replace(item.Name, item.Kind, item.Value!, ""))
                        throw new InvalidOperationException(L.Get("ChangedStartup"));
                }
                else
                {
                    var (path, held) = Paths(item);
                    if (Fingerprint(path) != item.Hash) throw new InvalidOperationException(L.Get("ChangedStartup"));
                    File.Move(path, held);
                }
                applied++;
            }
        }
        catch
        {
            // 条件替换失败时，即使对方恰好写了空串，也不能覆盖该项。
            Restore(selected[..applied], partial: true);
            throw;
        }
    }

    const int MaxJournalBytes = 4 * 1024 * 1024;

    void WriteJournal(Item[] items, bool replace)
    {
        var bytes = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(items), null, DataProtectionScope.CurrentUser);
        if (bytes.Length > MaxJournalBytes) throw new InvalidDataException(L.Get("ChangedStartup"));
        string temp = Journal + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(bytes);
                file.Flush(true);
            }
            File.Move(temp, Journal, replace);
        }
        finally { File.Delete(temp); }
    }

    public bool Restore()
    {
        if (!File.Exists(Journal)) return !Pending;
        if ((File.GetAttributes(Journal) & FileAttributes.ReparsePoint) != 0 || new FileInfo(Journal).Length is <= 0 or > MaxJournalBytes)
            return false;
        var bytes = ProtectedData.Unprotect(File.ReadAllBytes(Journal), null, DataProtectionScope.CurrentUser);
        var selected = JsonSerializer.Deserialize<Item[]>(bytes) ?? throw new InvalidDataException();
        return Restore(selected, partial: false);
    }

    bool Restore(Item[] selected, bool partial)
    {
        var unresolved = new List<Item>();
        foreach (var item in selected)
        {
            try
            {
                if (item.Hash == null)
                {
                    // 外部修改和删除优先，不写回覆盖。
                    run.Replace(item.Name, item.Kind, "", item.Value!);
                    continue;
                }
                var (path, held) = Paths(item);
                if (!File.Exists(held))
                {
                    // 只有原件已按原样放回才能清除记录，同名外部文件必须留给用户处理。
                    if (!File.Exists(path) || Fingerprint(path) != item.Hash) unresolved.Add(item);
                    continue;
                }
                if (File.Exists(path) || Fingerprint(held) != item.Hash) { unresolved.Add(item); continue; }
                File.Move(held, path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                // 单个文件被占用时保留该项，其他已还原项目不得在下次重试时再次写入。
                unresolved.Add(item);
            }
        }
        // 冲突重试只处理尚未恢复的条目，避免把用户随后主动清空的 Run 项当作本次暂存。
        if (unresolved.Count == 0) File.Delete(Journal);
        else if (partial || unresolved.Count < selected.Length) WriteJournal(unresolved.ToArray(), replace: true);
        return unresolved.Count == 0 && !Pending;
    }
}
