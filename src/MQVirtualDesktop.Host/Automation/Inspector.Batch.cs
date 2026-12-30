using System.Text.Json;
using System.Text.Json.Nodes;

namespace MQVirtualDesktop;

sealed partial class Inspector
{
    // 整组在第一次提交前检查。实际执行时每步都重新唯一定位，不把某次观察作为后续的写入许可。
    internal static JsonObject BatchTarget(JsonObject tree, JsonObject step, ElementTarget? prior = null)
    {
        if (tree["elements"] is not JsonArray elements || !DesktopWait.HasRoot(elements) ||
            (bool?)tree["truncated"] != false || tree["warnings"] is not JsonArray { Count: 0 })
            throw new InvalidOperationException(L.Get("BatchUnsafe"));
        var nodes = DesktopWait.Selected(elements, step);
        if (nodes.Length != 1) throw new InvalidOperationException(L.Get("BatchUnsafe"));
        var node = nodes[0];
        var role = (string?)node["role"];
        var action = (string)step["action"]!;
        bool Has(string verb) => node["actions"] is JsonArray offered && offered.Any(a => (string?)a == verb);
        bool allowed = action switch
        {
            "set_value" or "check_value" => role == "Edit" && (bool?)node["valueComplete"] == true &&
                (action == "check_value" || Has("set_value")),
            "set_checked" or "check_checked" => role == "CheckBox" && (string?)node["toggleState"] is "On" or "Off" &&
                (action == "check_checked" || Has("toggle")),
            "select" => role is "ListItem" or "RadioButton" && Has(action) && node["selected"] != null,
            "expand" or "collapse" => role is "TreeItem" or "ComboBox" && Has(action) &&
                (string?)node["expandState"] is "Expanded" or "Collapsed",
            _ => false
        };
        if (!allowed || (bool?)node["enabled"] != true || (bool?)node["password"] != false ||
            (bool?)node["offscreen"] != false || node["bounds"] == null || (bool?)node["identityTruncated"] == true ||
            node["runtimeId"] is not JsonArray { Count: > 0 } || prior != null && !SameElement(node, prior) ||
            BatchRules.Restricted($"{node["name"]} {node["automationId"]} {node["className"]}"))
            throw new InvalidOperationException(L.Get("BatchUnsafe"));
        return node;
    }

    static bool Satisfied(JsonObject step, JsonObject node) => (string?)step["action"] switch
    {
        "set_value" or "check_value" => ((string?)node["text"] ?? "") == (string?)step["value"],
        "set_checked" or "check_checked" => ((string?)node["toggleState"] == "On") == (bool?)step["checked"],
        "select" => (bool?)node["selected"] == true,
        "expand" => (string?)node["expandState"] == "Expanded",
        "collapse" => (string?)node["expandState"] == "Collapsed",
        _ => false
    };

    public JsonObject Batch(Layer layer, JsonObject q, Action guard)
    {
        var steps = q["steps"]!.AsArray();
        if (!BatchRules.Valid(steps)) throw new ArgumentException(L.Get("BatchUnsafe"));
        var window = References.Window((string)q["window"]!);
        References.InvalidateObservations();
        layer.Actions.BeginBatch();
        using var limit = new CancellationTokenSource((int?)q["timeout"] ?? 15000);
        Guid[]? group = null;
        void Pending() { guard(); limit.Token.ThrowIfCancellationRequested(); }
        void Ready()
        {
            Pending();
            if (References.Expired || layer.Key != window.Key) throw new InvalidOperationException(L.Get("Relist"));
            WindowAccess.Actionable(window);
            var current = SensitivePolicy.VisibleWindows(layer).Select(Containment.Instance).Order().ToArray();
            group ??= current;
            if (!group.SequenceEqual(current)) throw new InvalidOperationException(L.Get("WindowChanged"));
            Pending();
        }
        JsonObject Observe() => Layers.Visit(layer, Pending, () =>
        {
            SensitivePolicy.Check(layer, Pending, cancel: limit.Token);
            var result = layer.Reader.Read(window, new()
                { ["maxElements"] = ToolLimits.Elements, ["maxDepth"] = ToolLimits.Depth, ["maxTextChars"] = 16000 },
                Ready, limit.Token);
            Ready();
            return result;
        });
        int stepNo = 1, submitted = 0, verified = 0;
        var results = new JsonArray();
        JsonObject Finish(string? reason) => layer.Actions.FinishBatch(stepNo, submitted, verified, reason, results);
        try
        {
            var plan = new List<(JsonObject Step, ElementTarget Target)>();
            var tree = Observe();
            foreach (var step in steps.OfType<JsonObject>())
            {
                stepNo = plan.Count + 1;
                Pending();
                var node = BatchTarget(tree, step);
                plan.Add((step, node.Deserialize<ElementTarget>(JsonSerializerOptions.Web)!));
            }
            foreach (var (step, target) in plan)
            {
                stepNo = verified + 1;
                string action = (string)step["action"]!;
                var current = BatchTarget(Observe(), step, target);
                Pending();
                if (Satisfied(step, current))
                    results.Add(new JsonObject { ["step"] = stepNo, ["delivery"] = "verified", ["submitted"] = false });
                else if (action is "check_value" or "check_checked") return Finish("mismatch");
                else
                {
                    var job = new JsonObject { ["action"] = action == "set_checked" ? "toggle" : action };
                    if (action == "set_checked") job["_beforeToggle"] = (string?)current["toggleState"];
                    if (action == "set_value") job["value"] = (string?)step["value"];
                    int signature = ActionJournal.Signature(window.Instance, target.RuntimeId, job);
                    layer.Actions.CheckEffect(signature);
                    var outcome = layer.Actions.Track(action, () =>
                    {
                        var result = Layers.Run(layer, Pending,
                            () => AutomationWorker.Execute(window, job, target, Ready, layer, cancel: limit.Token));
                        layer.Actions.Effect(signature, (string?)result["effect"] == "unchanged");
                        // 除写进程的即时应答外，再由独立读取进程核实同一控件的最终值。
                        if ((bool?)result["verified"] == true)
                            result["verified"] = Satisfied(step, BatchTarget(Observe(), step, target));
                        Pending();
                        return result;
                    });
                    submitted++;
                    results.Add(new JsonObject { ["step"] = stepNo, ["operationId"] = (string?)outcome["operationId"],
                        ["delivery"] = (string?)outcome["delivery"], ["submitted"] = true });
                    if ((string?)outcome["delivery"] != "verified") return Finish("unverified");
                }
                verified++;
            }
            return Finish(null);
        }
        catch (Exception error) when (error is InvalidOperationException or OperationCanceledException or TimeoutException or IOException or JsonException)
        {
            if (error.Data["operationId"] is string id)
            {
                var delivery = error.Data["delivery"] as string;
                if (delivery == "pending") submitted++;
                results.Add(new JsonObject { ["step"] = stepNo, ["operationId"] = id, ["delivery"] = delivery });
            }
            if (error is AreaConflictException or WorkspaceChangedException)
            {
                Finish("interrupted");
                throw;
            }
            return Finish(limit.IsCancellationRequested || error is TimeoutException ? "timeout" :
                error.Message == L.Get("BatchUnsafe") ? "unsafe_or_ambiguous" : "interrupted");
        }
    }
}
