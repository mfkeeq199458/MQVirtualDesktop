using System.Text.Json.Nodes;

namespace MQVirtualDesktop;

/// <summary>工具声明和参数校验共用同一份 schema。每次列出工具返回独立的 JSON 树。</summary>
static class ToolCatalog
{
    static JsonObject Tool(string name, string description, JsonObject? props = null, params string[] required)
    {
        var fields = props ?? new JsonObject();
        if (name is "screenshot" or "wait_stable" or "window" or "click" or "mouse_move" or "scroll")
        {
            fields["x"] = Range("PixelX", 0, int.MaxValue);
            fields["y"] = Range("PixelY", 0, int.MaxValue);
            if (name is "screenshot" or "wait_stable" or "window")
            {
                fields["width"] = Range("PixelWidth", 1, int.MaxValue);
                fields["height"] = Range("PixelHeight", 1, int.MaxValue);
            }
        }
        if (name is "click" or "mouse_move" or "drag" or "scroll")
        {
            fields["observation"] = Property("string", "FrameRef");
            fields["space"] = Property("string", "CoordinateSpace", "area", "image");
            if (name == "click") fields["label"] = Range("LabelNumber", 1, ToolLimits.Labels);
        }
        if (name is "screenshot" or "inspect")
        {
            fields["zoom"] = Range("Zoom", 1, 4);
            fields["labels"] = Property("boolean", "FrameLabels");
        }
        if (name is "mouse_move" or "scroll") fields["input"] = Property("string", "PointerRoute", "auto", "message", "real");
        if (name is "click" or "drag")
        {
            fields["button"] = Property("string", "ButtonName", "left", "right", "middle");
            fields["modifiers"] = Property("string", name == "click" ? "ClickKeys" : "DragKeys");
        }
        var schema = new JsonObject
        {
            ["type"] = "object", ["properties"] = fields, ["additionalProperties"] = false,
            ["required"] = new JsonArray(required.Select(k => (JsonNode)k).ToArray())
        };
        foreach (var (key, value) in fields)
        {
            var field = value!.AsObject();
            if ((string?)field["type"] != "string" || field.ContainsKey("enum")) continue;
            field["maxLength"] = name switch { "ask_user" => 500, "type" => ToolLimits.TypeCharacters, _ => 8192 };
            if (key == "folder") field["maxLength"] = ToolLimits.FolderCharacters;
            bool nonblank = key is "observation" or "container" or "subtree" or "message" or "query" or "command" or "folder" or "window" or "element" or "keys" || name is "wait" or "scroll_find";
            field["pattern"] = nonblank ? @"^(?=[\s\S]*\S)[^\u0000]+$" : @"^[^\u0000]*$";
            if (nonblank || name == "type") field["minLength"] = 1;
            if (key is "observation" or "taskId" or "usageId")
            {
                field["pattern"] = "^[0-9a-f]{32}$";
                field["minLength"] = 32;
                field["maxLength"] = 32;
            }
            if (key == "modifiers")
            {
                field["maxLength"] = "control+shift+alt".Length;
                field["pattern"] = ToolRules.ModifierPattern;
            }
        }
        ToolRules.Describe(name, schema);
        var tool = new JsonObject { ["name"] = name, ["description"] = L.Get(description), ["inputSchema"] = schema };
        if (name is "list_tasks" or "status" or "screenshot" or "wait_stable" or "list_windows" or "inspect" or "wait" or "wait_window" or "capabilities")
            tool["annotations"] = new JsonObject { ["readOnlyHint"] = true };
        if (name is "enable_child_sessions" or "force_end_task" or "finish_task")
            tool["annotations"] = new JsonObject { ["readOnlyHint"] = false, ["destructiveHint"] = true };
        return tool;
    }

    static JsonObject Property(string type, string key, params string[] choices)
    {
        var property = new JsonObject { ["type"] = type, ["description"] = L.Get(key) };
        if (choices.Length != 0) property["enum"] = new JsonArray(choices.Select(c => (JsonNode)c).ToArray());
        return property;
    }

    static JsonObject Range(string key, int min, int max) => new()
    {
        ["type"] = "integer", ["description"] = L.Get(key), ["minimum"] = min, ["maximum"] = max
    };

