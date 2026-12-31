using System.Text.Json;
using System.Text.Json.Nodes;

namespace MQVirtualDesktop;

/// <summary>一个 MCP 服务实例只使用一条代理连接。验证模式仅允许启动自有窗口。</summary>
sealed class Mcp(bool testing, string? verificationOwner, AgentBinding agent)
{
    AgentClient client = new();
    bool HasFixture(string owner, bool releasableOnly = false)
    {
        var response = DesktopClient.Call(client, new() { ["op"] = "list_tasks", ["owner"] = owner }, true);
        return response["tasks"]!.AsArray().Any(t => (bool?)t?["own"] == true && (!releasableOnly ||
            (bool?)t!["canEnd"] == true && (bool?)t["cleanupPending"] != true && t["cleanupError"] == null));
    }
    bool fixtureStarted;

    public static void Run(bool testing = false, bool verifyCodex = false, bool shared = false)
    {
        var verificationOwner = testing && !verifyCodex ? Guid.NewGuid().ToString("N") : null;
        var server = new Mcp(testing, verificationOwner, AgentBinding.ForStdio(shared, verifyCodex));
        try { server.Serve(); }
        finally { server.client.Dispose(); }
    }

    void Serve()
    {
        var stdout = Console.Out;
        while (Console.In.ReadLine() is { } line)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            JsonObject? msg;
            JsonNode id;
            string method;
            try
            {
                msg = JsonNode.Parse(line, documentOptions: new() { AllowDuplicateProperties = false }) as JsonObject;
                if (msg == null || (string?)msg["jsonrpc"] != "2.0" || (string?)msg["method"] is not string name)
                { Reject(-32600, "InvalidRequest"); continue; }
                method = name;
                if (!msg.TryGetPropertyValue("id", out var requestId)) continue; // 通知无需响应。
                if (requestId?.GetValueKind() is not (JsonValueKind.Number or JsonValueKind.String))
                { Reject(-32600, "InvalidRequest"); continue; }
                // 在消息边界解码字符串，避免不完整的 UTF-16 代理对在写回时中断服务。
                id = requestId.GetValueKind() == JsonValueKind.String ? JsonValue.Create((string)requestId!)! : requestId.DeepClone();
            }
            catch (JsonException) { Reject(-32700, "ParseError"); continue; }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
            { Reject(-32600, "InvalidRequest"); continue; }

            var res = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id };
            try
            {
                if (msg.ContainsKey("params") && msg["params"] is not JsonObject)
                    throw new ArgumentException();
                switch (method)
                {
                    case "initialize":
                        var requested = (string?)msg["params"]?["protocolVersion"];
                        agent.Initialize((string?)msg["params"]?["clientInfo"]?["name"]);
                        res["result"] = new JsonObject
                        {
                            ["protocolVersion"] = requested is "2024-11-05" or "2025-03-26" or "2025-06-18" or "2025-11-25" ? requested : "2025-11-25",
                            ["instructions"] = L.Get("McpInstructions"),
                            ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                            ["serverInfo"] = new JsonObject
                            {
                                ["name"] = "mqvirtualdesktop", ["title"] = L.Get("ManagerTitle"),
                                ["version"] = System.Diagnostics.FileVersionInfo.GetVersionInfo(typeof(Mcp).Assembly.Location).ProductVersion
                            },
                        };
                        break;
                    case "ping":
                        res["result"] = new JsonObject();
                        break;
                    case "tools/list":
                        res["result"] = new JsonObject { ["tools"] = ToolCatalog.List() };
                        break;
                    case "tools/call":
                        var parameters = msg["params"]!.AsObject();
                        if ((string?)parameters["name"] is not string name ||
                            parameters.ContainsKey("arguments") && parameters["arguments"] is not JsonObject)
                            throw new ArgumentException();
                        res["result"] = CallTool(parameters, name, parameters["arguments"] as JsonObject ?? new());
                        break;
                    default:
                        res["error"] = new JsonObject { ["code"] = -32601, ["message"] = L.Get("MethodMissing") };
                        break;
                }
            }
            catch (Exception) { res["error"] = new JsonObject { ["code"] = -32602, ["message"] = L.Get("InvalidParams") }; }
            stdout.WriteLine(res.ToJsonString());
            stdout.Flush();
        }
        // 普通任务断线保留，只有验证程序主动释放自己的测试窗口。
        if (verificationOwner != null && fixtureStarted && HasFixture(verificationOwner, releasableOnly: true))
            DesktopClient.Call(client, new() { ["op"] = "release", ["owner"] = verificationOwner }, true);

        void Reject(int code, string key)
        {
            stdout.WriteLine(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = (object?)null, error = new { code, message = L.Get(key) } }));
            stdout.Flush();
        }
    }

    static JsonObject Text(string text, bool error = false) => new()
    {
        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
        ["isError"] = error,
    };

    JsonObject CallTool(JsonObject parameters, string name, JsonObject args)
    {
        try
        {
            if (ToolCatalog.Validate(name, args) is string error) return Text(error, true);
            var q = args.DeepClone().AsObject();
            q["op"] = name;
            if (verificationOwner != null) q["owner"] = verificationOwner;
            else
            {
                q["owner"] = agent.Require(parameters);
                q["agent"] = agent.Label;
            }
            if (testing && name == "launch")
            {
                string owner = (string)q["owner"]!;
                bool started = fixtureStarted && HasFixture(owner);
                bool second = started && (string?)args["command"] == "fixture-second";
                if (!second && (started || (string?)args["command"] != "fixture")) return Text(L.Get("FixtureOnly"), true);
                q = new() { ["op"] = "fixture", ["second"] = second, ["owner"] = owner };
            }
            if (name is "status" or "ensure_ready" || (!testing && name == "launch"))
            {
                if (testing) return Text(L.Get("FixtureOnly"), true);
                if (name == "status") return Text(DesktopStartup.Status().Describe());
                if (name == "launch")
                {
                    try
                    {
                        if ((string?)args["folder"] is string folder)
                            q["folder"] = LaunchTarget.Local(folder.Replace('/', '\\'));
                        else
                        {
                            var exe = ((string)args["command"]!).Replace('/', '\\');
                            LaunchTarget.Validate(exe);
                            q["command"] = exe;
                        }
                    }
                    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
                    {
                        return Text(ex.Message, true);
                    }
                }
                var desktop = DesktopStartup.Ensure();
                if (!desktop.Ready || name == "ensure_ready") return Text(desktop.Describe(), !desktop.Ready);
                if (client.BoundLaunch != desktop.Launch)
                {
                    client.Dispose();
                    client = new AgentClient(desktop.Launch);
                }
            }
            var r = DesktopClient.Call(client, q, testing);
            if (testing && name == "launch") fixtureStarted = true;
            // 图片单独作为 MCP 图像返回，避免在文本中重复传输 Base64。
            var picture = name == "screenshot" ? r : r["screenshot"] as JsonObject;
            if (picture != null && picture.Remove("png", out var png))
            {
                var reply = name == "screenshot" ? new JsonObject { ["content"] = new JsonArray() } : Text(r.ToJsonString());
                reply["content"]!.AsArray().Add(new JsonObject { ["type"] = "image", ["data"] = png, ["mimeType"] = "image/png" });
                if (name == "screenshot")
                    reply["content"]!.AsArray().Add(new JsonObject { ["type"] = "text", ["text"] = r.ToJsonString() });
                return reply;
            }
            return Text(r.ToJsonString());
        }
        catch (Exception ex) { return Text(ex.Message.TrimEnd('。') + L.Get("NoReplay"), true); }
    }
}
