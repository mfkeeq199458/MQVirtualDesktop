using System.Text.Json.Nodes;

namespace MQVirtualDesktop;

/// <summary>跨次观察只保存结构比较所需的运行时标识和状态摘要。不保存正文、选区或图片。</summary>
sealed class ObservationView
{
    Dictionary<string, int>? previous;
    (Guid Instance, int Scope, int Popups) context;

    public void Clear() => previous = null;

    static string Identity(JsonObject node) => node["runtimeId"] is JsonArray { Count: > 0 } path
        ? path.ToJsonString() : "p" + node["path"]?.ToJsonString();

    static int Signature(JsonObject node)
    {
        var hash = new HashCode();
        foreach (var name in new[] { "role", "automationId", "name", "bounds", "path", "focused", "enabled", "offscreen",
            "selected", "toggleState", "expandState", "range", "scroll", "actions" })
            hash.Add(node[name]?.ToJsonString());
        return hash.ToHashCode();
    }

    public void Project(JsonObject result, JsonObject request, Guid instance, int popups)
    {
        var nodes = result["elements"]!.AsArray();
        var scope = new HashCode();
        foreach (var key in new[] { "maxDepth", "maxElements", "maxTextChars", "includeOffscreen", "_scope" })
            scope.Add(request[key]?.ToJsonString());
        var next = (instance, scope.ToHashCode(), popups);
        var complete = (bool?)result["truncated"] == false && result["warnings"] is JsonArray { Count: 0 } &&
            DesktopWait.HasRoot(nodes);
        var current = new Dictionary<string, int>();
        var changed = new List<JsonObject>();
        var names = new Dictionary<string, int>();
        foreach (var node in nodes.OfType<JsonObject>())
        {
            var id = Identity(node);
            var signature = Signature(node);
            if (!current.TryAdd(id, signature)) complete = false;
            if (previous == null || !previous.TryGetValue(id, out int prior) || prior != signature) changed.Add(node);
            if ((string?)node["name"] is { Length: > 0 } name) names[name] = names.GetValueOrDefault(name) + 1;
        }
        foreach (var node in nodes.OfType<JsonObject>())
            if ((string?)node["name"] is { Length: > 0 } name && names[name] > 1) node["sameNameCount"] = names[name];
        string? view = (string?)request["view"];
        if (view == "changes")
        {
            if (complete && previous != null && context == next)
            {
                DesktopWait.Keep(result, changed.ToArray());
                result["removedCount"] = previous.Keys.Count(k => !current.ContainsKey(k));
                result["view"] = "changes";
            }
            else result["view"] = "full";
        }
        if (view == "outline")
        {
            foreach (var node in nodes.OfType<JsonObject>())
                foreach (string field in new[] { "className", "text", "selectedText", "password" }) node.Remove(field);
            result["view"] = "outline";
        }
        context = next;
        previous = complete ? current : null;
    }
}
