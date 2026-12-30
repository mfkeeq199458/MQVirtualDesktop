using Microsoft.Win32;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Automation;
using static MQVirtualDesktop.DesktopWindows;

namespace MQVirtualDesktop;

/// <summary>只读目标窗口的选区。不使用活动应用、活动工作簿或全局选区。由限时只读工作进程调用。</summary>
static class DocumentExcerpt
{
    [DllImport("oleacc.dll")] static extern int AccessibleObjectFromWindow(nint h, uint id, in Guid iid,
        [MarshalAs(UnmanagedType.IDispatch)] out object value);
    [DllImport("oleaut32.dll")] static extern int GetActiveObject(in Guid clsid, nint reserved,
        [MarshalAs(UnmanagedType.IUnknown)] out object value);

    // 统一版 WPS 的顶层窗口与编辑区可能由不同进程持有。只有代理能用作业句柄证明子窗归属。
    internal static JsonObject Request(Layer layer, WindowTarget target, Action check, CancellationToken cancel)
    {
        var root = WindowAccess.Verify(target, inAgent: true);
        var request = new JsonObject { ["_excerpt"] = true };
        var children = new List<OwnerIdentity>();
        using var process = Process.GetProcessById(target.Pid);
        if (IsWps(process))
        {
            bool failed = false;
            EnumChildWindows(root, (h, _) =>
            {
                try
                {
                    if (!IsWindowVisible(h) || !Layers.StartedByLayer(layer, h) || GetAncestor(h, 2) != root) return true;
                    if (children.Count >= 256 || cancel.IsCancellationRequested) { failed = true; return false; }
                    int pid = RequirePid(h);
                    using var child = Process.GetProcessById(pid);
                    children.Add(new(h, pid, child.StartTime.ToUniversalTime().Ticks, Containment.Instance(h)));
                    return true;
                }
                catch { failed = true; return false; }
            }, 0);
            if (failed) return new() { ["reason"] = "window_unverified" };
            request["_views"] = JsonSerializer.SerializeToNode(children);
        }
        var result = layer.Reader.Read(target, request, check, cancel);
        if (result.Remove("_view", out var handle))
        {
            var child = children.SingleOrDefault(c => c.Handle == (long?)handle);
            if (child == null || !ChildMatches(child, root) || Containment.Instance((nint)child.Handle) != child.Instance ||
                !Layers.StartedByLayer(layer, (nint)child.Handle))
                return new() { ["reason"] = "window_changed" };
            check();
        }
        return result;
    }

    static bool ChildMatches(OwnerIdentity child, nint root)
    {
        var h = (nint)child.Handle;
        using var app = Process.GetProcessById(child.Pid);
        return IsWindowVisible(h) && GetAncestor(h, 2) == root && RequirePid(h) == child.Pid &&
            app.StartTime.ToUniversalTime().Ticks == child.Started && IsWps(app);
    }

    public static JsonObject Read(WindowTarget target, OwnerIdentity[] children)
    {
        var window = WindowAccess.Verify(target);
        string kind = ClassOf(window);
        JsonObject result;
        try
        {
            using var process = Process.GetProcessById(target.Pid);
            if (kind == "CabinetWClass" && SessionShutdown.ShellPath("explorer", process.MainModule!.FileName,
                Environment.GetFolderPath(Environment.SpecialFolder.Windows))) result = Explorer(window);
            else if (FolderWindow.Matches(window, process, target.Key)) result = FolderWindow.Read(target);
            else if (IsWps(process)) result = Wps(window, target, children);
            else if (kind is "XLMAIN" or "OpusApp") result = NativeOffice(window, target, kind == "XLMAIN");
            else result = Selection(window, target);
        }
        catch { result = new() { ["reason"] = "provider_unavailable" }; }
        WindowAccess.Verify(target);
        return result;
    }

    internal static JsonObject Location(string path, int count)
    {
        if (count < 0 || string.IsNullOrWhiteSpace(path)) return new() { ["reason"] = "window_unmatched" };
        string clipped = AccessibilityReader.Clip(path, ToolLimits.FolderCharacters);
        return new() { ["kind"] = "explorer", ["location"] = clipped, ["selectedCount"] = count,
            ["truncated"] = clipped.Length < path.Length };
    }

