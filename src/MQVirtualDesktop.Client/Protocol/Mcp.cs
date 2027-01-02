using System.Text.Json;
using System.Text.Json.Nodes;

namespace MQVirtualDesktop;

/// <summary>一个 MCP 服务实例只使用一条代理连接。验证模式仅允许启动自有窗口。</summary>
sealed class Mcp(bool testing, string? verificationOwner, AgentBinding agent, bool compact)
{
    readonly McpUsage usage = new();
    AgentClient client = new();
    bool HasFixture(string owner, bool releasableOnly = false)
    {
        var response = DesktopClient.Call(client, new() { ["op"] = "list_tasks", ["owner"] = owner }, true);
        return response["tasks"]!.AsArray().Any(t => (bool?)t?["own"] == true && (!releasableOnly ||
            (bool?)t!["canEnd"] == true && (bool?)t["cleanupPending"] != true && t["cleanupError"] == null));
    }
    bool fixtureStarted;

    public static void Run(bool testing = false, bool verifySession = false, bool shared = false, bool compact = false)
    {
        var verificationOwner = testing && !verifySession ? Guid.NewGuid().ToString("N") : null;
        var server = new Mcp(testing, verificationOwner, new AgentBinding(AgentBinding.ParentName(), shared), compact);
        try { server.Serve(); }
        finally { server.client.Dispose(); server.usage.Dispose(); }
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
                        res["result"] = new JsonObject { ["tools"] = compact ? CompactTools.List() : ToolCatalog.List() };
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
            usage.Flushed();
        }
        // 正常管道 EOF 由宿主登记重连宽限，只有验证程序主动释放自己的测试窗口。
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

    LifetimePipe Claim(string owner, string launch, bool resume = false)
    {
        var lease = usage.Join(owner, launch, resume);
        if (client.BoundLaunch != launch)
        {
            client.Dispose();
            client = new AgentClient(launch);
        }
        return lease;
    }

    JsonObject CallTool(JsonObject parameters, string name, JsonObject args)
    {
        try
        {
            if (compact) name = CompactTools.Resolve(name, args);
            if (ToolCatalog.Validate(name, args) is string error) return Text(error, true);
            var q = args.DeepClone().AsObject();
            q["op"] = name;
            if (verificationOwner != null) q["owner"] = verificationOwner;
            else
            {
                q["owner"] = agent.Require(parameters);
                q["agent"] = agent.Label;
            }
            string owner = (string)q["owner"]!;
            if (name == "enable_child_sessions")
            {
                if (testing) return Text(L.Get("FixtureOnly"), true);
                var result = DesktopStartup.Enable();
                return Text(result.Describe(), result.State != "Enabled");
            }
            if (name == "finish_task")
            {
                if (testing) return Text(L.Get("FixtureOnly"), true);
                var finished = usage.Finish(owner, (string?)args["usageId"]);
                return Text(finished.ToJsonString(), (bool?)finished["finished"] != true);
            }
            if (testing && name == "launch")
            {
                bool started = fixtureStarted && HasFixture(owner);
                bool second = started && (string?)args["command"] == "fixture-second";
                if (!second && (started || (string?)args["command"] != "fixture")) return Text(L.Get("FixtureOnly"), true);
                q = new() { ["op"] = "fixture", ["second"] = second, ["owner"] = owner };
            }
            // A shared server can outlive its host. Compare actual channels, not just owner names.
            var previous = usage.Current(owner);
            if (name is "status" or "ensure_ready" || (!testing && name == "launch"))
            {
                if (testing) return Text(L.Get("FixtureOnly"), true);
                if (name == "status")
                {
                    var current = DesktopStartup.Status();
                    var state = McpUsage.Status(current);
                    usage.Describe(owner, current.Launch, state);
                    return Text(state.ToJsonString());
                }
                if (name == "launch")
                {
                    try
                    {
                        if ((string?)args["folder"] is string folder)
                            q["folder"] = LaunchTarget.Local(folder.Replace('/', '\\'));
                        else
                        {
                            var exe = ((string)args["command"]!).Replace('/', '\\');
                            using var validated = LaunchTarget.OpenValidated(exe);
                            AppLists.RequirePermitted(validated.Name);
                            q["command"] = exe;
                        }
                    }
                    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or InvalidDataException or UnauthorizedAccessException)
                    {
                        return Text(ex.Message, true);
                    }
                }
                var desktop = DesktopStartup.Ensure(id => Claim(owner, id));
                if (!desktop.Ready)
                {
                    if (desktop.State != "Starting" && usage.Current(owner) != previous) usage.Drop(owner);
                    return Text(desktop.Describe(), true);
                }
                var lease = Claim(owner, desktop.Launch!);
                if (name == "ensure_ready")
                {
                    var ready = JsonNode.Parse(desktop.Describe())!.AsObject();
                    usage.Describe(owner, desktop.Launch, ready);
                    return Text(ready.ToJsonString());
                }
                q["usage"] = lease.Token;
            }
            if (!testing && name == "list_windows")
            {
                if (!LocalSession.CurrentUnlocked()) return Text(L.Get("ParentLocked"), true);
                var snapshot = Common.State.Read();
                var launch = client.BoundLaunch is string bound && (string?)snapshot?["launchId"] == bound && HostState.IsAlive(snapshot)
                    ? bound : DesktopStartup.Status().Launch ?? throw new IOException(L.Get("StartSession"));
                q["usage"] = Claim(owner, launch, resume: true).Token;
            }
            JsonObject r;
            // 重连后只读列任务也能核对回执，不能借此改变原动作通道的代次。
            using var query = !testing && name == "list_tasks" ? new AgentClient(client.BoundLaunch) : null;
            try { r = DesktopClient.Call(query ?? client, q, testing); }
            catch (InvalidOperationException) when (!testing && name is ("launch" or "list_windows") && usage.Current(owner) != previous)
            {
                // Only revoke a failed fresh claim if the agent can still prove that no task exists.
                // A timeout, an unknown delivery or an already running process is not such proof.
                try
                {
                    var list = DesktopClient.Call(client, new() { ["op"] = "list_tasks", ["owner"] = owner });
                    if (list["tasks"] is JsonArray tasks && !tasks.Any(t => (bool?)t?["own"] == true)) usage.Drop(owner);
                }
                catch { }
                throw;
            }
            if (!testing && name is "launch" or "list_windows" or "list_tasks") usage.Describe(owner, client.BoundLaunch, r);
            if (compact && name == "capabilities") r["status"] = McpUsage.Status(DesktopStartup.Status());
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