    static readonly JsonArray Definitions =
    [
        Tool("status", "DesktopStatus"),
        Tool("enable_child_sessions", "EnableTool"),
        Tool("ensure_ready", "EnsureReady"),
        Tool("list_tasks", "ListTasks"),
        Tool("finish_task", "FinishTask", new() { ["usageId"] = Property("string", "UsageId") }),
        Tool("force_end_task", "ForceEndTool", new JsonObject
        {
            ["taskId"] = Property("string", "ForceTaskId")
        }, "taskId"),
        Tool("screenshot", "Screenshot"),
        Tool("capabilities", "Capabilities",
            new JsonObject { ["probeCapture"] = Property("boolean", "ProbeCapture") }),
        Tool("ask_user", "AskUser", new JsonObject
        {
            ["message"] = Property("string", "HelpMessage"), ["timeout"] = Range("HelpTimeout", 1000, 86400000)
        }, "message"),
        Tool("wait_stable", "WaitStable", new JsonObject { ["timeout"] = Range("StableTime", 300, 5000),
            ["observation"] = Property("string", "FrameBaseline"), ["waitForChange"] = Property("boolean", "WaitForChange") }),
        Tool("click", "Click",
            new JsonObject
            {
                ["input"] = Property("string", "ClickMode", "auto", "message", "real"),
                ["count"] = Range("ClickCount", 1, 3)
            }),
        Tool("mouse_move", "Move", new(), "x", "y"),
        Tool("drag", "Drag",
            new JsonObject
            {
                ["path"] = new JsonObject
                {
                    ["type"] = "array",
                    ["description"] = L.Get("PathPoints"),
                    ["minItems"] = 2, ["maxItems"] = ToolLimits.DragPoints,
                    ["items"] = new JsonObject { ["type"] = "array", ["minItems"] = 2, ["maxItems"] = 2,
                        ["items"] = new JsonObject { ["type"] = "integer", ["minimum"] = 0, ["maximum"] = int.MaxValue } },
                },
            }, "path"),
        Tool("scroll", "Scroll",
            new JsonObject
            {
                ["direction"] = Property("string", "Direction", "up", "down", "left", "right"),
                ["amount"] = Range("Notches", 1, 30),
                ["waitStable"] = Property("boolean", "ScrollWait")
            }, "x", "y"),
        Tool("key", "Key",
            new JsonObject { ["keys"] = Property("string", "Chords") }, "keys"),
        Tool("type", "Type", new JsonObject { ["text"] = Property("string", "TextToType"),
            ["intervalMs"] = Range("CharacterDelay", 0, ToolLimits.CharacterDelayMs) }, "text"),
        Tool("launch", "Launch",
            new JsonObject
            {
                ["command"] = Property("string", "ExePath"),
                ["args"] = Property("string", "Arguments"),
                ["folder"] = Property("string", "FolderPath"),
            }),
        Tool("window", "WindowAction",
            new JsonObject
            {
                ["window"] = Property("string", "WindowRef"),
                ["action"] = Property("string", "WindowOperation", ToolRules.Variants["window"].SelectMany(v => v.Actions).ToArray())
            }, "window", "action"),
        Tool("inspect", "Inspect",
            new JsonObject
            {
                ["window"] = Property("string", "WindowRef"),
                ["maxElements"] = Range("MaxElements", 1, ToolLimits.Elements),
                ["maxDepth"] = Range("MaxDepth", 0, ToolLimits.Depth),
                ["maxTextChars"] = Range("MaxTextChars", 0, 12000),
                ["includeOffscreen"] = Property("boolean", "IncludeOffscreen"),
                ["includeScreenshot"] = Property("boolean", "IncludeScreenshot"),
                ["view"] = Property("string", "ControlView", "full", "outline", "changes"),
                ["subtree"] = Property("string", "Subtree"),
                ["document"] = Property("boolean", "DocumentSelection")
            }, "window"),
        Tool("wait", "Wait",
            new JsonObject
            {
                ["window"] = Property("string", "WindowRef"),
                ["text"] = Property("string", "ContainsText"),
                ["role"] = Property("string", "Role"),
                ["name"] = Property("string", "Name"),
                ["automationId"] = Property("string", "AutomationId"),
                ["matchesOnly"] = Property("boolean", "MatchesOnly"),
                ["state"] = Property("string", "WaitState", "exists", "enabled", "disabled", "missing"),
                ["timeout"] = Range("Timeout", 0, 20000),
            }, "window"),
        Tool("scroll_find", "ScrollFind", new JsonObject
        {
            ["window"] = Property("string", "WindowRef"),
            ["container"] = Property("string", "ScrollContainer"),
            ["direction"] = Property("string", "ControlDirection", "up", "down", "left", "right"),
            ["name"] = Property("string", "Name"), ["role"] = Property("string", "Role"),
            ["text"] = Property("string", "ContainsText"), ["automationId"] = Property("string", "AutomationId"),
            ["maxSteps"] = Range("ScrollLimit", 1, ToolLimits.ScrollSteps), ["timeout"] = Range("Timeout", 100, 20000)
        }, "window", "container"),
        Tool("batch", "Batch", new JsonObject
        {
            ["window"] = Property("string", "WindowRef"), ["steps"] = BatchRules.Schema(),
            ["timeout"] = Range("Timeout", 500, 20000)
        }, "window", "steps"),
        Tool("element", "Element",
            new JsonObject
            {
                ["element"] = Property("string", "ElementRef"),
                ["action"] = Property("string", "ControlAction", ToolRules.Variants["element"].SelectMany(v => v.Actions).ToArray()),
                ["value"] = Property("string", "NewValue"),
                ["number"] = Property("number", "RangeValue"),
                ["direction"] = Property("string", "ControlDirection", "up", "down", "left", "right"),
                ["amount"] = Property("string", "ScrollAmount", "small", "large"),
            }, "element", "action"),
        Tool("wait_window", "WaitWindow", new JsonObject
        {
            ["state"] = Property("string", "WindowState", "appeared", "responsive", "closed"),
            ["window"] = Property("string", "WindowRef"),
            ["pid"] = Range("FilterPid", 1, int.MaxValue),
            ["query"] = Property("string", "FilterQuery"),
            ["timeout"] = Range("Timeout", 0, 20000)
        }),
        Tool("list_windows", "Windows",
            new JsonObject
            {
                ["pid"] = Range("FilterPid", 1, int.MaxValue),
                ["query"] = Property("string", "FilterQuery"),
                ["offset"] = Range("WindowOffset", 0, int.MaxValue - ToolLimits.WindowPageSize)
            }),
        Tool("clipboard_read", "ReadClipboard"),
        Tool("clipboard_write", "WriteClipboard", new JsonObject { ["text"] = Property("string", "ClipboardText") }, "text"),
    ];

