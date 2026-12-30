using MQVirtualDesktop;
using System.Diagnostics;

/// <summary>受保护注销拒绝后，仅复查最后一次已结束的网页或轮转下载用例。测试工程不随产品发布。</summary>
static class WorkspaceSamples
{
    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    static extern uint GetShortPathName(string path, System.Text.StringBuilder result, uint length);

    static void Require(bool ok)
    {
        if (!ok) throw new InvalidOperationException("不符合本次已结束的测试实例、下载样本或目录结构。保留现场。");
    }

    public static void Run()
    {
        static void Refused(Action action)
        {
            try { action(); }
            catch (InvalidOperationException) { return; }
            catch (IOException) { return; }
            throw new InvalidOperationException("未拒绝归属不符的测试文件。");
        }
        string launch = Guid.NewGuid().ToString("N"), key = Guid.NewGuid().ToString("N");
        string root = TestSamples.Root(launch), sample = Path.Combine(root, key);
        string file = Path.Combine(sample, TestSamples.SampleName(launch, false));
        string extra = Path.Combine(root, "other.txt"), alias = Path.Combine(root, "alias");
        string profiles = Path.Combine(root, "profiles"), child = Path.Combine(profiles, "chrome-" + key);
        string page = Path.Combine(sample, "sample.html"), download = Path.Combine(sample, "MQVD-" + key + ".txt");
        long started = DateTime.UtcNow.AddSeconds(-1).Ticks;
        var created = new Dictionary<string, string> { [key] = "word" };
        var documents = new Dictionary<string, byte[]> { [key] = System.Security.Cryptography.SHA256.HashData("saved"u8) };
        SampleCleanup.Inventory CheckSet(bool rotation = false, DateTime? end = null) =>
            SampleCleanup.Inspect(launch, started, end ?? DateTime.UtcNow.AddSeconds(1), rotation, created, documents);
        Require(!Directory.Exists(root));
        Directory.CreateDirectory(sample);
        try
        {
            File.WriteAllText(file, "saved");
            var initial = CheckSet();
            Refused(() => SampleCleanup.CheckPath(root, Path.GetDirectoryName(root)!));
            Refused(() => CheckSet(end: DateTime.UtcNow.AddMinutes(-1)));
            File.WriteAllText(extra, "other");
            Refused(() => CheckSet());
            Require(File.ReadAllText(file) == "saved" && File.ReadAllText(extra) == "other");
            File.Delete(extra);
            // 时间戳恢复为原值也不能掩盖清单变化或同长度写入。
            var beforeExtra = CheckSet();
            var rootTime = Directory.GetLastWriteTimeUtc(root);
            File.WriteAllText(extra, "late");
            Directory.SetLastWriteTimeUtc(root, rootTime);
            Refused(beforeExtra.Remove);
            Require(File.Exists(file) && File.Exists(extra));
            File.Delete(extra);
            var beforeWrite = CheckSet();
            var savedTime = File.GetLastWriteTimeUtc(file);
            File.WriteAllText(file, "other");
            File.SetLastWriteTimeUtc(file, savedTime);
            Refused(beforeWrite.Remove);
            Require(File.ReadAllText(file) == "other");
            Refused(() => CheckSet());
            File.WriteAllText(file, "changed-late");
            Refused(initial.Remove);
            Require(File.ReadAllText(file) == "changed-late");
            bool linked = false;
            try { Directory.CreateSymbolicLink(alias, sample); linked = true; }
            catch (UnauthorizedAccessException) { }
            catch (IOException) { }
            if (linked)
            {
                Refused(() => SampleCleanup.CheckPath(root, Path.Combine(alias, Path.GetFileName(file))));
                try { FolderWindow.Local(alias); throw new InvalidOperationException("错误接受目录链接"); }
                catch (ArgumentException) { }
                Refused(() => CheckSet());
                Directory.Delete(alias);
            }
            File.Delete(file);
            created[key] = "folder";
            var selected = Directory.CreateDirectory(Path.Combine(sample, "Selected"));
            var other = Directory.CreateDirectory(Path.Combine(sample, "Other"));
            try
            {
                Require(FolderWindow.Local(sample + "\\") == sample && FolderWindow.Local(other.FullName, sample) == other.FullName);
                var shortName = new System.Text.StringBuilder(2048);
                var count = GetShortPathName(sample, shortName, (uint)shortName.Capacity);
                if (count > 0 && count < shortName.Capacity)
                    Require(string.Equals(FolderWindow.Local(shortName.ToString()), sample, StringComparison.OrdinalIgnoreCase));
                foreach (var path in new[] { root, sample + "-sibling", @"\\server.invalid\share", @"\\?\" + sample,
                    @"C:relative", sample + "\\..", sample + "\\.", sample + "\"", selected.FullName + ":stream" })
                {
                    try { FolderWindow.Local(path, sample); throw new InvalidOperationException("错误接受文件夹路径"); }
                    catch (ArgumentException) { }
                }
                var empty = CheckSet();
                File.WriteAllText(file, "foreign");
                Refused(() => CheckSet());
                Refused(empty.Remove);
                Require(File.ReadAllText(file) == "foreign");
                File.Delete(file);
                CheckSet().Validate();
                string adjacent = Guid.NewGuid().ToString("N");
                var next = Directory.CreateDirectory(Path.Combine(root, adjacent));
                var first = next.CreateSubdirectory("Selected");
                var second = next.CreateSubdirectory("Other");
                try
                {
                    Refused(() => CheckSet());
                    created.Add(adjacent, "folder");
                    CheckSet().Validate();
                    Refused(() => CheckSet(true));
                    created[adjacent] = "sheet";
                    Refused(() => CheckSet());
                }
                finally { created.Remove(adjacent); first.Delete(); second.Delete(); next.Delete(); }
            }
            finally { selected.Delete(); other.Delete(); }
            created[key] = "browser";
            Directory.CreateDirectory(Path.Combine(child, "Default"));
            File.WriteAllText(page, TestSamples.BrowserPage(key));
            Refused(() => CheckSet(true));
            File.WriteAllText(download, "foreign");
            Refused(() => CheckSet(true));
            File.WriteAllText(download, key + ",,0");
            Refused(() => CheckSet(true));
            File.WriteAllText(download, TestSamples.WorkspaceExport(key));
            var verified = CheckSet(true);
            File.AppendAllText(download, "changed");
            Refused(verified.Remove);
            Require(File.Exists(page) && File.Exists(download));
            File.WriteAllText(download, TestSamples.WorkspaceExport(key));
            CheckSet(true).Remove();
            Require(!Directory.Exists(root));
            Console.WriteLine($"样本归属、额外文件、文档摘要、过期目录、网页下载与迟到修改通过。重解析点实测={linked}");
        }
        finally
        {
            if (Directory.Exists(alias) && File.GetAttributes(alias).HasFlag(FileAttributes.ReparsePoint)) Directory.Delete(alias);
            foreach (var path in new[] { extra, file, page, download }) if (File.Exists(path)) File.Delete(path);
            foreach (var path in new[] { Path.Combine(child, "Default"), child, profiles, sample, root })
                if (Directory.Exists(path)) Directory.Delete(path);
        }
    }

