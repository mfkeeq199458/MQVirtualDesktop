using System.Text.Json.Nodes;

namespace MQVirtualDesktop;

// Only the discovery surface and the discriminator change. Validation, routing and all action guards
// still use the original operation (including the original per-operation timeout and region rules).
internal static class CompactTools
{
    sealed record Group(string Name, string Key, string Description, Dictionary<string, string> Routes);
    static readonly Group[] Groups =
    [
        new("mouse", "action", "CompactMouse", new() { ["click"] = "click", ["move"] = "mouse_move", ["drag"] = "drag", ["scroll"] = "scroll" }),
        new("keyboard", "action", "CompactKeyboard", new() { ["key"] = "key", ["type"] = "type" }),
        new("wait", "target", "CompactWait", new() { ["element"] = "wait", ["window"] = "wait_window", ["stable"] = "wait_stable" })
    ];
    static readonly HashSet<string> Hidden = Groups.SelectMany(g => g.Routes.Values).Except(["wait"])
        .Concat(["capabilities", "ensure_ready", "scroll_find"]).ToHashSet();

    internal static string Resolve(string name, JsonObject args)
    {
        if (Hidden.Contains(name)) return "";
        if (Groups.FirstOrDefault(g => g.Name == name) is { } group)
        {
            if (!args.Remove(group.Key, out var value) || value is not JsonValue v || !v.TryGetValue<string>(out var action)) return "";
            return group.Routes.GetValueOrDefault(action) ?? "";
        }
        if (name == "element" && (string?)args["action"] == "scroll_find")
        {
            args.Remove("action");
            return "scroll_find";
        }
        if (name == "launch" && args.Remove("prepareOnly", out var prepare))
            return prepare is JsonValue p && p.TryGetValue<bool>(out var only) && only ? "ensure_ready" : "";
        if (name == "status" && args.Remove("details", out var details))
            return details is JsonValue d && d.TryGetValue<bool>(out var enabled) && enabled ? "capabilities" : "";
        return name;
    }

    static readonly JsonArray Definitions = Build();
    internal static JsonNode List() => Definitions.DeepClone();
    static JsonArray Build()
    {
        var all = ToolCatalog.List().AsArray().OfType<JsonObject>().ToDictionary(t => (string)t["name"]!);
        JsonObject Schema(string name) => all[name]["inputSchema"]!.DeepClone().AsObject();
        var result = new JsonArray();
        foreach (var (name, tool) in all)
            if (!Hidden.Contains(name) && name is not ("wait" or "element" or "status" or "launch")) result.Add(tool.DeepClone());

        void Merge(string name, string description, params JsonObject[] branches)
        {
            var fields = new JsonObject();
            foreach (var branch in branches)
                foreach (var (key, value) in branch["properties"]!.AsObject())
                    if (!fields.ContainsKey(key)) fields[key] = value!.DeepClone();
                    else if (!JsonNode.DeepEquals(fields[key], value)) fields[key] = new JsonObject();
            // Hoist identical constraints and leave only the differences in the matching branch.
            foreach (var branch in branches)
            {
                var properties = branch["properties"]!.AsObject();
                branch.Remove("type");
                branch.Remove("additionalProperties");
                foreach (var (key, value) in fields)
                    if (!properties.ContainsKey(key)) properties[key] = false;
                    else if (JsonNode.DeepEquals(value, properties[key])) properties.Remove(key);
            }
            var definition = new JsonObject
            {
                ["name"] = name, ["description"] = L.Get(description),
                ["inputSchema"] = new JsonObject { ["type"] = "object", ["properties"] = fields,
                    ["additionalProperties"] = false, ["oneOf"] = new JsonArray(branches) }
            };
            if (name is "wait" or "status") definition["annotations"] = all[name]["annotations"]!.DeepClone();
            result.Add(definition);
        }
        JsonObject Tagged(string op, string key, JsonNode tag)
        {
            var schema = Schema(op);
            schema["properties"]![key] = new JsonObject { ["const"] = tag };
            schema["required"]!.AsArray().Add(key);
            return schema;
        }
        foreach (var group in Groups)
            Merge(group.Name, group.Description, group.Routes.Select(kv => Tagged(kv.Value, group.Key, kv.Key)).ToArray());
        Merge("element", "CompactElement", Schema("element"), Tagged("scroll_find", "action", "scroll_find"));
        Merge("launch", "CompactLaunch", Schema("launch"), Tagged("ensure_ready", "prepareOnly", true));
        Merge("status", "CompactStatus", Schema("status"), Tagged("capabilities", "details", true));
        return result;
    }
}
