using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace MQVirtualDesktop;

/// <summary>把动作的条件参数同时用于 MCP 声明和运行时校验。</summary>
static class ToolRules
{
    internal sealed record Variant(string[] Actions, string[] Required, string[] Optional);
    public static readonly Dictionary<string, Variant[]> Variants = new()
    {
        ["element"] =
        [
            new(["focus", "invoke", "toggle", "select", "expand", "collapse", "scroll_into_view"], [], []),
            new(["set_value"], ["value"], []),
            new(["set_range"], ["number"], []),
            new(["scroll"], ["direction"], ["amount"])
        ],
        ["window"] =
        [
            new(["focus", "raise", "fit"], [], []),
            new(["set_bounds"], ["x", "y", "width", "height"], [])
        ]
    };

    // ctrl、control、shift、alt 各自只出现一次首字母。跨大小写检查重复，兼容 JSON Schema 正则。
    const string Modifier = @"(?:[cC](?:[tT][rR][lL]|[oO][nN][tT][rR][oO][lL])|[sS][hH][iI][fF][tT]|[aA][lL][tT])";
    public const string ModifierPattern = @"^(?!.*[cC].*[cC])(?!.*[sS].*[sS])(?!.*[aA].*[aA])(?:" +
        Modifier + @"(?:\+" + Modifier + @"){0,2})?(?![\s\S])";

    public static readonly string[] Conditions = ["name", "role", "automationId", "text"];
    public static readonly string[] Region = ["x", "y", "width", "height"];

    public static void Describe(string name, JsonObject schema)
    {
        var fields = schema["properties"]!.AsObject();
        if (name == "launch")
        {
            schema["oneOf"] = new JsonArray(
                new JsonObject { ["required"] = new JsonArray("command"), ["properties"] = new JsonObject { ["folder"] = false } },
                new JsonObject { ["required"] = new JsonArray("folder"),
                    ["properties"] = new JsonObject { ["command"] = false, ["args"] = false } });
        }
        if (Variants.TryGetValue(name, out var variants))
        {
            var branches = new JsonArray();
            foreach (var variant in variants)
            {
                var props = new JsonObject { ["action"] = new JsonObject { ["enum"] = new JsonArray(variant.Actions.Select(a => (JsonNode)a).ToArray()) } };
                foreach (var field in fields.Select(p => p.Key).Except([name, "action"])
                    .Except(variant.Required).Except(variant.Optional)) props[field] = false;
                branches.Add(new JsonObject { ["properties"] = props, ["required"] = new JsonArray(variant.Required.Select(k => (JsonNode)k).ToArray()) });
            }
            schema["oneOf"] = branches;
        }
        if (name == "wait_window")
        {
            schema["if"] = new JsonObject { ["required"] = new JsonArray("window") };
            schema["then"] = new JsonObject { ["properties"] = new JsonObject { ["pid"] = false, ["query"] = false } };
            schema["else"] = new JsonObject { ["properties"] = new JsonObject
                { ["state"] = new JsonObject { ["enum"] = new JsonArray("appeared", "responsive") } } };
        }
        if (name is "wait" or "scroll_find")
        {
            schema["anyOf"] = new JsonArray(Conditions.Select(k => (JsonNode)new JsonObject
                { ["required"] = new JsonArray(k) }).ToArray());
            schema["not"] = new JsonObject
            {
                ["required"] = new JsonArray("state", "text"),
                ["properties"] = new JsonObject { ["state"] = new JsonObject { ["const"] = "missing" } }
            };
        }
        if (name is "screenshot" or "wait_stable")
        {
            var together = new JsonObject();
            foreach (var k in Region) together[k] = new JsonArray(Region.Where(v => v != k).Select(v => (JsonNode)v).ToArray());
            schema["dependentRequired"] = together;
        }
        if (name is "click" or "mouse_move" or "scroll" or "drag")
        {
            schema["allOf"] = new JsonArray(new JsonObject
            {
                ["if"] = new JsonObject { ["required"] = new JsonArray("space"),
                    ["properties"] = new JsonObject { ["space"] = new JsonObject { ["const"] = "image" } } },
                ["then"] = new JsonObject { ["required"] = new JsonArray("observation") }
            });
        }
        if (name == "inspect")
        {
            schema["if"] = new JsonObject { ["anyOf"] = new JsonArray(
                new JsonObject { ["required"] = new JsonArray("zoom") }, new JsonObject { ["required"] = new JsonArray("labels") }) };
            schema["then"] = new JsonObject { ["required"] = new JsonArray("includeScreenshot"),
                ["properties"] = new JsonObject { ["includeScreenshot"] = new JsonObject { ["const"] = true } } };
        }
        if (name == "click")
        {
            schema["oneOf"] = new JsonArray(
                new JsonObject { ["required"] = new JsonArray("x", "y"), ["properties"] = new JsonObject { ["label"] = false } },
                new JsonObject { ["required"] = new JsonArray("observation", "label"),
                    ["properties"] = new JsonObject { ["x"] = false, ["y"] = false, ["space"] = false } });
            schema["if"] = new JsonObject
            {
                ["required"] = new JsonArray("input"),
                ["properties"] = new JsonObject { ["input"] = new JsonObject { ["const"] = "message" } }
            };
            schema["then"] = new JsonObject
            {
                ["properties"] = new JsonObject
                {
                    ["button"] = new JsonObject { ["const"] = "left" },
                    ["count"] = new JsonObject { ["const"] = 1 },
                    ["modifiers"] = new JsonObject { ["const"] = "" }
                }
            };
        }
    }

