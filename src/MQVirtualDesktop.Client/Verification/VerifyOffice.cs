using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json.Nodes;
using System.Xml.Linq;

namespace MQVirtualDesktop;

static partial class VerifyTools
{
    static string WordText(string file)
    {
        using var stream = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return DocumentText(stream);
    }

    static string DocumentText(Stream stream, bool sheet = false)
    {
        using var package = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        var part = package.GetEntry(sheet ? "xl/worksheets/sheet1.xml" : "word/document.xml");
        if (part == null || part.Length is <= 0 or > SampleCleanup.MaxDocumentBytes)
            throw new InvalidDataException(L.Get("TestUnowned"));
        using var xml = part.Open();
        XNamespace ns = "http://schemas.openxmlformats.org/" + (sheet ? "spreadsheetml" : "wordprocessingml") + "/2006/main";
        return string.Join(sheet ? "\n" : "", XDocument.Load(xml).Descendants(ns + "t").Select(n => n.Value));
    }

    internal static void RequireOfficeFree()
    {
        // 同名副本测试只在主机没有已运行的 Word / Excel 时进行，避免程序转交给用户实例。
        foreach (string app in new[] { "WINWORD", "EXCEL" })
        {
            var live = Process.GetProcessesByName(app);
            foreach (var process in live) process.Dispose();
            Require(live.Length == 0, "existing " + app);
        }

        using (var recovery = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
            @"Software\Microsoft\Office\16.0\Excel\Resiliency\DocumentRecovery"))
            Require(recovery == null || recovery.SubKeyCount == 0 && recovery.ValueCount == 0, "existing Excel recovery");
    }

    public static int Office(bool sheetOnly = false)
    {
        RequireOfficeFree();
        using var run = new TestRun("--quad");
        return Office(run, sheetOnly);
    }

    internal static int Office(TestRun run) => Office(run, false);

    static int Office(TestRun run, bool sheetOnly)
    {
        // 四区组合验收可能已运行数分钟。打开副本前再次确认没有用户实例。
        RequireOfficeFree();
        run.KeepForReview = true;
        string root = run.PrepareSamples(), launch = (string)run.Original["launchId"]!;
        string Word(string key) => Path.Combine(root, key, TestSamples.SampleName(launch, false));
        static string Mark(string key) => "MQ" + key[..7];

        string Window(TestRun.Connection client, int pid, bool sheet)
        {
            string file = Path.GetFileNameWithoutExtension(TestSamples.SampleName(launch, sheet));
            string kind = sheet ? "XLMAIN" : "OpusApp";
            var ready = client.Call("wait_window", new() { ["pid"] = pid, ["query"] = file,
                ["state"] = "responsive", ["timeout"] = 10500 });
            Require((bool?)ready["matched"] == true, "document unavailable " + kind + " " + client.StartState);
            JsonObject[] list = [];
            bool Ready()
            {
                list = client.Call("list_windows")["windows"]!.AsArray().OfType<JsonObject>().ToArray();
                return list.All(w => (bool?)w["ownedPopup"] == false && (bool?)w["enabled"] == true);
            }
            Require(SpinWait.SpinUntil(Ready, 3200), "unexpected office dialog");
            var matched = list.Where(w => (int?)w["pid"] == pid && (string?)w["className"] == kind &&
                (bool?)w["enabled"] == true && (string?)w["title"] is string title && title.Contains(file)).ToArray();
            Require(matched.Length == 1 && list.All(w => (int?)w["pid"] == pid &&
                (bool?)w["ownedPopup"] == false), "unexpected office windows " + kind + " count=" + list.Length);
            return (string)matched[0]["window"]!;
        }

        static JsonObject Excerpt(TestRun.Connection client, string window)
        {
            var read = client.Call("inspect", new() { ["window"] = window, ["document"] = true, ["maxElements"] = 32 });
            var excerpt = read["document"]!.AsObject();
            Console.WriteLine($"excerpt kind={excerpt["kind"]} reason={excerpt["reason"]} truncated={excerpt["truncated"]}");
            return excerpt;
        }

        try
        {
            void Exit(TestRun.Connection client, int pid, bool isSheet)
            {
                Window(client, pid, isSheet);
                client.Call("key", new() { ["keys"] = "alt+f4" });
                Require(SpinWait.SpinUntil(() => (int?)client.Call("capabilities")["activeProcesses"] == 0, 6000),
                    "office exit");
            }
            if (!sheetOnly)
            {
                var first = run.Connect("word");
                var second = run.Connect("word");
                var ids = new[] { first, second };
                foreach (var (client, pid, _) in ids)
                {
                    Window(client, pid, false);
                    client.Call("key", new() { ["keys"] = "ctrl+a" });
                }
                // 两份同名副本先分别全选。切向第二份后再读取第一份，禁止按当前活动文档读取。
                foreach (var (client, pid, key) in ids)
                {
                    var selected = Excerpt(client, Window(client, pid, false));
                    Require(((string?)selected["text"])?.Trim() == Mark(key) && (bool?)selected["truncated"] == false,
                        "word selection");
                }
                Console.WriteLine("Two independent Word selections matched the correct documents");
                foreach (var (client, pid, key) in ids)
                {
                    var file = Word(key);
                    Require(WordText(file) == Mark(key), "wrong source");
                    Window(client, pid, false);
                    client.Call("key", new() { ["keys"] = "ctrl+a" });
                    Require(((string?)Excerpt(client, Window(client, pid, false))["text"])?.Trim() == Mark(key), "selection changed");
                    string marker = "Saved" + Mark(key);
                    client.Call("type", new() { ["text"] = marker });
                    client.Call("key", new() { ["keys"] = "ctrl+s" });
                    Require(SpinWait.SpinUntil(() =>
                    {
                        try { return WordText(file) == marker; }
                        catch (Exception e) when (e is IOException or InvalidDataException) { return false; }
                    }, 6500), "saved body");
                }
                Require(ids.All(t => WordText(Word(t.Key)) == "Saved" + Mark(t.Key)), "cross document save");
                Console.WriteLine("Both saved copies verified via their individual document.xml");
                foreach (var (client, pid, key) in ids)
                {
                    Exit(client, pid, false);
                    run.SealDocument(key, stream => Require(DocumentText(stream) == "Saved" + Mark(key), "closed document"));
                }
            }
            var sheet = run.Connect("sheet");
            Window(sheet.Client, sheet.Pid, true);
            sheet.Client.Call("key", new() { ["keys"] = "ctrl+home shift+down" });
            var cells = Excerpt(sheet.Client, Window(sheet.Client, sheet.Pid, true));
            Require(cells["cells"] is JsonArray { Count: 2 } rows && (string?)rows[0]?[0] == Mark(sheet.Key)
                && (string?)rows[1]?[0] == "Second" && (bool?)cells["truncated"] == false, "excel selection");
            Console.WriteLine("Excel window A1:A2 verified");
            // 离开多格选择，等 Excel 收回快速分析浮层，再按相同标准核对关闭目标。
            sheet.Client.Call("key", new() { ["keys"] = "ctrl+home" });
            Require(SpinWait.SpinUntil(() => sheet.Client.Call("list_windows")["windows"]!.AsArray()
                .All(w => (bool?)w?["ownedPopup"] == false), 3000), "excel popup remains");
            Exit(sheet.Client, sheet.Pid, true);
            run.SealDocument(sheet.Key, stream => Require(DocumentText(stream, true) == Mark(sheet.Key) + "\nSecond", "closed sheet"));
            run.KeepForReview = false;
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); throw; }
    }
}
