using System.Text.Json.Nodes;
using System.Windows.Automation;
using static MQVirtualDesktop.DesktopWindows;

namespace MQVirtualDesktop;

/// <summary>代理只接收阻断标志和需遮罩的边界。不读取密码控件的值。</summary>
static class SensitivePolicy
{
    internal static bool Edit(string name) => name.Equals("Edit", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("RichEdit", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("WindowsForms10.EDIT.", StringComparison.OrdinalIgnoreCase);
    internal static bool Password(string name, long style) => Edit(name) && (style & 0x20) != 0;

    internal static bool Protected(AutomationElement.AutomationElementInformation state) =>
        state.IsPassword || state.ClassName == "PasswordBox" || state.AutomationId == "PasswordBox";

    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    internal static void Stop(Layer layer)
    {
        throw new InvalidOperationException(L.Get("Shielded"));
    }

    public static string? Focus(Layer layer, nint focus, Action guard, bool typing, bool manual)
    {
        string kind = ClassOf(focus);
        if (!manual && Password(kind, GetWindowLongPtr(focus, -16).ToInt64())) Stop(layer);
        // 标题和同窗确认层可能在组合键或字符之间改变，即使焦点始终留在同一个普通编辑框。
        if (Edit(kind))
        {
            if (!manual) Check(layer, guard, focusOnly: true);
            return null;
        }
        // 浏览器、自绘控件和 XAML 可在同一个 HWND 内切换焦点。
        if (manual && !typing) return null;
        string? focused = null;
        var window = GetAncestor(focus, 2);
        if (manual)
        {
            // 手动操作只需对照当前控件标识，不提取控件树、选区或输入文字。
            var target = WindowAccess.Identify(window, layer).Target;
            var result = layer.Reader.Read(target, new() { ["_focus"] = true },
                () => { guard(); WindowAccess.Verify(target, true); });
            focused = (string?)result["focusId"];
        }
        else Check(layer, guard, focusOnly: true, typingRoot: typing ? window : 0, readFocus: id => focused = id);
        if (typing && string.IsNullOrEmpty(focused)) throw new InvalidOperationException(L.Get("FocusLost"));
        return focused;
    }

    internal static List<nint> VisibleWindows(Layer layer)
    {
        List<nint> windows = [];
        if (!EnumWindows((h, _) =>
        {
            try
            {
                if (VisibleIn(h, layer.Tile) && Layers.StartedByLayer(layer, h)) windows.Add(h);
                return true;
            }
            catch { return false; }
        }, 0)) throw new InvalidOperationException(L.Get("ControlUnavailable"));
        return windows;
    }

    // 对于未聚焦的密码控件，允许操作同窗普通控件，但其边界不参与普通预览或坐标输入。
    public static List<Rectangle> Check(Layer layer, Action guard, Point? point = null,
        bool focusOnly = false, bool nativeOnly = false, nint typingRoot = 0,
        Action<string?>? readFocus = null, CancellationToken cancel = default, bool preview = false)
    {
        guard();
        List<Rectangle> masks = [];
        var windows = VisibleWindows(layer);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        budget.CancelAfter(3000);
        foreach (var h in windows)
        {
            guard();
            if (WindowAccess.PublicTitle(h) == null || ClassOf(h) is "Credential Dialog Xaml Host" or "CredentialUIBroker")
                Stop(layer);
            nint focus = Layers.FocusOf(h);
            if (focus != 0 && GetAncestor(focus, 2) == h &&
                Password(ClassOf(focus), GetWindowLongPtr(focus, -16).ToInt64())) Stop(layer);
            if (!focusOnly)
            {
                EnumChildWindows(h, (child, _) =>
                {
                    if (IsWindowVisible(child) && Password(ClassOf(child), GetWindowLongPtr(child, -16).ToInt64()))
                        masks.Add(FrameOf(child));
                    return true;
                }, 0);
            }
            if (nativeOnly || ClassOf(h) is "#32768" or "tooltips_class32" or "SysShadow") continue;
            var target = WindowAccess.Identify(h, layer).Target;
            JsonObject result;
            try
            {
                result = (preview ? layer.PreviewReader : layer.Reader).Read(target, new() { ["_safety"] = true, ["typing"] = h == typingRoot },
                    () => { guard(); WindowAccess.Verify(target, true); }, budget.Token);
            }
            catch (OperationCanceledException) when (!cancel.IsCancellationRequested) { throw new TimeoutException(L.Get("ControlTimeout")); }
            var protectedAreas = result["masks"] as JsonArray;
            if ((bool?)result["blocked"] != false || protectedAreas == null) Stop(layer);
            if (h == typingRoot) readFocus?.Invoke((string?)result["focusId"]);
            foreach (var bounds in protectedAreas)
                masks.Add(new Rectangle((int)bounds![0]!, (int)bounds[1]!, (int)bounds[2]!, (int)bounds[3]!));
        }
        guard();
        if (masks.Any(r => r.Width <= 0 || r.Height <= 0 || point.HasValue && r.Contains(point.Value)))
            Stop(layer);
        return masks;
    }

    // 部分提供程序同时将窗体和编辑框报告为有焦点。只接受系统当前焦点，并沿实际祖先链确认它属于原窗口。
    public static JsonObject FocusIdentity(WindowTarget target, bool manual)
    {
        var window = WindowAccess.Verify(target);
        if (GetForegroundWindow() != window) return new();
        var element = AutomationElement.FocusedElement;
        if (element == null || element.Current.ProcessId != target.ProviderPid) return new();
        var root = AutomationElement.FromHandle(window);
        var current = element;
        for (int depth = 0; current != null && depth <= 64; depth++)
        {
            if (current.Current.ProcessId != target.ProviderPid) break;
            if (Automation.Compare(current, root))
            {
                if (!manual && Protected(element.Current)) return new() { ["blocked"] = true };
                if (element.Current.IsOffscreen || element.GetRuntimeId() is not { Length: > 0 and <= 128 } runtime ||
                    GetForegroundWindow() != WindowAccess.Verify(target) ||
                    AutomationElement.FocusedElement is not { } latest || !Automation.Compare(element, latest))
                    break;
                return new() { ["focusId"] = string.Join(".", runtime) };
            }
            current = TreeWalker.RawViewWalker.GetParent(current);
        }
        return new();
    }

    // 限时只读进程中运行。仅依据密码控件属性生成遮罩，不根据标题和业务文字判断。
    public static JsonObject Probe(WindowTarget target, bool typing)
    {
        var root = AutomationElement.FromHandle(WindowAccess.Verify(target));
        var masks = new JsonArray();
        bool blocked = false;
        var sensitive = new PropertyCondition(AutomationElement.IsPasswordProperty, true);
        var match = new OrCondition(sensitive,
            new PropertyCondition(AutomationElement.AutomationIdProperty, "PasswordBox"),
            new PropertyCondition(AutomationElement.ClassNameProperty, "PasswordBox"));
        foreach (AutomationElement item in root.FindAll(TreeScope.Subtree, match))
        {
            var data = item.Current;
            if (data.ProcessId != target.ProviderPid) { blocked = true; break; }
            bool password = Protected(data);
            if (password && data.HasKeyboardFocus) { blocked = true; break; }
            if (data.IsOffscreen) continue;
            if (!password) { blocked = true; break; }
            var area = WindowAccess.ControlBounds(data.BoundingRectangle, mask: true);
            if (area.IsEmpty) { blocked = true; break; }
            masks.Add(new JsonArray(area.X, area.Y, area.Width, area.Height));
        }
        WindowAccess.Verify(target);
        var result = typing && !blocked ? FocusIdentity(target, manual: false) : new JsonObject();
        result["blocked"] = blocked || (bool?)result["blocked"] == true;
        result["masks"] = masks;
        return result;
    }
}
