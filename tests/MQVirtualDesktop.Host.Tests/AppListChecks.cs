using MQVirtualDesktop;

static class AppListChecks
{
    internal static void Run()
    {
        var dir = Directory.CreateTempSubdirectory();
        HashSet<string> names;
        try
        {
            File.WriteAllText(Path.Combine(dir.FullName, "blocked-apps.txt"), " sample.EXE\r\nSample\nother.app\n");
            File.WriteAllText(Path.Combine(dir.FullName, "allowed-apps.json"),
                """[{"Exe":"C:\\Demo.exe","Hash":"abc","Auto":true}]""");
            AppLists Read() => AppLists.Read(dir.FullName);
            var old = Read();
            names = AppLists.BlockedNames(dir.FullName);
            if (!old.Allow.Single().Auto || File.Exists(Path.Combine(dir.FullName, "apps.json")))
                throw new TestFailureException("读取旧名单时发生改写");
            var picked = new AllowedApps.Item(@"D:\Sample.exe") { BlockName = "Sample.exe" };
            AppLists.Update(true, picked, true, false, false, dir.FullName);
            AppLists.Update(true, new AllowedApps.Item("") { BlockName = "SAMPLE.exe" }, true, false, false, dir.FullName);
            File.WriteAllText(Path.Combine(dir.FullName, "blocked-apps.txt"), "obsolete");
            if (Read().Block.Length != 2 || !Read().Items(true).Contains(picked) || !Read().Allow.Single().Auto)
                throw new TestFailureException("迁移或按名称去重失败");
            AppLists.Update(false, old.Allow.Single(), false, false, false, dir.FullName);
            AppLists.Update(true, picked, false, true, false, dir.FullName);
            if (Read().Allow.Single().Auto || Read().Block.Single().Name != "other.app.exe")
                throw new TestFailureException("编辑一份名单覆盖了另一份名单");
            var rule = new AllowedApps.Item("") { BlockName = "DEMO.exe" };
            AppLists.Update(true, rule, true, false, false, dir.FullName);
            AppLists.Update(false, Read().Allow.Single(), false, false, true, dir.FullName);
            var auto = Read().Allow.Single(i => i.Auto);
            try { AppLists.RequirePermitted(auto.Exe, dir.FullName); throw new TestFailureException("白名单绕过黑名单"); }
            catch (InvalidOperationException ex) when (ex.Message == L.Get("AppBlocked")) { }
            AppLists.RequirePermitted(@"D:\Demo2.exe", dir.FullName);
            var path = Path.Combine(dir.FullName, "apps.json");
            var prior = File.ReadAllBytes(path);
            if (File.ReadAllText(path).Contains("\"hash\"", StringComparison.OrdinalIgnoreCase))
                throw new TestFailureException("新配置还在写入旧哈希字段");
            try
            {
                AppLists.Update(false, new AllowedApps.Item(new string('a', 1024 * 1024) + ".exe"), true, false, false, dir.FullName);
                throw new TestFailureException("保存了超大配置");
            }
            catch (InvalidDataException) { }
            if (!prior.SequenceEqual(File.ReadAllBytes(path))) throw new TestFailureException("保存失败覆盖原名单");
            File.WriteAllText(path, "{");
            try { AppLists.Update(true, rule, true, false, false, dir.FullName); throw new TestFailureException("损坏配置回退旧名单"); }
            catch (InvalidDataException) { }
            if (File.ReadAllText(path) != "{") throw new TestFailureException("损坏配置被覆盖");
        }
        finally { dir.Delete(true); }
        if (names.Count != 2 || !names.Contains("other.app") ||
            !AppBlocklist.Matches(names, 1, 2, 2, "SAMPLE") || AppBlocklist.Matches(names, 1, 2, 2, "sample1") ||
            AppBlocklist.Matches(names, 1, 2, 1, "sample") || AppBlocklist.Matches(names, 1, 1, 1, "sample") ||
            AppBlocklist.Matches(names, 1, 0, 0, "sample"))
            throw new TestFailureException("子会话黑名单匹配错误");
        try { AppLists.ProcessFile(@"C:\Apps\*.exe"); throw new TestFailureException("黑名单接受路径或通配符"); }
        catch (InvalidDataException) { }
    }
}
