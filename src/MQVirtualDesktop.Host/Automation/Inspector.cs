using static MQVirtualDesktop.DesktopWindows;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MQVirtualDesktop;

/// <summary>单任务的窗口与控件引用。重新列窗清空旧引用，执行动作会消耗当前快照。</summary>
sealed partial class Inspector
{
    public readonly DesktopReferences References = new();
    readonly ObservationView view = new();

    public void Clear()
    {
        References.Clear();
        view.Clear();
    }

    public void DiscardObservation()
    {
        // 未能交付的观察不能成为下一次差异的基线。已签发且未过期的窗口引用仍可重读。
        References.InvalidateObservations();
        view.Clear();
    }

    ElementTarget Scope(WindowTarget target, string reference)
    {
        var pair = reference.Split('.');
        if (pair.Length != 2) throw new ArgumentException(L.Get("BadElement"));
        var (owner, element) = References.TakeElement(pair[0], pair[1]);
        if (owner != target || element.RuntimeId.Length == 0) throw new InvalidOperationException(L.Get("UnknownSnapshot"));
        return element;
    }

    static PointerObservations.Label[] Numbered(WindowTarget target, JsonArray nodes)
    {
        var list = new List<PointerObservations.Label>();
        foreach (var n in nodes.OfType<JsonObject>())
        {
            if ((bool?)n["password"] != false || (bool?)n["enabled"] != true || (bool?)n["offscreen"] != false ||
                (bool?)n["identityTruncated"] == true || n["bounds"] is not JsonObject bounds ||
                n["actions"] is not JsonArray { Count: > 0 } || (int?)n["depth"] == 0 ||
                (string?)n["role"] is "Window" or "Pane" or "Document" or "Group" or "ScrollBar") continue;
            var area = RegionOf(target.Tile, bounds);
            var element = n.Deserialize<ElementTarget>(JsonSerializerOptions.Web)!;
            if (element.RuntimeId.Length == 0 || element.ProcessId != target.ProviderPid ||
                SensitivePolicy.Decision(element.Name + " " + element.AutomationId)) continue;
            var label = new PointerObservations.Label(target, element, area);
            if (list.All(other => Math.Abs(other.Center.X - label.Center.X) > 24 ||
                Math.Abs(other.Center.Y - label.Center.Y) > 20)) list.Add(label);
        }
        return list.ToArray();
    }

    public static JsonObject Screenshot(Layer layer, JsonObject q, Action guard)
    {
        var region = RegionOf(layer.Tile, q);
        PointerObservations.Label[]? items = null;
        if ((bool?)q["labels"] == true)
        {
            SensitivePolicy.Check(layer, guard);
            var active = AppWindows(layer, true).FirstOrDefault();
            if (active == 0) throw new InvalidOperationException(L.Get("WindowChanged"));
            var target = WindowAccess.Identify(active, layer).Target;
            var tree = layer.Reader.Read(target, new() { ["maxElements"] = ToolLimits.Elements,
                ["maxDepth"] = ToolLimits.Depth, ["maxTextChars"] = 0 },
                () => { guard(); WindowAccess.Actionable(target); });
            items = Numbered(target, tree["elements"]!.AsArray());
        }
        guard();
        return layer.Run(() => ScreenCapture.Capture(layer, region, observe: true, zoom: (int?)q["zoom"] ?? 1, labels: items));
    }

    static void Bind(Layer layer, JsonObject result)
    {
        var store = layer.Observations;
        int epoch = store.Epoch;
        store.Bind(result, layer, epoch, FrameScene.Read(layer), layer.Tile);
    }

