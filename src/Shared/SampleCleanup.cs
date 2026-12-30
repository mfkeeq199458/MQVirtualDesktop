using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace MQVirtualDesktop;

/// <summary>只接受本轮已结束的测试实例。先核对全部样本和临时资料目录，最后逐项删除，绝不递归删除目录。</summary>
static class SampleCleanup
{
    internal const int MaxDocumentBytes = 4 * 1024 * 1024;

    // 拒绝回收与拒绝关闭任务有不同的处置方式。只输出失败位置，不输出文件名、路径或数据。
    static void Require(bool ok, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!ok) throw new InvalidOperationException(L.Format("SampleCheckFailed", line));
    }

    internal static void CheckPath(string root, string path)
    {
        Require(Path.GetFullPath(root) == root && Path.GetFullPath(path) == path &&
            path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal));
        for (string? item = path; ; item = Path.GetDirectoryName(item))
        {
            if (item == null || File.GetAttributes(item).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException(L.Get("TestUnowned"));
            if (item == root) break;
        }
        Require(!File.GetAttributes(Path.GetDirectoryName(root)!).HasFlag(FileAttributes.ReparsePoint));
    }

    internal static void Check(string launch, int host, long started, bool rotation, IReadOnlyDictionary<string, string> samples,
        IReadOnlyDictionary<string, byte[]> documents, bool clean)
    {
        using var guard = new Mutex(true, Common.HostMutex, out bool free);
        using var self = Process.GetCurrentProcess();
        Require(free && started > 0 && host > 0);
        DateTime ended = File.GetLastWriteTimeUtc(Common.State.FilePath);
        void VerifyHost()
        {
            var state = Common.State.Read();
            Require(Common.NoChild());
            Require(!Common.SeatReserved());
            Require(!HostState.IsAlive(state));
            Require((bool?)state?["testing"] == true && (bool?)state["rotation"] == rotation && (string?)state["state"] == "ended" &&
                (string?)state["launchId"] == launch && (int?)state["pid"] == host && (long?)state["started"] == started &&
                (int?)state["parentSession"] == self.SessionId && (int?)state["childSession"] == -1);
            Require(File.GetLastWriteTimeUtc(Common.State.FilePath) == ended);
        }
        VerifyHost();
        var inventory = Inspect(launch, started, ended, rotation, samples, documents);
        VerifyHost();
        if (clean) inventory.Remove();
        else inventory.Validate();
    }

    internal sealed class Inventory(string root)
    {
        internal readonly List<FileInfo> Files = [];
        internal readonly List<DirectoryInfo> Folders = [];

        internal readonly Dictionary<string, byte[]> Seals = new(StringComparer.Ordinal);

        void Match(FileInfo file)
        {
            CheckPath(root, file.FullName);
            var fresh = new FileInfo(file.FullName);
            Require(fresh.Exists && file.Length == fresh.Length && file.LastWriteTimeUtc == fresh.LastWriteTimeUtc &&
                file.CreationTimeUtc == fresh.CreationTimeUtc && !fresh.IsReadOnly);
            if (!Seals.TryGetValue(file.FullName, out var expected)) return;
            using var input = fresh.OpenRead();
            Require(input.Length == file.Length && SHA256.HashData(input).AsSpan().SequenceEqual(expected));
        }

        internal void Validate()
        {
            // 所有目录都先核对清单，不能只凭时间戳判断是否有新文件。
            var names = Files.Select(f => f.FullName).Concat(Folders.Select(d => d.FullName)).ToHashSet(StringComparer.Ordinal);
            Require(names.Remove(root));
            foreach (var dir in Folders)
            {
                if (dir.FullName != root) CheckPath(root, dir.FullName);
                var fresh = new DirectoryInfo(dir.FullName);
                Require(fresh.Exists && !fresh.Attributes.HasFlag(FileAttributes.ReparsePoint) &&
                    fresh.CreationTimeUtc == dir.CreationTimeUtc && fresh.LastWriteTimeUtc == dir.LastWriteTimeUtc);
                foreach (var path in Directory.EnumerateFileSystemEntries(dir.FullName)) Require(names.Remove(path));
            }
            Require(names.Count == 0);
            foreach (var file in Files) Match(file);
        }

        internal void Remove()
        {
            Validate();
            foreach (var file in Files) { Match(file); file.Delete(); }
            foreach (var dir in Folders)
            {
                if (dir.FullName != root) CheckPath(root, dir.FullName);
                else Require(!File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint));
                dir.Delete(recursive: false);
            }
            Require(!Directory.Exists(root));
        }
    }

    internal static Inventory Inspect(string launch, long started, DateTime ended, bool rotation,
        IReadOnlyDictionary<string, string> samples, IReadOnlyDictionary<string, byte[]> documents)
    {
        var root = new DirectoryInfo(TestSamples.Root(launch));
        var inventory = new Inventory(root.FullName);
        Require(root.Parent!.Exists && !root.Parent.Attributes.HasFlag(FileAttributes.ReparsePoint) &&
            started > 0 && samples.Count is > 0 and <= 3);
        void Visit(FileSystemInfo item, int depth)
        {
            // 枚举返回的目录项时间可能已缓存。建清单与删除前复查都按完整路径取当前属性。
            item.Refresh();
            Require(depth <= 32 && item.Exists && !item.Attributes.HasFlag(FileAttributes.ReparsePoint));
            Require(item.CreationTimeUtc.Ticks >= started && item.LastWriteTimeUtc <= ended);
            Require(item.FullName == root.FullName || item.FullName.StartsWith(root.FullName + Path.DirectorySeparatorChar, StringComparison.Ordinal));
            if (item is DirectoryInfo folder)
            {
                foreach (var child in folder.EnumerateFileSystemInfos()) Visit(child, depth + 1);
                inventory.Folders.Add(folder);
            }
            else inventory.Files.Add((FileInfo)item);
        }
        Visit(root, 0);
        void Exact(string path, string text)
        {
            var expected = Encoding.UTF8.GetBytes(text);
            Require(new FileInfo(path).Length == expected.Length && File.ReadAllBytes(path).AsSpan().SequenceEqual(expected));
            inventory.Seals.Add(path, SHA256.HashData(expected));
        }
        bool browser = samples.Values.Contains("browser");
        Require(root.GetFileSystemInfos().Length == (browser ? rotation ? 2 : 3 : samples.Count));
        foreach (var (key, type) in samples)
        {
            Require(Guid.TryParseExact(key, "N", out var id) && id != Guid.Empty && id.ToString("N") == key);
            var sample = new DirectoryInfo(Path.Combine(root.FullName, key));
            if (type == "folder")
            {
                Require(!rotation && samples.Count is 1 or 2 && samples.Values.All(v => v == "folder") &&
                    sample.GetFileSystemInfos().Length == 2);
                foreach (var folderName in new[] { "Other", "Selected" })
                    Require(new DirectoryInfo(Path.Combine(sample.FullName, folderName)).GetFileSystemInfos().Length == 0);
                continue;
            }
            if (type == "browser")
            {
                var profiles = new DirectoryInfo(Path.Combine(root.FullName, "profiles"));
                var parent = new DirectoryInfo(Path.Combine(root.FullName, "parent"));
                Require(samples.Count == 1 && profiles.GetFileSystemInfos() is [DirectoryInfo profile] &&
                    profile.Name == "chrome-" + key && Directory.Exists(Path.Combine(profile.FullName, "Default")));
                if (!rotation) Require(parent.Exists && File.Exists(Path.Combine(parent.FullName, "Local State")) &&
                    Directory.Exists(Path.Combine(parent.FullName, "Default")));
                string export = Path.Combine(sample.FullName, $"MQVD-{key}.txt");
                bool exported = File.Exists(export);
                Require(sample.GetFileSystemInfos().Length == (exported ? 2 : 1) && (exported || !rotation));
                Exact(Path.Combine(sample.FullName, "sample.html"), TestSamples.BrowserPage(key));
                if (exported) Exact(export, rotation ? TestSamples.WorkspaceExport(key) : key + ",Test042,1");
                continue;
            }
            Require(!rotation && !browser && type is "word" or "sheet" && documents.ContainsKey(key));
            string name = TestSamples.SampleName(launch, type == "sheet");
            Require(sample.GetFileSystemInfos() is [FileInfo entry] && entry.Name == name &&
                entry.Length is > 0 and <= MaxDocumentBytes);
            using var stream = File.OpenRead(Path.Combine(sample.FullName, name));
            var hash = SHA256.HashData(stream);
            Require(hash.AsSpan().SequenceEqual(documents[key]));
            inventory.Seals.Add(stream.Name, hash);
        }
        return inventory;
    }
}