    static readonly Dictionary<string, JsonObject> Schemas = Definitions.OfType<JsonObject>()
        .ToDictionary(tool => (string)tool["name"]!, tool => tool["inputSchema"]!.AsObject());

    public static IEnumerable<string> Names => Schemas.Keys;
    public static JsonNode List() => Definitions.DeepClone();

    public static string? Validate(string name, JsonObject args, bool routed = false)
    {
        if (routed && name is ("status" or "enable_child_sessions" or "ensure_ready" or "finish_task")) return L.Get("UnknownTool");
        if (!Schemas.TryGetValue(name, out var schema)) return L.Get("UnknownTool");
        var properties = schema["properties"]!.AsObject();
        if (schema["required"]!.AsArray().Any(n => args[(string)n!] == null))
            return L.Get("InvalidToolArgs");
        foreach (var (key, value) in args)
        {
            if (routed && key is "owner" or "op" or "test") continue;
            if (properties[key] is not JsonObject property) return L.Get("InvalidToolArgs");
            bool valid = (string?)property["type"] switch
            {
                "integer" => value is JsonValue v && v.TryGetValue<int>(out int i) &&
                    i >= ((int?)property["minimum"] ?? int.MinValue) && i <= ((int?)property["maximum"] ?? int.MaxValue),
                "number" => value is JsonValue n && n.TryGetValue<double>(out var number) && double.IsFinite(number),
                "boolean" => value is JsonValue flag && flag.TryGetValue<bool>(out _),
                "string" => value is JsonValue str && str.TryGetValue<string>(out var text) && !text.Contains('\0') &&
                    (property["enum"] is JsonArray choices ? choices.Any(c => (string?)c == text) :
                        (int?)property["maxLength"] is int max && (text.Length <= max ||
                            text.Length <= 2 * max && text.EnumerateRunes().Count() <= max) &&
                        ((int?)property["minLength"] == null || (name == "type" ? text.Length != 0 : !string.IsNullOrWhiteSpace(text)))),
                "array" when key == "steps" => value is JsonArray steps && BatchRules.Valid(steps),
                "array" => value is JsonArray a && a.Count is >= 2 and <= ToolLimits.DragPoints &&
                    a.All(p => p is JsonArray pair && pair.Count == 2 && pair.All(z => z is JsonValue n && n.TryGetValue<int>(out int v) && v >= 0)),
                _ => false
            };
            if (!valid) return L.Get("InvalidFormat");
        }
        return ToolRules.Check(name, args);
    }
}
