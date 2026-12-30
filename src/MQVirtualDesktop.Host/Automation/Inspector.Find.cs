using System.Text.Json;
using System.Text.Json.Nodes;

namespace MQVirtualDesktop;

sealed partial class Inspector
{
    internal static bool SameElement(JsonObject node, ElementTarget reference)
    {
        var current = node.Deserialize<ElementTarget>(JsonSerializerOptions.Web);
        return current != null && current.ProcessId == reference.ProcessId && current.Role == reference.Role &&
            current.Name == reference.Name && current.AutomationId == reference.AutomationId &&
            current.RuntimeId.Length > 0 && current.RuntimeId.SequenceEqual(reference.RuntimeId) &&
            current.Path.SequenceEqual(reference.Path);
    }

    internal static string PageAction(double? percent, double? prior, bool forward, bool recheck, int steps, int maximum)
    {
        if (percent is not double value || !double.IsFinite(value) || value is < 0 or > 100)
            throw new InvalidOperationException(L.Get("ControlUnavailable"));
        bool boundary = forward ? value >= 100 : value <= 0;
        bool stuck = prior.HasValue && Math.Abs(value - prior.Value) < 0.000001;
        if (boundary || stuck) return !recheck ? "recheck" : boundary ? "boundary" : "unchanged";
        return steps >= maximum ? "limit" : "scroll";
    }

    static JsonObject Find(Layer layer, WindowTarget window, JsonObject q, Action guard, Action check)
    {
        var scope = q["_scope"]!.Deserialize<ElementTarget>()!;
        if (!scope.Actions.Contains("scroll")) throw new InvalidOperationException(L.Get("NotOffered"));
        int maximum = (int?)q["maxSteps"] ?? 10;
        using var budget = new CancellationTokenSource((int?)q["timeout"] ?? 12000);
        string direction = (string?)q["direction"] ?? "down";
        bool horizontal = direction is "left" or "right", forward = direction is "down" or "right";
        var request = new JsonObject
        {
            ["_scope"] = q["_scope"]!.DeepClone(), ["maxElements"] = ToolLimits.Elements, ["maxDepth"] = ToolLimits.Depth,
            ["name"] = (string?)q["name"], ["automationId"] = (string?)q["automationId"]
        };
        var scroll = new JsonObject { ["action"] = "scroll", ["direction"] = direction, ["amount"] = "large" };
        void Pending() { guard(); budget.Token.ThrowIfCancellationRequested(); }
        void Ready()
        {
            Pending();
            check();
            WindowAccess.Actionable(window);
        }
        double? prior = null;
        int steps = 0, rechecks = 0;
        bool recheck = false;
        string? operation = null, delivery = null;
        JsonObject Finish(string reason, JsonObject? result = null)
        {
            guard();
            result ??= new();
            result["steps"] = steps;
            result["rechecks"] = rechecks;
            result["matched"] = reason == "found";
            result["reason"] = reason;
            if (operation != null)
            {
                result["operationId"] = operation;
                result["delivery"] = delivery;
            }
            return result;
        }
        try
        {
            while (true)
            {
                var result = Layers.Visit(layer, Pending, () =>
                {
                    SensitivePolicy.Check(layer, Pending, cancel: budget.Token);
                    return layer.Reader.Read(window, request, Ready, budget.Token);
                });
                var nodes = result["elements"]!.AsArray();
                if (!DesktopWait.HasRoot(nodes)) throw new InvalidOperationException(L.Get("ControlUnavailable"));
                var container = nodes.OfType<JsonObject>().SingleOrDefault(n => SameElement(n, scope)) ??
                    throw new InvalidOperationException(L.Get("Stale"));
                var matches = DesktopWait.Selected(nodes, q).Where(n =>
                {
                    var path = n["path"]!.Deserialize<int[]>()!;
                    return path.Length > scope.Path.Length && path.AsSpan().StartsWith(scope.Path) &&
                        (bool?)n["offscreen"] == false && n["bounds"] != null;
                }).ToArray();
                double? percent = (double?)container["scroll"]?[horizontal ? "horizontalPercent" : "verticalPercent"];
                string next = matches.Length > 0 ? "found" : PageAction(percent, prior, forward, recheck, steps, maximum);
                if (next is not ("recheck" or "scroll"))
                {
                    DesktopWait.Keep(result, matches);
                    Layers.Visit(layer, Pending, () =>
                    {
                        SensitivePolicy.Check(layer, Pending, cancel: budget.Token);
                        Ready();
                        Bind(layer, result);
                        return true;
                    });
                    Pending();
                    return Finish(next, result);
                }
                prior = percent;
                recheck = next == "recheck";
                if (recheck)
                {
                    rechecks++;
                    if (Common.Testing) TestFixture.PageRead(window.Pid);
                }
                else
                {
                    if ((bool?)container["scroll"]?[horizontal ? "horizontal" : "vertical"] != true)
                        throw new InvalidOperationException(L.Get("ControlUnavailable"));
                    var action = layer.Actions.Track("scroll", () => Layers.Run(layer, Pending,
                        () => AutomationWorker.Execute(window, scroll, scope, Ready, layer, cancel: budget.Token)));
                    operation = (string?)action["operationId"];
                    delivery = (string?)action["delivery"];
                    steps++;
                    if (delivery != "verified" && (string?)action["effect"] != "unchanged") return Finish("unverified");
                }
                // 末页只读复查。只有新内容令滚动位置离开边界，才继续在原容器内滚动。
                if (budget.Token.WaitHandle.WaitOne(recheck ? 350 : 150)) budget.Token.ThrowIfCancellationRequested();
            }
        }
        catch (Exception ex) when (budget.IsCancellationRequested && ex is OperationCanceledException or TimeoutException)
        {
            if (ex.Data["operationId"] is string id)
            {
                operation = id;
                delivery = ex.Data["delivery"] as string;
                if (delivery == "pending") steps++;
            }
            return Finish("timeout");
        }
    }
}
