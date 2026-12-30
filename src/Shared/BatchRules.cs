using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace MQVirtualDesktop;

/// <summary>整组只允许可读回的表单动作。选择器不能携带任务、窗口、凭据或任意按键。</summary>
static class BatchRules
{
    static readonly string[] Actions = ["set_value", "check_value", "set_checked", "check_checked", "select", "expand", "collapse"];
    static readonly string[] Identity = ["automationId", "name", "role"];
    static readonly Regex Sensitive = new(
        @"password|passwd|pwd|passcode|secret|credential|one[-_ ]?time|verification.?code|(?:^|[^a-z])(pin|otp|cvv|cvc)(?:$|[^a-z])|sign.?in|log.?in|payment|pay\b|delete|erase|send|submit|overwrite|confirm|密码|口令|凭据|验证码|校验码|支付|付款|转账|登录|登陆|发送|提交|删除|覆盖|确认",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(80));

    public static bool Restricted(string text) => Sensitive.IsMatch(text);

    public static JsonObject Schema()
    {
        var fields = new JsonObject
        {
            ["action"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray(Actions.Select(a => (JsonNode)a).ToArray()) },
            ["value"] = new JsonObject { ["type"] = "string", ["maxLength"] = ToolLimits.StepText, ["pattern"] = @"^[^\u0000\r\n\t]*$" },
            ["checked"] = new JsonObject { ["type"] = "boolean" }
        };
        foreach (var name in Identity)
            fields[name] = new JsonObject { ["type"] = "string", ["minLength"] = 1, ["maxLength"] = 256, ["pattern"] = @"^(?=[\s\S]*\S)[^\u0000]+$" };
        var branches = new JsonArray();
        foreach (string action in Actions)
        {
            string? extra = Extra(action);
            var properties = new JsonObject { ["action"] = new JsonObject { ["const"] = action } };
            foreach (var option in new[] { "value", "checked" }) if (option != extra) properties[option] = false;
            branches.Add(new JsonObject { ["properties"] = properties,
                ["required"] = extra == null ? new JsonArray() : new JsonArray(extra) });
        }
        return new()
        {
            ["type"] = "array", ["minItems"] = 1, ["maxItems"] = ToolLimits.BatchSteps, ["description"] = L.Get("BatchSteps"),
            ["items"] = new JsonObject
            {
                ["type"] = "object", ["properties"] = fields, ["additionalProperties"] = false,
                ["required"] = new JsonArray("action"), ["oneOf"] = branches,
                ["anyOf"] = new JsonArray(new JsonObject { ["required"] = new JsonArray("automationId") },
                    new JsonObject { ["required"] = new JsonArray("name") })
            }
        };
    }

    static string? Extra(string action) => action switch
    {
        "set_value" or "check_value" => "value", "set_checked" or "check_checked" => "checked", _ => null
    };

    // JSON Schema 的 maxLength 按 Unicode 标量计数，与普通工具参数一致。
    static bool Fits(string text, int maximum) => text.Length <= maximum ||
        text.Length <= maximum * 2 && text.EnumerateRunes().Count() <= maximum;

    public static bool Valid(JsonArray steps)
    {
        if (steps.Count is < 1 or > ToolLimits.BatchSteps) return false;
        foreach (var step in steps)
        {
            if (step is not JsonObject obj || obj["action"] is not JsonValue v || !v.TryGetValue<string>(out var action)
                || !Actions.Contains(action) || !obj.ContainsKey("automationId") && !obj.ContainsKey("name")) return false;
            string? extra = Extra(action);
            foreach (var (key, field) in obj)
            {
                if (key == "action" || key == extra) continue;
                if (!Identity.Contains(key) || field is not JsonValue value || !value.TryGetValue<string>(out var text) ||
                    string.IsNullOrWhiteSpace(text) || !Fits(text, 256) || text.Contains('\0') || Restricted(text)) return false;
            }
            if (extra == "value" && (obj[extra] is not JsonValue s || !s.TryGetValue<string>(out var content) ||
                !Fits(content, ToolLimits.StepText) || content.IndexOfAny(['\0', '\r', '\n', '\t']) >= 0)) return false;
            if (extra == "checked" && (obj[extra] is not JsonValue flag || !flag.TryGetValue<bool>(out _))) return false;
        }
        return true;
    }
}