    public JsonObject List(Layer layer, JsonObject q, Action guard, bool bind = true)
    {
        IEnumerable<(WindowTarget, JsonObject)> Describe()
        {
            var handles = new List<nint>();
            if (!EnumWindows((h, _) =>
            {
                try
                {
                    if (IsWindowVisible(h) && !IsIconic(h) && Layers.StartedByLayer(layer, h) &&
                        !Containment.Decoration(h)) handles.Add(h);
                    return true;
                }
                catch { return false; }
            }, 0)) throw new InvalidOperationException(L.Get("WindowChanged"));

            foreach (var h in handles)
            {
                guard();
                (WindowTarget, JsonObject) item;
                try { item = WindowAccess.Identify(h, layer); }
                // 可见性与归属在枚举后可能已变化，绝不返回未经复核的窗口。
                catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or System.ComponentModel.Win32Exception)
                { continue; }
                // 标题可能在首次检查与实际列举之间改变，认证标题不能随列表返回。
                if (item.Item2["title"] == null) SensitivePolicy.Stop(layer);
                yield return item;
            }
        }
        var result = References.List(Describe(), (int?)q["offset"] ?? 0, (int?)q["pid"], (string?)q["query"]);
        guard();
        if (bind) Bind(layer, result);
        return result;
    }

    public JsonObject WaitWindow(Layer layer, JsonObject q, Action guard)
    {
        var state = (string?)q["state"] ?? "appeared";
        var window = (string?)q["window"] is string id ? References.Window(id) : null;
        int timeout = (int?)q["timeout"] ?? 5000;
        long start = Environment.TickCount64;
        int Left() => timeout - (int)(Environment.TickCount64 - start);
        void Pending()
        {
            guard();
            if (timeout > 0 && Left() <= 0) throw new OperationCanceledException();
            if (window != null && References.Expired) throw new InvalidOperationException(L.Get("Relist"));
        }
        try
        {
            do
            {
                Pending();
                if (window != null && WindowAccess.Closed(window))
                {
                    Pending();
                    return new() { ["windowState"] = "closed", ["matched"] = state == "closed" };
                }
                if (state != "closed")
                {
                    var response = Layers.Visit(layer, Pending, () =>
                    {
                        SensitivePolicy.Check(layer, Pending, nativeOnly: true);
                        var page = window == null ? List(layer, q, Pending, bind: false) : new JsonObject();
                        var ids = window == null ? page["windows"]!.AsArray().OfType<JsonObject>()
                            .Select(n => (string)n["window"]!).ToArray() : [(string)q["window"]!];
                        foreach (var reference in ids)
                        {
                            Pending();
                            var candidate = References.Window(reference);
                            // 指定引用可以等待原窗重新可见。最小化不等于已关闭。
                            if (!VisibleIn((nint)candidate.Handle, candidate.Tile)) continue;
                            var h = WindowAccess.Verify(candidate, true);
                            if (state == "responsive" && !WindowAccess.Responsive(h, timeout == 0 ? 130 : Left())) continue;
                            Pending();
                            WindowAccess.Verify(candidate, true);
                            if (window == null) Bind(layer, page);
                            page["windowState"] = state;
                            page["matched"] = true;
                            page["window"] = reference;
                            return page;
                        }
                        return null;
                    });
                    Pending();
                    if (response != null) return response;
                }
                int left = Left();
                if (left <= 0) break;
                Thread.Sleep(Math.Min(160, left));
            } while (Left() > 0);
        }
        catch (OperationCanceledException) when (timeout > 0 && Left() <= 0) { }
        guard();
        var count = layer.ActiveProcesses;
        return new() { ["matched"] = false, ["windowState"] = count == null ? "unknown" : count == 0 ?
            "exited_or_forwarded" : "timeout", ["activeProcesses"] = count };
    }

    // 观察和操作共用同一套校验。操作先消费快照，失败时也不能复用旧控件。
    public JsonObject Handle(Layer layer, JsonObject q, Action guard)
    {
        WindowTarget target;
        ElementTarget? reference = null;
        if ((string?)q["op"] == "element")
        {
            var id = ((string)q["element"]!).Split('.');
            if (id.Length != 2) throw new ArgumentException(L.Get("BadElement"));
            (target, reference) = References.TakeElement(id[0], id[1]);
        }
        else
        {
            target = References.Window((string)q["window"]!);
            if (((string?)q["subtree"] ?? (string?)q["container"]) is { } id)
                q["_scope"] = JsonSerializer.SerializeToNode(Scope(target, id));
            References.InvalidateObservations();
        }
        void Check()
        {
            WindowAccess.Verify(target, inAgent: true);
            if (reference != null) WindowAccess.Actionable(target);
            guard();
            if (References.Expired || layer.Key != target.Key)
                throw new InvalidOperationException(L.Get("Relist"));
        }
        if (reference != null)
        {
            int signature = ActionJournal.Signature(target.Instance, reference.RuntimeId, q);
            layer.Actions.CheckEffect(signature);
            bool dialog = (string?)q["action"] == "invoke" && target.Owners.Length > 0;
            void After()
            {
                guard();
                if (!dialog || !WindowAccess.Closed(target)) WindowAccess.Verify(target, true);
            }
            var action = AutomationWorker.Execute(target, q, reference, Check, layer, After);
            if (dialog)
            {
                var closed = WindowAccess.Closed(target);
                action["verified"] = closed;
                action["effect"] = closed ? "closed" : "dialog_open";
                action["note"] = L.Get(closed ? "Consumed" : "ReadBackFailed");
            }
            layer.Actions.Effect(signature, (string?)action["effect"] == "unchanged");
            return action;
        }

        var result = (string?)q["op"] == "scroll_find" ? Find(layer, target, q, guard, Check) :
            (string?)q["op"] == "wait" ? DesktopWait.RunAsync(q, (request, cancel) =>
            {
                // 隐私核验与轮转排队也计入调用方的等待期限，不能为短等待额外阻塞三秒。
                void Pending() { guard(); cancel.ThrowIfCancellationRequested(); }
                return Task.FromResult(Layers.Visit(layer, Pending, () =>
                {
                    SensitivePolicy.Check(layer, Pending, cancel: cancel);
                    var observed = layer.Reader.Read(target, request, Check, cancel);
                    SensitivePolicy.Check(layer, Pending, cancel: cancel);
                    return observed;
                }));
            }, default).GetAwaiter().GetResult()
            : Layers.Visit(layer, guard, () => layer.Reader.Read(target, q, Check));
        if ((bool?)q["document"] == true)
        {
            using var limit = new CancellationTokenSource(2000);
            void Pending() { Check(); limit.Token.ThrowIfCancellationRequested(); }
            try
            {
                Pending();
                var excerpt = DocumentExcerpt.Request(layer, target, Pending, limit.Token);
                Pending();
                result["document"] = excerpt;
            }
            catch (Exception e) when (e is AreaConflictException or WorkspaceChangedException) { throw; }
            catch (Exception e) when (e is TimeoutException or OperationCanceledException or InvalidOperationException or IOException
                or ArgumentException or System.ComponentModel.Win32Exception)
            {
                Check();
                result["document"] = new JsonObject { ["reason"] = limit.IsCancellationRequested ? "timeout" : "provider_unavailable" };
            }
        }
        if ((string?)q["op"] == "scroll_find" && !result.ContainsKey("elements")) return result;
        var nodes = result["elements"]!.AsArray();
        if (!DesktopWait.HasRoot(nodes)) throw new InvalidOperationException(L.Get("ControlUnavailable"));
        // 仅在明确请求时附带目标窗口的区域截图，前后复核位置。截图失败仍可返回控件。
        if ((bool?)q["includeScreenshot"] == true)
        {
            Check();
            var region = RegionOf(layer.Tile, result["window"]!["bounds"]!.AsObject());
            if (FrameOf((nint)target.Handle) == region)
            {
                try
                {
                    var labels = (bool?)q["labels"] == true ? Numbered(target, nodes) : null;
                    var image = layer.Run(() =>
                        ScreenCapture.Capture(layer, region, observe: true, zoom: (int?)q["zoom"] ?? 1, labels: labels));
                    if (FrameOf((nint)target.Handle) == region) result["screenshot"] = image;
                }
                catch (Exception ex) when (ex is AreaConflictException or WorkspaceChangedException) { throw; }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception
                    or System.Runtime.InteropServices.ExternalException or ArgumentException) { }
            }
            Check();
            if (!result.ContainsKey("screenshot")) result["screenshotError"] = L.Get("CaptureFailed");
        }
        if ((string?)q["op"] == "inspect")
        {
            Check();
            var group = new HashCode();
            foreach (var h in SensitivePolicy.VisibleWindows(layer)) group.Add(Containment.Instance(h));
            view.Project(result, q, target.Instance, group.ToHashCode());
        }
        guard();
        if (result["screenshot"] == null && result["observation"] == null)
            Layers.Visit(layer, guard, () => { Check(); Bind(layer, result); return true; });
        var snapshot = References.RememberObservation(target, nodes);
        result["expiresInMs"] = References.RemainingMs;
        foreach (var node in nodes.OfType<JsonObject>())
        {
            node.Remove("nameExact");
            node.Remove("automationIdExact");
            node.Remove("runtimeId");
            node.Remove("processId");
            node.Remove("path");
            node["element"] = snapshot + "." + (string?)node["id"];
        }
        return result;
    }
}