    static JsonObject Explorer(nint window)
    {
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application", true)!)!;
        object? found = null;
        int total = 0;
        foreach (dynamic browser in shell.Windows())
        {
            if (++total > 128) return new() { ["reason"] = "too_many_windows" };
            if ((nint)(long)browser.HWND != window) continue;
            if (found != null) return new() { ["reason"] = "ambiguous_window" };
            found = browser;
        }
        if (found == null) return new() { ["reason"] = "window_unmatched" };
        dynamic view = found;
        if ((nint)(long)view.HWND != window) return new() { ["reason"] = "window_changed" };
        dynamic document = view.Document;
        string path = document.Folder.Self.Path;
        int count = document.SelectedItems().Count;
        if ((nint)(long)view.HWND != window || path != (string)view.Document.Folder.Self.Path ||
            count != (int)view.Document.SelectedItems().Count || (nint)(long)view.HWND != window)
            return new() { ["reason"] = "window_changed" };
        return Location(path, count);
    }

    static bool IsWps(Process process)
    {
        var name = process.ProcessName.ToLowerInvariant();
        if (name is not ("wps" or "et" or "wpsoffice")) return false;
        string? path = process.MainModule?.FileName;
        return InstalledApplications.WpsProcess(path, "wps.exe") || InstalledApplications.WpsProcess(path, "et.exe");
    }

    // 仅核验测试作业关闭最后一个文档后留下的空首页。不读取最近文档、路径或选区。
    internal static JsonObject TestWpsIdle(WindowTarget target)
    {
        if (!Common.Testing) throw new InvalidOperationException(L.Get("FixtureOnly"));
        var window = WindowAccess.Verify(target);
        using var process = Process.GetProcessById(target.Pid);
        if (!IsWps(process)) return new() { ["empty"] = false };
        bool sheet = ClassOf(window) == "XLMAIN";
        if (!sheet && ClassOf(window) != "OpusApp") return new() { ["empty"] = false };
        string name = sheet ? "KET.Application" : "KWPS.Application";
        using var entry = Registry.ClassesRoot.OpenSubKey(name + @"\CLSID");
        if (!Guid.TryParse(entry?.GetValue("") as string, out var clsid) ||
            GetActiveObject(clsid, 0, out var app) != 0) return new() { ["empty"] = false };
        dynamic office = app;
        int documents = sheet ? office.Workbooks.Count : office.Documents.Count;
        int views = office.Windows.Count;
        WindowAccess.Verify(target);
        return new() { ["empty"] = documents == 0 && views == 0 };
    }

    // 只查询已经注册的 WPS 对象，不创建应用、切换文档或查询全局 Selection。
    // 同一进程可以有多个标签，必须先完整核对 Windows 的句柄，再读取唯一匹配项的选区。
    static JsonObject Wps(nint window, WindowTarget target, OwnerIdentity[] children)
    {
        List<(object View, bool Sheet, nint Handle, OwnerIdentity? Child)> views = [];
        foreach (var (program, sheet) in new[] { ("KWPS.Application", false), ("KET.Application", true) })
        {
            using var entry = Registry.ClassesRoot.OpenSubKey(program + @"\CLSID");
            if (!Guid.TryParse(entry?.GetValue("") as string, out var clsid) ||
                GetActiveObject(clsid, 0, out var app) != 0) continue;
            dynamic windows = ((dynamic)app).Windows;
            int count = windows.Count;
            if (count is < 0 or > 64) return new() { ["reason"] = "too_many_windows" };
            for (int i = 1; i <= count; i++)
            {
                dynamic view = windows.Item(i);
                nint handle = (nint)(long)view.Hwnd;
                var child = children.SingleOrDefault(c => c.Handle == handle);
                if (handle == window || child != null && ChildMatches(child, window))
                    views.Add((view, sheet, handle, child));
            }
            if (count != (int)windows.Count) return new() { ["reason"] = "window_changed" };
        }
        if (views.Count > 1) return new() { ["reason"] = "ambiguous_window" };
        if (views.Count == 0)
        {
            var fallback = Selection(window, target);
            if ((string?)fallback["reason"] == "no_matching_selection") fallback["reason"] = "window_unmatched";
            return fallback;
        }
        var match = views.Single();
        WindowAccess.Verify(target);
        if (match.Child != null && !ChildMatches(match.Child, window)) return new() { ["reason"] = "window_changed" };
        var result = OfficeView(match.Handle, match.View, match.Sheet);
        if (match.Child != null)
        {
            if (!ChildMatches(match.Child, window)) return new() { ["reason"] = "window_changed" };
            result["_view"] = match.Child.Handle;
        }
        return result;
    }

