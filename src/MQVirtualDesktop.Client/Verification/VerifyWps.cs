using System.Diagnostics;
using System.Text.Json.Nodes;

namespace MQVirtualDesktop;

static partial class VerifyTools
{
    // 每次只打开一份无宏副本，不代答弹窗，不保存或更改 WPS 配置。
    public static int Wps(bool sheet)
    {
        string app = sheet ? "et" : "wps";
        _ = InstalledApplications.Executable(app + ".exe");
        void RequireFree()
        {
            foreach (var name in new[] { "wps", "et", "wpp", "wpsoffice" })
            {
                var live = Process.GetProcessesByName(name);
                foreach (var process in live) process.Dispose();
                Require(live.Length == 0, "existing office instance " + name);
            }
        }
        RequireFree();
        using var run = new TestRun("--single --exclusive");
        RequireFree();
        var root = run.PrepareSamples();
        run.KeepForReview = true;
        var (client, pid, key) = run.Connect(app);
        Console.WriteLine($"WPS launch={client.StartState}");
        string title = Path.GetFileNameWithoutExtension(TestSamples.SampleName((string)run.Original["launchId"]!, sheet));
        string marker = "MQ" + key[..7];
        var ready = client.Call("wait_window", new() { ["state"] = "responsive", ["query"] = title, ["timeout"] = 14000 });
        if ((bool?)ready["matched"] != true)
        {
            var windows = client.Call("list_windows")["windows"]!.AsArray();
            Console.WriteLine("WPS test window classes: " + string.Join(", ", windows.Select(w => (string?)w?["className"])));
            throw new InvalidOperationException("WPS test window unavailable");
        }
        using var host = Process.GetProcessById(pid);
        JsonObject Check(bool home = false)
        {
            var visible = client.Call("list_windows");
            Require((bool?)visible["truncated"] == false, "incomplete WPS windows");
            var list = visible["windows"]!.AsArray();
            var main = list.OfType<JsonObject>().Where(w => (bool?)w["ownedPopup"] == false).ToList();
            Require(main.Count == 1, "unexpected WPS top-level windows " + main.Count);
            var item = main[0];
            foreach (var popup in list.OfType<JsonObject>().Where(w => w != item))
            {
                using var owner = Process.GetProcessById((int)popup["pid"]!);
                Require((bool?)popup["ownedPopup"] == true && (bool?)popup["foreground"] == false &&
                    (string?)popup["className"] == "Qt5QWindowIcon" &&
                    (!home || owner.Id == pid && string.IsNullOrEmpty((string?)popup["title"])) &&
                    owner.SessionId == (int)run.Original["childSession"]! &&
                    owner.StartTime.ToUniversalTime().Ticks >= (long)run.Original["started"]! &&
                    InstalledApplications.WpsProcess(owner.MainModule?.FileName, app + ".exe"), "unexpected WPS popup");
            }
            Require((string?)item["title"] is { } caption &&
                (home ? caption is "WPS Office" or "WPS" or "WPS 表格" or "WPS 文字" : caption.Contains(title, StringComparison.Ordinal)) &&
                !host.HasExited && (string?)item["className"] == (sheet ? "XLMAIN" : "OpusApp") &&
                (int?)item["pid"] == pid && (bool?)item["foreground"] == true && (bool?)item["enabled"] == true,
                "unexpected WPS window");
            using var p = Process.GetProcessById(pid);
            Require(p.SessionId == (int)run.Original["childSession"]! &&
                p.StartTime.ToUniversalTime().Ticks >= (long)run.Original["started"]! &&
                InstalledApplications.WpsProcess(p.MainModule?.FileName, app + ".exe"), "WPS process mismatch");
            return item;
        }
        var first = Check();
        Console.WriteLine($"WPS test window class={first["className"]}");
        client.Call("key", new() { ["keys"] = sheet ? "ctrl+home shift+down" : "ctrl+a" });
        var result = client.Call("inspect", new() { ["window"] = (string)Check()["window"]!,
            ["document"] = true, ["maxElements"] = 48 });
        var excerpt = result["document"]!.AsObject();
        Require(!excerpt.ContainsKey("_view"), "internal WPS identity exposed");
        Console.WriteLine($"WPS kind={excerpt["kind"]} reason={excerpt["reason"]} truncated={excerpt["truncated"]}");
        bool matched = sheet ? excerpt["cells"] is JsonArray { Count: 2 } rows &&
            (string?)rows[0]?[0] == marker && (string?)rows[1]?[0] == "Second" : ((string?)excerpt["text"])?.Trim() == marker;
        if (sheet)
        {
            Check();
            client.Call("key", new() { ["keys"] = "ctrl+home" });
        }
        Check();
        client.Call("key", new() { ["keys"] = "alt+f4" });
        // 一体化版本可保留空首页。只在已关闭本轮副本、原进程仍在且文档与视图计数都为零时接受。
        bool Closed() => client.Call("list_windows")["windows"] is JsonArray { Count: 0 };
        if (!SpinWait.SpinUntil(Closed, 4400))
        {
            string folder = Path.Combine(root, key);
            string path = Path.Combine(folder, TestSamples.SampleName((string)run.Original["launchId"]!, sheet));
            SampleCleanup.CheckPath(root, path);
            Require(Directory.GetFileSystemEntries(folder).Length == 1, "WPS file still in use");
            using var unlocked = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);
            var home = Check(home: true);
            Require((bool?)client.Call("test_wps_idle", new() { ["window"] = (string?)home["window"] })["empty"] == true,
                "WPS document still open");
            Check(home: true);
            Console.WriteLine("Verified empty WPS home, zero documents and views, exclusive file access");
        }
        run.SealDocument(key, stream => Require(DocumentText(stream, sheet) == (sheet ? marker + "\nSecond" : marker),
            "WPS changed the sample"));
        run.KeepForReview = false;
        Require(matched && (bool?)excerpt["truncated"] == false, "WPS selection could not be verified");
        Console.WriteLine("WPS selection and original sample verified");
        return 0;
    }
}
