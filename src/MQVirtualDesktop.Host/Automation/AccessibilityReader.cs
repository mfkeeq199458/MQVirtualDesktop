using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Automation;

namespace MQVirtualDesktop;

/// <summary>在已核验的子会话中由 MTA 读取控件，动作仅在一次性进程中执行。</summary>
internal static class AccessibilityReader
{
    static readonly (string Field, int Limit)[] IdentityFields = [("name", 500), ("automationId", 256)];
    private static readonly TreeWalker Walker = TreeWalker.ControlViewWalker;
    private static readonly (AutomationPattern Pattern, string[] Actions)[] Patterns =
    {
        (InvokePattern.Pattern, new[] { "invoke" }), (ValuePattern.Pattern, new[] { "set_value" }),
        (TogglePattern.Pattern, new[] { "toggle" }), (SelectionItemPattern.Pattern, new[] { "select" }),
        (ExpandCollapsePattern.Pattern, new[] { "expand", "collapse" }),
        (ScrollItemPattern.Pattern, new[] { "scroll_into_view" }),
        (ScrollPattern.Pattern, new[] { "scroll" }), (RangeValuePattern.Pattern, new[] { "set_range" })
    };

    public static JsonObject Observe(WindowTarget target, JsonObject request)
    {
        var root = AutomationElement.FromHandle(WindowAccess.Verify(target));
        int maximum = (int?)request["maxElements"] ?? 200;
        int depthLimit = (int?)request["maxDepth"] ?? 8;
        int textBudget = (int?)request["maxTextChars"] ?? 6000;
        bool offscreen = (bool?)request["includeOffscreen"] ?? false;
        var elements = new JsonArray();
        var warnings = new JsonArray();
        var watch = Stopwatch.StartNew();
        // 根据运行时标识去重，仍保留实际兄弟索引，供 element 复查路径。
        var seen = new HashSet<string>();
        int repeated = 0;
        var scope = request["_scope"]?.Deserialize<ElementTarget>();
        if (scope != null) Resolve(root, target, scope);
        var documentPath = scope == null ? DocumentAncestors(root, target) : [];
        var queue = new PriorityQueue<(AutomationElement Element, int[]? RuntimeId, int[] Path, string? Parent, bool Body), (int Priority, int Order)>();
        int order = 0;
        int[]? rootId = RuntimeId(root);
        if (rootId is { Length: > 0 }) seen.Add(string.Join(".", rootId));
        queue.Enqueue((root, rootId, Array.Empty<int>(), null, false), (0, order++));
        bool truncated = false;
        int visited = 0;
        while (queue.Count > 0 && visited < maximum && watch.ElapsedMilliseconds < 4000)
        {
            var current = queue.Dequeue();
            visited++;
            JsonObject? node = null;
            string? key = current.RuntimeId is { Length: > 0 } queued ? string.Join(".", queued) : null;
            try
            {
                // 入队时未能获取标识的控件在此重试。
                int[] runtimeId = current.RuntimeId ?? current.Element.GetRuntimeId() ?? Array.Empty<int>();
                if (current.RuntimeId is null && runtimeId.Length > 0 && !seen.Add(string.Join(".", runtimeId)))
                {
                    visited--;
                    repeated++;
                    continue;
                }
                if (runtimeId.Length > 0) key = string.Join(".", runtimeId);
                node = Describe(target, current.Element, runtimeId, current.Path, current.Parent, ref textBudget);
                string? parent = current.Parent;
                if (offscreen || (bool?)node["offscreen"] != true || current.Path.Length == 0)
                {
                    LimitIdentity(node, request);
                    node["id"] = "e" + elements.Count;
                    parent = (string?)node["id"];
                    elements.Add(node);
                }
                var child = Walker.GetFirstChild(current.Element);
                if (child is null) continue;
                if (current.Path.Length >= depthLimit) { truncated = true; continue; }
                int index = 0;
                bool onPath = scope != null && current.Path.Length < scope.Path.Length;
                bool body = current.Body || (string?)node["role"] == "Document" && documentPath.Count != 0;
                bool seekBody = !body && key != null && documentPath.Contains(key);
                var siblings = new HashSet<string>();
                while (child is not null && (queue.Count + visited < maximum || seekBody || onPath || body && order < maximum * 2) &&
                       index < 4096 && watch.ElapsedMilliseconds < 4000)
                {
                    int[]? id = RuntimeId(child);
                    string? childKey = id is { Length: > 0 } ? string.Join(".", id) : null;
                    // 防止辅助功能提供程序返回循环兄弟链。
                    if (childKey is not null && !siblings.Add(childKey)) break;
                    if (!onPath || scope!.Path[current.Path.Length] == index)
                    {
                        bool prefer = body || childKey != null && documentPath.Contains(childKey);
                        if (seekBody && !prefer && queue.Count + visited >= maximum) truncated = true;
                        else if (childKey is not null && !seen.Add(childKey)) repeated++;
                        else queue.Enqueue((child, id, current.Path.Append(index).ToArray(), parent, body),
                            (prefer ? 0 : 1, order++));
                        if (onPath) { child = null; break; }
                    }
                    index++;
                    child = Walker.GetNextSibling(child);
                }
                if (child is not null) truncated = true;
            }
            catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or System.Runtime.InteropServices.COMException)
            {
                // 描述失败后允许再次观察同一控件。
                if (node is null && key is not null) seen.Remove(key);
                if (warnings.Count < 3) warnings.Add(L.Get("ControlWarning"));
            }
        }
        truncated |= queue.Count > 0;
        var result = new JsonObject
        {
            ["window"] = WindowAccess.Describe(target, inAgent: false), ["elements"] = elements,
            ["truncated"] = truncated, ["warnings"] = warnings,
            ["observedAt"] = DateTime.UtcNow.ToString("o"), ["elapsedMs"] = watch.ElapsedMilliseconds
        };
        // 去重不算漏读，不影响 wait 判断控件消失。
        if (repeated > 0) result["skippedRepeats"] = repeated;
        return result;