    static JsonObject NativeOffice(nint window, WindowTarget target, bool excel)
    {
        var candidates = new List<nint>();
        EnumChildWindows(window, (h, _) =>
        {
            if (GetWindowThreadProcessId(h, out var pid) != 0 && pid == target.Pid &&
                ClassOf(h) == (excel ? "EXCEL7" : "_WwG") && IsWindowVisible(h) &&
                GetAncestor(h, 2) == window) candidates.Add(h);
            return true;
        }, 0);
        if (candidates.Count != 1) return Selection(window, target);
        nint child = candidates[0];
        bool Matches() => RequirePid(child) == target.Pid && GetAncestor(child, 2) == window && IsWindowVisible(child);
        if (!Matches()) return new() { ["reason"] = "window_changed" };
        if (AccessibleObjectFromWindow(child, 0xFFFFFFF0,
            new Guid("00020400-0000-0000-C000-000000000046"), out var value) != 0)
            return Selection(window, target);
        var result = OfficeView(window, value, excel);
        return Matches() ? result : new() { ["reason"] = "window_changed" };
    }

    internal static JsonObject OfficeView(nint window, object value, bool excel)
    {
        dynamic view = value;
        if ((nint)(long)view.Hwnd != window) return new() { ["reason"] = "window_unmatched" };
        // 切换标签不一定改变 HWND。先绑定窗口的文档或工作表，再取选区，最后重新读取当前选区复核。
        object? context = excel ? view.ActiveSheet : view.Document;
        if (context == null) return new() { ["reason"] = "window_unmatched" };
        bool Matches(dynamic current) =>
            ReferenceEquals(context, excel ? (object)current.Worksheet : (object)current.Document) &&
            ReferenceEquals(context, excel ? (object)view.ActiveSheet : (object)view.Document) &&
            (nint)(long)view.Hwnd == window;
        dynamic selection = view.Selection;
        if (!Matches(selection)) return new() { ["reason"] = "window_unmatched" };
        if (!excel)
        {
            dynamic range = selection.Range.Duplicate;
            int end = range.End, start = range.Start, story = range.StoryType;
            if (end <= start) return new() { ["reason"] = "empty_selection" };
            if (start < 0 || !Matches(range)) return new() { ["reason"] = "window_changed" };
            range.End = Math.Min(end, checked(start + 4000));
            string text = range.Text;
            dynamic after = view.Selection.Range;
            if (start != (int)after.Start || end != (int)after.End || story != (int)after.StoryType || !Matches(after))
                return new() { ["reason"] = "window_changed" };
            return new() { ["kind"] = "document", ["text"] = AccessibilityReader.Clip(text, 4000), ["truncated"] = end - start > 4000 || text.Length > 4000 };
        }
        if ((int)selection.Areas.Count != 1) return new() { ["reason"] = "multiple_ranges" };
        int first = selection.Row, left = selection.Column, rows = selection.Rows.Count, columns = selection.Columns.Count;
        if (first <= 0 || left <= 0) return new() { ["reason"] = "window_unmatched" };
        var result = Cells(rows, columns, (row, col) => Convert.ToString(selection.Cells[row, col].Text) ?? "");
        dynamic latest = view.Selection;
        if ((int)latest.Areas.Count != 1 || first != (int)latest.Row || left != (int)latest.Column ||
            rows != (int)latest.Rows.Count || columns != (int)latest.Columns.Count || !Matches(latest))
            return new() { ["reason"] = "window_changed" };
        return result;
    }

    // 单格、矩形和全文预算分别判定。正好填满预算且读完最后一格时不是截断。
    internal static JsonObject Cells(int rows, int columns, Func<int, int, string> read)
    {
        if (rows <= 0 || columns <= 0) return new() { ["reason"] = "empty_selection" };
        int budget = 4000, visited = 0;
        bool clipped = false;
        var cells = new JsonArray();
        for (int row = 1; row <= Math.Min(rows, 12) && budget > 0; row++)
        {
            var line = new JsonArray();
            for (int col = 1; col <= Math.Min(columns, 8) && budget > 0; col++)
            {
                string text = read(row, col);
                visited++;
                var cell = AccessibilityReader.Clip(text, Math.Min(500, budget));
                clipped |= text.Length > cell.Length;
                budget -= cell.Length;
                line.Add(cell);
            }
            cells.Add(line);
        }
        return new() { ["kind"] = "spreadsheet", ["cells"] = cells,
            ["truncated"] = clipped || visited < (long)rows * columns };
    }

    static bool Within(AutomationElement element, AutomationElement root, int pid)
    {
        AutomationElement? current = element;
        for (int depth = 0; current != null && depth <= 64; depth++)
        {
            var data = current.Current;
            if (data.ProcessId != pid || SensitivePolicy.Protected(data)) return false;
            if (Automation.Compare(current, root)) return true;
            current = TreeWalker.RawViewWalker.GetParent(current);
        }
        return false;
    }

