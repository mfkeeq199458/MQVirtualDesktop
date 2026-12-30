using System.Diagnostics;
using System.Text.Json.Nodes;

namespace MQVirtualDesktop;

internal static class DesktopWait
{
    public static async Task<JsonObject> RunAsync(JsonObject args,
        Func<JsonObject, CancellationToken, Task<JsonObject>> observe, CancellationToken cancel)
    {
        int milliseconds = (int?)args["timeout"] ?? 5000;
        var watch = Stopwatch.StartNew();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        // 零超时只观察一次，仍受工作进程时限约束。
        if (milliseconds > 0) deadline.CancelAfter(milliseconds);
        var request = new JsonObject
        {
            ["maxElements"] = ToolLimits.Elements, ["maxDepth"] = ToolLimits.Depth,
            ["name"] = (string?)args["name"], ["automationId"] = (string?)args["automationId"]
        };
        JsonObject? result = null;
        bool matched = false;
        try
        {
            do
            {
                deadline.Token.ThrowIfCancellationRequested();
                result = await observe(request, deadline.Token).ConfigureAwait(false);
                // 提供程序可能忽略取消，迟到的观察不能算作在期限内成功。
                cancel.ThrowIfCancellationRequested();
                if (milliseconds > 0 && (deadline.IsCancellationRequested || watch.ElapsedMilliseconds >= milliseconds)) break;
                matched = Matches(result, args);
                if (matched || milliseconds == 0) break;
                await Task.Delay(250, deadline.Token).ConfigureAwait(false);
            } while (watch.ElapsedMilliseconds < milliseconds);
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested) { }
        if (!matched || result == null) throw new TimeoutException(L.Get("WaitFailed"));
        if ((bool?)args["matchesOnly"] == true) Keep(result, Selected(result["elements"]!.AsArray(), args));
        result["matched"] = true;
        result["waitElapsedMs"] = watch.ElapsedMilliseconds;
        return result;
    }

    // 正常的观察总以目标窗口的根控件开头。空树不能作为恢复写入或判断消失的依据。
    internal static bool HasRoot(JsonArray nodes) =>
        nodes.Count > 0 && nodes[0] is JsonObject root && (int?)root["depth"] == 0 && (string?)root["id"] == "e0";

    internal static JsonObject[] Selected(JsonArray elements, JsonObject args)
    {
        bool Select(JsonObject item)
        {
            foreach (string field in new[] { "automationId", "name", "role" })
            {
                if ((string?)args[field] is not { } expected) continue;
                // 长属性在工作进程内按原文核对，不能凭显示前缀判断相等或消失。
                if (!((bool?)item[field + "Exact"] ?? (string?)item[field] == expected)) return false;
            }
            if ((string?)args["text"] is { } text && !new[] { "name", "text" }.Any(f => ((string?)item[f] ?? "").Contains(text, StringComparison.OrdinalIgnoreCase))) return false;
            return true;
        }
        return elements.OfType<JsonObject>().Where(Select).Where(e => (string?)args["state"] switch
        {
            "enabled" => (bool?)e["enabled"] == true, "disabled" => (bool?)e["enabled"] == false, _ => true
        }).ToArray();
    }

    // 必须先使用未经裁剪的观察判定条件，再保留匹配项与完整祖先链。引用只在执行端最后签发。
    internal static void Keep(JsonObject result, JsonObject[] chosen)
    {
        var elements = result["elements"]!.AsArray();
        var index = elements.OfType<JsonObject>().ToDictionary(e => (string)e["id"]!);
        var keep = new HashSet<string>();
        foreach (var node in chosen)
        {
            JsonObject? current = node;
            while (current != null && keep.Add((string)current["id"]!))
                current = (string?)current["parent"] is { } parent ? index.GetValueOrDefault(parent) : null;
        }
        keep.Add("e0");
        result["matches"] = new JsonArray(chosen.Select(e => e["id"]!.DeepClone()).ToArray());
        result["matchCount"] = chosen.Length;
        int total = elements.Count;
        for (int i = elements.Count - 1; i >= 0; i--)
            if (!keep.Contains((string)elements[i]!["id"]!)) elements.RemoveAt(i);
        result["omitted"] = total - elements.Count;
    }

    internal static bool Matches(JsonObject result, JsonObject args)
    {
        if (result["elements"] is not JsonArray elements || !HasRoot(elements)) return false;
        var selected = Selected(elements, args);
        return ((string?)args["state"] ?? "exists") switch
        {
            "missing" => selected.Length == 0 && (bool?)result["truncated"] == false
                && result["warnings"] is JsonArray { Count: 0 } && (string?)args["text"] is null,
            "enabled" => selected.Any(e => (bool?)e["enabled"] == true),
            "disabled" => selected.Any(e => (bool?)e["enabled"] == false),
            "exists" => selected.Length > 0,
            _ => false
        };
    }
}