        static int[]? RuntimeId(AutomationElement element)
        {
            try { return element.GetRuntimeId(); }
            catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or System.Runtime.InteropServices.COMException)
            {
                return null;
            }
        }
    }

    // 只用于决定访问顺序，仍从窗口根按真实兄弟索引遍历，不能用优先路径代替身份核验。
    static HashSet<string> DocumentAncestors(AutomationElement root, WindowTarget target)
    {
        if (!DesktopWindows.ClassOf((nint)target.Handle).StartsWith("Chrome_WidgetWin_", StringComparison.Ordinal)) return [];
        try
        {
            var current = root.FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Document));
            var chain = new HashSet<string>();
            while (current != null && chain.Count <= ToolLimits.Depth)
            {
                if (current.Current.ProcessId != target.ProviderPid || SensitivePolicy.Protected(current.Current) ||
                    current.GetRuntimeId() is not { Length: > 0 } id || !chain.Add(string.Join(".", id))) return [];
                if (Automation.Compare(current, root)) return chain;
                current = Walker.GetParent(current);
            }
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or System.Runtime.InteropServices.COMException) { }
        return [];
    }

    internal static void LimitIdentity(JsonObject node, JsonObject request)
    {
        // 只将比较结果带回代理。截短了身份属性的控件不提供写操作。
        foreach (var (field, limit) in IdentityFields)
        {
            var original = (string)node[field]!;
            if (original.Length <= limit) continue;
            if ((string?)request[field] is { } expected) node[field + "Exact"] = original == expected;
            node[field] = Clip(original, limit);
            node["identityTruncated"] = true;
            node["actions"]!.AsArray().Clear();
        }
    }

    private static JsonObject Describe(WindowTarget target, AutomationElement element, int[] runtimeId, int[] path, string? parent, ref int textBudget)
    {
        var cache = new CacheRequest { TreeScope = TreeScope.Element };
        foreach (var property in new[]
        {
            AutomationElement.NameProperty, AutomationElement.ControlTypeProperty, AutomationElement.AutomationIdProperty,
            AutomationElement.ClassNameProperty, AutomationElement.IsEnabledProperty, AutomationElement.IsOffscreenProperty,
            AutomationElement.IsKeyboardFocusableProperty, AutomationElement.HasKeyboardFocusProperty,
            AutomationElement.IsPasswordProperty, AutomationElement.BoundingRectangleProperty, AutomationElement.ProcessIdProperty
        }) cache.Add(property);
        var data = element.GetUpdatedCache(cache).Cached;
        // 窗口的进程、会话和启动时间在遍历前后由 WindowAccess 复核。
        if (data.ProcessId != target.ProviderPid) throw new InvalidOperationException(L.Get("ForeignControl"));
        if (SensitivePolicy.Protected(data)) throw new InvalidOperationException(L.Get("Protected"));
        var supported = element.GetSupportedPatterns();
        var actions = new List<string>();
        foreach (var pattern in Patterns)
            if (supported.Contains(pattern.Pattern)) actions.AddRange(pattern.Actions);
        if (data.IsKeyboardFocusable) actions.Add("focus");
        // 无法在执行前复核的控件只允许观察。
        if (runtimeId.Length == 0) actions.Clear();
        var bounds = WindowAccess.ControlBounds(data.BoundingRectangle);
        var node = new JsonObject
        {
            ["parent"] = parent, ["depth"] = path.Length,
            ["role"] = Role(data.ControlType),
            ["name"] = data.Name ?? "", ["automationId"] = data.AutomationId ?? "",
            ["className"] = Clip(data.ClassName, 128), ["enabled"] = data.IsEnabled,
            ["offscreen"] = data.IsOffscreen, ["focused"] = data.HasKeyboardFocus, ["password"] = false,
            ["bounds"] = WindowAccess.RectangleJson(bounds, target.Tile),
            // 内部身份与控件路径由代理保存，返回前移除。
            ["path"] = new JsonArray(path.Select(value => (JsonNode)value).ToArray()),
            ["runtimeId"] = new JsonArray(runtimeId.Select(value => (JsonNode)value).ToArray()),
            ["processId"] = data.ProcessId
        };
        string? text = null;
        if (element.TryGetCurrentPattern(ValuePattern.Pattern, out var value))
        {
            var pattern = (ValuePattern)value;
            var state = pattern.Current;
            node["readOnly"] = state.IsReadOnly;
            if (textBudget > 0)
            {
                text = state.Value ?? "";
                node["valueComplete"] = text.Length <= Math.Min(textBudget, 3000);
            }
            if (state.IsReadOnly) actions.Remove("set_value");
        }
        else if (textBudget > 0 && element.TryGetCurrentPattern(TextPattern.Pattern, out var document))
        {
            var pattern = (TextPattern)document;
            // 未实现文本范围或选区的控件可能返回 null。
            text = pattern.DocumentRange?.GetText(Math.Min(textBudget, 3000));
            var selected = pattern.GetSelection()?.FirstOrDefault()?.GetText(Math.Min(textBudget, 1000));
            if (!string.IsNullOrEmpty(selected))
            {
                node["selectedText"] = Clip(selected, textBudget);
                textBudget -= ((string)node["selectedText"]!).Length;
            }
        }
        if (!string.IsNullOrEmpty(text))
        {
            string limited = Clip(text, Math.Min(textBudget, 3000));
            node["text"] = limited;
            textBudget -= limited.Length;
        }
        if (element.TryGetCurrentPattern(TogglePattern.Pattern, out var toggle))
            node["toggleState"] = ((TogglePattern)toggle).Current.ToggleState.ToString();
        if (element.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var selection))
            node["selected"] = ((SelectionItemPattern)selection).Current.IsSelected;
        if (element.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var expand))
            node["expandState"] = ((ExpandCollapsePattern)expand).Current.ExpandCollapseState.ToString();
        if (element.TryGetCurrentPattern(RangeValuePattern.Pattern, out var range))
        {
            var state = ((RangeValuePattern)range).Current;
            node["range"] = new JsonObject
            {
                ["value"] = Finite(state.Value), ["minimum"] = Finite(state.Minimum), ["maximum"] = Finite(state.Maximum),
                ["smallChange"] = Finite(state.SmallChange), ["largeChange"] = Finite(state.LargeChange), ["readOnly"] = state.IsReadOnly
            };
            if (state.IsReadOnly) actions.Remove("set_range");
        }
        if (element.TryGetCurrentPattern(ScrollPattern.Pattern, out var scrolling))
        {
            var state = ((ScrollPattern)scrolling).Current;
            if (!state.HorizontallyScrollable && !state.VerticallyScrollable) actions.Remove("scroll");
            node["scroll"] = new JsonObject
            {
                ["horizontal"] = state.HorizontallyScrollable, ["vertical"] = state.VerticallyScrollable,
                ["horizontalPercent"] = Finite(state.HorizontalScrollPercent), ["verticalPercent"] = Finite(state.VerticalScrollPercent)
            };
        }
        if ((text != null || node["selectedText"] != null) && SensitivePolicy.Protected(element.Current))
            throw new InvalidOperationException(L.Get("Protected"));
        node["actions"] = new JsonArray(actions.Select(value => (JsonNode)value).ToArray());
        return node;
    }

    static AutomationElement Resolve(AutomationElement root, WindowTarget target, ElementTarget reference)
    {
        var element = root;
        foreach (int index in reference.Path)
        {
            element = Walker.GetFirstChild(element);
            for (int i = 0; i < index && element is not null; i++) element = Walker.GetNextSibling(element);
            if (element is null) throw Stale();
        }
        if (reference.RuntimeId.Length == 0 || !(element.GetRuntimeId() ?? []).SequenceEqual(reference.RuntimeId)) throw Stale();
        var state = element.Current;
        if (state.ProcessId != target.ProviderPid) throw new InvalidOperationException(L.Get("ForeignControl"));
        if (SensitivePolicy.Protected(state)) throw new InvalidOperationException(L.Get("Password"));
        if (state.ProcessId != reference.ProcessId || (state.Name ?? "") != reference.Name
            || Role(state.ControlType) != reference.Role
            || (state.AutomationId ?? "") != reference.AutomationId) throw Stale();
        return element;
    }

    public static JsonObject Act(WindowTarget target, ElementTarget reference, JsonObject request, Action authorize)
    {
        var root = AutomationElement.FromHandle(WindowAccess.Verify(target));
        var element = Resolve(root, target, reference);
        var state = element.Current;
        if (!state.IsEnabled) throw new InvalidOperationException(L.Get("Disabled"));
        WindowAccess.Verify(target);
        string action = (string?)request["action"] ?? throw new ArgumentException(L.Get("ActionRequired"));
        if (!reference.Actions.Contains(action))
            throw new InvalidOperationException(L.Get("NotOffered"));
        T Pattern<T>(AutomationPattern id) where T : class => element.TryGetCurrentPattern(id, out var value)
            ? (T)value : throw Stale();
        // 获取模式、代理复核与实际写入之间，控件本身也可能已经更换或变成密码框。
        void Permit()
        {
            authorize();
            var current = Resolve(AutomationElement.FromHandle(WindowAccess.Verify(target)), target, reference);
            if (!Automation.Compare(current, element) || !current.Current.IsEnabled) throw Stale();
        }
        void Readable()
        {
            var current = element.Current;
            if (current.ProcessId != target.ProviderPid || SensitivePolicy.Protected(current) ||
                !(element.GetRuntimeId() ?? []).SequenceEqual(reference.RuntimeId)) throw Stale();
        }
        Action submit;
        Func<bool>? readback = null;
        switch (action)
        {
            case "invoke": submit = Pattern<InvokePattern>(InvokePattern.Pattern).Invoke; break;
            case "focus":
                submit = element.SetFocus;
                readback = () => element.Current.HasKeyboardFocus;
                break;
            case "set_value":
                return SetValue(Pattern<ValuePattern>(ValuePattern.Pattern), (string)request["value"]!,
                    state.ControlType == ControlType.ComboBox, Permit, Readable);
            case "toggle":
                var toggle = Pattern<TogglePattern>(TogglePattern.Pattern);
                var before = toggle.Current.ToggleState;
                submit = () =>
                {
                    if (toggle.Current.ToggleState != before ||
                        (string?)request["_beforeToggle"] is string expectedState && before.ToString() != expectedState)
                        throw Stale();
                    toggle.Toggle();
                };
                readback = () => toggle.Current.ToggleState != before;
                break;
            case "select":
                var select = Pattern<SelectionItemPattern>(SelectionItemPattern.Pattern);
                submit = select.Select;
                readback = () => select.Current.IsSelected;
                break;
            case "expand": case "collapse":
                var disclosure = Pattern<ExpandCollapsePattern>(ExpandCollapsePattern.Pattern);
                submit = action == "expand" ? disclosure.Expand : disclosure.Collapse;
                var expected = action == "expand" ? ExpandCollapseState.Expanded : ExpandCollapseState.Collapsed;
                readback = () => disclosure.Current.ExpandCollapseState == expected;
                break;
            case "scroll_into_view":
                submit = Pattern<ScrollItemPattern>(ScrollItemPattern.Pattern).ScrollIntoView;
                readback = () => !element.Current.IsOffscreen && !element.Current.BoundingRectangle.IsEmpty;
                break;
            case "scroll":
                var scroll = Pattern<ScrollPattern>(ScrollPattern.Pattern);
                bool horizontal = (string?)request["direction"] is "left" or "right";
                if (!(horizontal ? scroll.Current.HorizontallyScrollable : scroll.Current.VerticallyScrollable)) throw Stale();
                var amount = (string?)request["amount"] == "large" ? ScrollAmount.LargeIncrement : ScrollAmount.SmallIncrement;
                if ((string?)request["direction"] is "up" or "left") amount = (string?)request["amount"] == "large" ? ScrollAmount.LargeDecrement : ScrollAmount.SmallDecrement;
                var origin = horizontal ? scroll.Current.HorizontalScrollPercent : scroll.Current.VerticalScrollPercent;
                submit = () => scroll.Scroll(horizontal ? amount : ScrollAmount.NoAmount, horizontal ? ScrollAmount.NoAmount : amount);
                readback = () => (horizontal ? scroll.Current.HorizontalScrollPercent : scroll.Current.VerticalScrollPercent) != origin;
                break;
            case "set_range":
                var range = Pattern<RangeValuePattern>(RangeValuePattern.Pattern);
                var number = request["number"]!.GetValue<double>();
                var limits = range.Current;
                if (limits.IsReadOnly || !double.IsFinite(number) || !(number >= limits.Minimum && number <= limits.Maximum))
                    throw Stale();
                submit = () =>
                {
                    var current = range.Current;
                    if (current.IsReadOnly || !(number >= current.Minimum && number <= current.Maximum)) throw Stale();
                    range.SetValue(number);
                };
                readback = () => Math.Abs(range.Current.Value - number) < 0.000001;
                break;
            default: throw new ArgumentException(L.Get("UnknownAction"));
        }
        Permit();
        submit();
        if (readback == null) return Performed(action, "unconfirmed");
        try
        {
            var until = Environment.TickCount64 + 800;
            do
            {
                Readable();
                if (readback()) return Performed(action);
                Thread.Sleep(40);
            } while (Environment.TickCount64 < until);
            return Performed(action, "unchanged");
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or
            System.Runtime.InteropServices.COMException or TimeoutException)
        { return Performed(action, "unreadable"); }
    }

    private static JsonObject Performed(string action, string effect = "confirmed") =>
        new() { ["performed"] = action, ["effect"] = effect, ["verified"] = effect == "confirmed",
            ["note"] = L.Get(effect == "confirmed" ? "Consumed" : "ReadBackFailed") };

    // 某些控件会延迟更新或忽略写入，读回时不记录字段原文。
    const int SetValueSettleMs = 1500;

    private static JsonObject SetValue(ValuePattern pattern, string value, bool list, Action permit, Action readable)
    {
        string Read()
        {
            readable();
            return pattern.Current.Value ?? "";
        }
        if (pattern.Current.IsReadOnly) throw Stale();
        string before = Read();
        permit();
        if (pattern.Current.IsReadOnly || Read() != before) throw Stale();
        pattern.SetValue(value);
        string now;
        var watch = Stopwatch.StartNew();
        try
        {
            now = Read();
            while (now == before && now != value && watch.ElapsedMilliseconds < SetValueSettleMs)
            {
                Thread.Sleep(50);
                now = Read();
            }
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or TimeoutException
            or System.Runtime.InteropServices.COMException)
        {
            // 值已提交，读回失败不能触发重放。
            var unread = Performed("set_value", "unreadable");
            unread["note"] = L.Get("ReadBackFailed");
            return unread;
        }
        if (now == value) return Performed("set_value");
        if (now != before)
        {
            // 程序可能自动格式化输入。
            var changed = Performed("set_value", "rewritten");
            changed["note"] = L.Get("ValueChanged");
            return changed;
        }
        var unchanged = Performed("set_value", "unchanged");
        unchanged["note"] = L.Format("ValueUnchanged", SetValueSettleMs, list ? L.Get("ListAdvice") : "");
        return unchanged;
    }

    static string Role(ControlType? type) => type?.ProgrammaticName.Replace("ControlType.", "") ?? "Unknown";

    private static InvalidOperationException Stale() => new(L.Get("Stale"));

    internal static string Clip(string? value, int maximum)
    {
        if (string.IsNullOrEmpty(value) || maximum <= 0) return "";
        int length = Math.Min(value.Length, maximum);
        if (char.IsHighSurrogate(value[length - 1])) length--;
        return value[..length];
    }
    private static JsonNode? Finite(double value) => double.IsFinite(value) ? JsonValue.Create(value) : null;
}