    public static string? Check(string name, JsonObject args)
    {
        if (name == "launch" && (args["folder"] != null ? args.ContainsKey("command") || args.ContainsKey("args") ||
            ((string)args["folder"]!).Length > ToolLimits.FolderCharacters : !args.ContainsKey("command")))
            return L.Get("InvalidToolArgs");
        if (Variants.TryGetValue(name, out var variants))
        {
            var action = (string?)args["action"];
            var variant = variants.FirstOrDefault(v => v.Actions.Contains(action));
            if (variant == null || !variant.Required.All(args.ContainsKey) ||
                args.Any(a => a.Key != name && a.Key is not ("action" or "op" or "owner" or "test") &&
                    !variant.Required.Contains(a.Key) && !variant.Optional.Contains(a.Key)))
                return L.Get("InvalidToolArgs");
        }
        if (name == "wait_window" && (args.ContainsKey("window") ? args.ContainsKey("pid") || args.ContainsKey("query") :
            (string?)args["state"] == "closed")) return L.Get("InvalidToolArgs");
        if (name is "wait" or "scroll_find")
        {
            if (!Conditions.Any(args.ContainsKey)) return L.Get("ConditionRequired");
            if ((string?)args["state"] == "missing" && args.ContainsKey("text")) return L.Get("MissingCondition");
        }
        if (name is "screenshot" or "wait_stable" && Region.Any(args.ContainsKey) && !Region.All(args.ContainsKey))
            return L.Get("IncompleteRegion");
        if ((args["observation"] ?? args["taskId"] ?? args["usageId"]) is JsonValue reference && (!Guid.TryParseExact((string?)reference, "N", out var id) ||
            id.ToString("N") != (string?)reference)) return L.Get("InvalidToolArgs");
        if ((string?)args["space"] == "image" && args["observation"] == null) return L.Get("InvalidToolArgs");
        if (name == "inspect" && (args.ContainsKey("labels") || args.ContainsKey("zoom")) && (bool?)args["includeScreenshot"] != true)
            return L.Get("InvalidToolArgs");
        if (name == "click" && (args.ContainsKey("label") ?
            args["observation"] == null || args.ContainsKey("x") || args.ContainsKey("y") || args.ContainsKey("space") :
            args["x"] == null || args["y"] == null)) return L.Get("InvalidToolArgs");
        if (name == "click" && (string?)args["input"] == "message" && ((string?)args["button"] is not (null or "left")
            || (int?)args["count"] is not (null or 1) || !string.IsNullOrEmpty((string?)args["modifiers"])))
            return L.Get("ClickMode");
        if ((string?)args["modifiers"] is string modifiers && !Regex.IsMatch(modifiers, ModifierPattern))
            return L.Get("InvalidToolArgs");
        return null;
    }
}