    // 仅供异常收尾。在核验副本后且注销被外窗拦截时，使用原检查输出的完整摘要。
    internal static void Documents(string launch, int host, long started, string[] values, bool clean)
    {
        foreach (var name in new[] { "WINWORD", "EXCEL", "wps", "et", "wpp", "wpsoffice" })
        {
            var processes = Process.GetProcessesByName(name);
            foreach (var p in processes) p.Dispose();
            Require(processes.Length == 0);
        }
        var types = new Dictionary<string, string>();
        var hashes = new Dictionary<string, byte[]>();
        Require(values.Length is 3 or 6 or 9);
        foreach (var triple in values.Chunk(3))
        {
            Require(triple[0] is "word" or "sheet" && triple[2].Length == 64);
            types.Add(triple[1], triple[0]);
            hashes.Add(triple[1], Convert.FromHexString(triple[2]));
        }
        SampleCleanup.Check(launch, host, started, false, types, hashes, clean);
        Console.WriteLine(clean ? "已逐项清理经核验的文档与空目录。" : "文档归属、结束状态与摘要核验通过。");
    }

    public static void Check(string launch, string task, int host, long started, bool clean, bool rotation = true)
    {
        var running = Process.GetProcessesByName("chrome");
        foreach (var process in running) process.Dispose();
        Require(running.Length == 0);
        SampleCleanup.Check(launch, host, started, rotation, new Dictionary<string, string> { [task] = "browser" },
            new Dictionary<string, byte[]>(), clean);
        Console.WriteLine(clean ? "已逐项清理本次文件及空目录。" : "已核验网页用例、资料目录与导出状态。");
    }
}