    // 非连续、多块、合并或不明坐标绝不补读单元格。只读取已确认属于同一选区的格子。
    internal static JsonObject RectangleCells(IEnumerable<(int Row, int Column)> selected, Func<int, int, string> read)
    {
        var list = selected.Take(513).ToArray();
        if (list.Length == 0) return new() { ["reason"] = "empty_selection" };
        if (list.Length > 512) return new() { ["reason"] = "selection_too_large" };
        int first = list.Min(c => c.Row), left = list.Min(c => c.Column);
        long rows = (long)list.Max(c => c.Row) - first + 1, columns = (long)list.Max(c => c.Column) - left + 1;
        if (first < 0 || left < 0 || rows * columns != list.Length || list.Distinct().Count() != list.Length)
            return new() { ["reason"] = "multiple_ranges" };
        return Cells((int)rows, (int)columns, (r, c) => read(first + (r - 1), left + (c - 1)));
    }

    static JsonObject Grid(AutomationElement grid, SelectionPattern selection, AutomationElement root, int pid)
    {
        var selected = selection.Current.GetSelection();
        if (selected.Length == 0) return new() { ["reason"] = "empty_selection" };
        if (selected.Length > 512) return new() { ["reason"] = "selection_too_large" };
        Dictionary<(int, int), AutomationElement> cells = [];
        foreach (var cell in selected)
        {
            if (cell.Current.ProcessId != pid || SensitivePolicy.Protected(cell.Current) ||
                !cell.TryGetCurrentPattern(GridItemPattern.Pattern, out var pattern))
                return new() { ["reason"] = "cell_unverified" };
            var item = ((GridItemPattern)pattern).Current;
            if (item.RowSpan != 1 || item.ColumnSpan != 1 || !Automation.Compare(item.ContainingGrid, grid) ||
                !cells.TryAdd((item.Row, item.Column), cell)) return new() { ["reason"] = "cell_unverified" };
        }
        string ReadCell(int row, int column)
        {
            var cell = cells[(row, column)];
            if (!Within(cell, grid, pid) || !cell.TryGetCurrentPattern(ValuePattern.Pattern, out var pattern))
                throw new InvalidOperationException();
            var value = ((ValuePattern)pattern).Current.Value;
            var current = ((GridItemPattern)cell.GetCurrentPattern(GridItemPattern.Pattern)).Current;
            if (!Within(cell, grid, pid) || current.Row != row || current.Column != column ||
                !Automation.Compare(current.ContainingGrid, grid)) throw new InvalidOperationException();
            return value;
        }
        var result = RectangleCells(cells.Keys, ReadCell);
        var after = selection.Current.GetSelection();
        if (!Within(grid, root, pid) || after.Length != selected.Length ||
            selected.Where((cell, index) => !Automation.Compare(cell, after[index])).Any())
            return new() { ["reason"] = "window_changed" };
        return result;
    }

    static JsonObject Selection(nint window, WindowTarget target)
    {
        var root = AutomationElement.FromHandle(window);
        var documents = root.FindAll(TreeScope.Descendants, new OrCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.DataGrid),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Table)));
        JsonObject? found = null;
        foreach (AutomationElement element in documents)
        {
            var info = element.Current;
            if (info.ProcessId != target.Pid || info.IsOffscreen || !Within(element, root, target.Pid)) continue;
            if (info.ControlType != ControlType.Document)
            {
                if (!element.TryGetCurrentPattern(SelectionPattern.Pattern, out var selection)) continue;
                var result = Grid(element, (SelectionPattern)selection, root, target.Pid);
                if ((string?)result["reason"] == "empty_selection") continue;
                if (found != null) return new() { ["reason"] = "ambiguous_window" };
                found = result;
                continue;
            }
            if (!element.TryGetCurrentPattern(TextPattern.Pattern, out var pattern)) continue;
            var ranges = ((TextPattern)pattern).GetSelection();
            if (ranges == null || ranges.Length == 0) continue;
            if (ranges.Length != 1) return new() { ["reason"] = "multiple_ranges" };
            if (!Within(ranges[0].GetEnclosingElement(), element, target.Pid) ||
                element.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.IsPasswordProperty, true)) != null)
                return new() { ["reason"] = "protected" };
            string value = ranges[0].GetText(4001);
            if (!Within(element, root, target.Pid) || !Within(ranges[0].GetEnclosingElement(), element, target.Pid))
                return new() { ["reason"] = "protected" };
            var after = ((TextPattern)pattern).GetSelection();
            if (after is not { Length: 1 } || !ranges[0].Compare(after[0])) return new() { ["reason"] = "window_changed" };
            if (string.IsNullOrEmpty(value)) continue;
            if (found != null) return new() { ["reason"] = "ambiguous_window" };
            found = new() { ["kind"] = "uia_selection", ["text"] = AccessibilityReader.Clip(value, 4000),
                ["truncated"] = value.Length > 4000 };
        }
        return found ?? new JsonObject { ["reason"] = "no_matching_selection" };
    }
}
