using System.Text.Json.Nodes;

namespace MQVirtualDesktop;

/// <summary>用公开的窗口与选区替身验证动态接口。未匹配前不允许读取正文。</summary>
public static class DocumentTests
{
    public sealed class View
    {
        public long Hwnd { get; set; } = 26;
        public object Document { get; set; } = new();
        public object ActiveSheet { get; set; } = new();
        public Action? Selecting { get; set; }
        readonly Selection selection = new();
        public Selection Selection { get { Selecting?.Invoke(); return selection; } }
    }

    public sealed class Selection
    {
        public object? Document { get; set; }
        public object? Worksheet { get; set; }
        public Selection Range => this;
        public Selection Duplicate => this;
        public int Start { get; set; }
        public int StoryType { get; set; } = 1;
        public int End { get; set; } = 8;
        public int Row { get; set; } = 1;
        public int Column { get; set; } = 1;
        public Selection Rows => this;
        public Selection Columns => this;
        public Selection Areas => this;
        public Selection Cells => this;
        public Selection this[int row, int column] => this;
        public int Count { get; set; } = 1;
        public int Reads { get; private set; }
        public Action? Change { get; set; }
        public string Text
        {
            get
            {
                Change?.Invoke();
                Reads++;
                return "selected";
            }
        }
    }

    public static void Run()
    {
        static void Assert(bool ok)
        {
            if (!ok) throw new TestFailureException("读取了无法核实的选区、位置或单元格。");
        }
        string launcher = @"C:\Local\WPS Office\wpsoffice.exe";
        Assert(InstalledApplications.Component("wps.exe", launcher) == @"C:\Local\WPS Office\wps.exe");
        Assert(InstalledApplications.Component("et.exe", launcher) == @"C:\Local\WPS Office\et.exe");
        Assert(InstalledApplications.Component("wps.exe", @"C:\Local\WPS.EXE") == @"C:\Local\WPS.EXE");
        foreach (var (name, path) in new[] { ("excel.exe", launcher), ("wps.exe", @"C:\Local\other.exe"),
            ("wps.exe", @"C:\Local\wpsoffice.exe.bak"), ("et.exe", @"C:\Local\wps.exe") })
        {
            try { InstalledApplications.Component(name, path); throw new TestFailureException("错误接受程序关联"); }
            catch (InvalidOperationException) { }
        }
        foreach (var sheet in new[] { false, true })
        {
            using var sample = new MemoryStream();
            OfficeSample.Write(sample, "MQ0123456", sheet);
            sample.Position = 0;
            using var zip = new System.IO.Compression.ZipArchive(sample);
            Assert(zip.Entries.Count == (sheet ? 5 : 3));
            var main = zip.GetEntry(sheet ? "xl/worksheets/sheet1.xml" : "word/document.xml");
            using var body = new StreamReader(main!.Open());
            string xml = body.ReadToEnd();
            Assert(xml.Contains("MQ0123456") && xml.Contains("Second") == sheet);
            var view = new View();
            var selection = view.Selection;
            JsonObject Read(int h = 26) => DocumentExcerpt.OfficeView(h, view, sheet);
            Assert((string?)Read(28)["reason"] == "window_unmatched" && selection.Reads == 0);
            Assert((string?)Read()["reason"] == "window_unmatched" && selection.Reads == 0);
            selection.Document = view.Document;
            selection.Worksheet = view.ActiveSheet;
            view.Selecting = () =>
            {
                view.Selecting = null;
                selection.Document = view.Document = new();
                selection.Worksheet = view.ActiveSheet = new();
            };
            Assert(Read()["reason"] != null && selection.Reads == 0);
            if (sheet)
            {
                selection.Count = 2;
                Assert((string?)Read()["reason"] == "multiple_ranges" && selection.Reads == 0);
                selection.Count = 1;
            }
            var result = Read();
            Assert((sheet ? (string?)result["cells"]?[0]?[0] : (string?)result["text"]) == "selected" && selection.Reads == 1);
            if (sheet)
            {
                selection.Change = () => selection.Count = 2;
                result = Read();
                Assert((string?)result["reason"] == "window_changed" && !result.ToJsonString().Contains("selected"));
                selection.Count = 1;
            }
            selection.Change = () => { selection.Start++; selection.Row++; };
            result = Read();
            Assert((string?)result["reason"] == "window_changed" && !result.ToJsonString().Contains("selected"));
            selection.Change = () => { selection.StoryType++; selection.Column++; };
            result = Read();
            Assert((string?)result["reason"] == "window_changed" && !result.ToJsonString().Contains("selected"));
            selection.Change = () => { view.ActiveSheet = new(); view.Document = new(); };
            result = Read();
            Assert((string?)result["reason"] == "window_changed" && !result.ToJsonString().Contains("selected"));
            selection.Document = view.Document;
            selection.Worksheet = view.ActiveSheet;
            selection.Change = () => view.Hwnd = 28;
            Assert((string?)Read()["reason"] == "window_changed");
        }
        var location = DocumentExcerpt.Location(new string('x', 2047) + "😀", 3);
        Assert((bool?)location["truncated"] == true && ((string?)location["location"])?.Length == 2047 &&
            (int?)location["selectedCount"] == 3);
        Assert(DocumentExcerpt.Location("folder", -1)["location"] == null);
        int reads = 0;
        string Cell(int row, int col) { reads++; return $"{row}/{col}"; }
        Assert((string?)DocumentExcerpt.RectangleCells([(3, 4), (4, 5)], Cell)["reason"] == "multiple_ranges");
        Assert((string?)DocumentExcerpt.RectangleCells([(1, 2), (1, 2)], Cell)["reason"] == "multiple_ranges");
        Assert((string?)DocumentExcerpt.RectangleCells([(0, 0), (int.MaxValue, int.MaxValue)], Cell)["reason"] == "multiple_ranges");
        Assert((string?)DocumentExcerpt.RectangleCells(Enumerable.Range(0, 513).Select(i => (i, 2)), Cell)["reason"] ==
            "selection_too_large" && reads == 0);
        var grid = DocumentExcerpt.RectangleCells([(4, 5), (4, 4), (3, 5), (3, 4)], Cell);
        Assert((string?)grid["cells"]?[0]?[0] == "3/4" && (string?)grid["cells"]?[1]?[1] == "4/5" && reads == 4);
        grid = DocumentExcerpt.RectangleCells(Enumerable.Range(2, 15).Select(i => (i, 4)), Cell);
        Assert((bool?)grid["truncated"] == true && reads == 16);
        Console.WriteLine("窗口与文档双重匹配、读取中切换、路径截断及连续矩形选区通过。");
    }
}
