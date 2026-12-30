using MQVirtualDesktop;

static class AgentSettingsChecks
{
    public static void Run()
    {
        var folder = Directory.CreateTempSubdirectory("MQAgent-");
        try
        {
            const string exe = "C:/MQ/MQVirtualDesktop.exe";
            const string entry = """
                "mqvirtualdesktop":{"command":"C:/MQ/MQVirtualDesktop.exe","args":["mcp"]}
                """;
            const string generic = "{\"mcpServers\":{" + entry + "}}";
            const string openCode = """
                {"mcp":{"servers":{"mqvirtualdesktop":{"type":"local","command":["C:/MQ/MQVirtualDesktop.exe","mcp"]}}}}
                """;
            const string codex = "[mcp_servers.mqvirtualdesktop]\ncommand = 'C:/MQ/MQVirtualDesktop.exe'\nargs = [\"mcp\", \"--codex\"]";
            string file = Path.Combine(folder.FullName, "settings.json");
            foreach (var (format, template, other) in new[] { (2, openCode, generic), (0, generic, openCode) })
            {
                File.WriteAllText(file, other);
                try { _ = new AgentSettings(file, template, exe, format); throw new TestFailureException("选错模板仍允许写入"); }
                catch (InvalidDataException) { }
                if (File.ReadAllText(file) != other) throw new TestFailureException("检测时修改了其他客户端配置");
            }
            foreach (var (format, template, before) in new[]
            {
                (0, generic, "\uFEFF{\"mcpServers\":{/*保留*/\"other\":{\"n\":12345678901234567890},},\"key\":true}"),
                (2, openCode, "{\"mcp\":{\"servers\":{ // keep\n \"other\":{} }}}"),
                (3, codex, "[projects.'中文']\r\ntrust_level = \"trusted\"\r\n[mcp_servers.mqvirtualdesktop-test]\r\ncommand = 'other'\r\n")
            })
            {
                File.WriteAllText(file, before);
                var add = new AgentSettings(file, template, exe, format);
                if (add.Present) throw new TestFailureException("误认其他服务");
                add.Apply();
                if (add.Backup == null || System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(add.Backup)) != before)
                    throw new TestFailureException("备份未保留被替换的文件");
                var remove = new AgentSettings(file, template, exe, format);
                if (!remove.Present) throw new TestFailureException("未识别新增条目");
                remove.Apply();
                if (System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(file)) != before)
                    throw new TestFailureException("移除时修改了其他配置");
            }

            File.WriteAllText(file, "{\"mcpServers\":{\"other\":{}, /*,*/" + entry + "}}");
            new AgentSettings(file, generic, exe, 0).Apply();
            if (File.ReadAllText(file) != "{\"mcpServers\":{\"other\":{} /*,*/}}")
                throw new TestFailureException("末尾条目移除错误");
            var stale = new AgentSettings(file, generic, exe, 0);
            File.WriteAllText(file, "{}");
            try { stale.Apply(); throw new TestFailureException("覆盖并发修改"); }
            catch (IOException) { }
            if (File.ReadAllText(file) != "{}") throw new TestFailureException("原始内容已更改");
            foreach (var (format, template) in new[] { (0, generic), (2, openCode), (3, codex) })
            {
                const string old = "D:/old/MQVirtualDesktop.exe";
                File.WriteAllText(file, template.Replace(exe, old));
                var update = new AgentSettings(file, template, exe, format);
                if (update.OtherPath != old || !update.Present) throw new TestFailureException("未识别其他安装目录");
                update.Apply();
                var current = new AgentSettings(file, template, exe, format);
                if (current.NeedsUpdate || !current.Present || File.ReadAllText(file).Contains(old))
                    throw new TestFailureException("路径更新失败");
            }
            const string prefix = "note = '''keep\n[mcp_servers.mqvirtualdesktop]\n'''\n[mcp_servers]\n";
            File.WriteAllText(file, prefix + codex.Split("args =")[0] +
                "args = [\n 'mcp', # note\n '--codex',\n]\nenabled = true\n[mcp_servers.mqvirtualdesktop.env]\nVAR = 'test'\n");
            var complex = new AgentSettings(file, codex, exe, 3);
            if (!complex.Present || complex.NeedsUpdate) throw new TestFailureException("未识别多行参数");
            complex.Apply();
            if (File.ReadAllText(file) != prefix) throw new TestFailureException("误删其他 TOML 内容");
            string shared = generic.Replace("[\"mcp\"]", "[\"mcp\",\"--shared\"]").Replace(exe, "D:/old/MQVirtualDesktop.exe");
            File.WriteAllText(file, shared);
            var moved = new AgentSettings(file, generic, exe, 0);
            moved.Apply();
            if (!new AgentSettings(file, generic, exe, 0).Shared) throw new TestFailureException("更新路径丢失共享参数");
            new AgentPreferences(2, new() { [2] = file }).Save(folder.FullName);
            var prefs = AgentPreferences.Load(folder.FullName);
            if (prefs.Format != 2 || prefs.Files[2] != file) throw new TestFailureException("未恢复配置路径");
            new AgentPreferences(1, new() { [1] = Path.Combine(folder.FullName, "old.json"), [2] = file }).Save(folder.FullName);
            var migrated = AgentPreferences.Load(folder.FullName);
            if (migrated.Format != 0 || migrated.Files.Count != 1 || migrated.Files[2] != file)
                throw new TestFailureException("停用模板的旧配置串用");
            try { _ = new AgentSettings(file, generic, exe, 1); throw new TestFailureException("接受已停用的模板"); }
            catch (InvalidDataException) { }
            File.WriteAllText(file, generic.Replace(exe, "other.exe"));
            try { _ = new AgentSettings(file, generic, exe, 0); throw new TestFailureException("误认同名服务"); }
            catch (InvalidDataException) { }
        }
        finally { folder.Delete(true); }
    }
}
