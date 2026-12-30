using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace MQVirtualDesktop;

// 仅从客户端协议层取标识。无标识时，一条 stdio 连接只能服务一个对话。
sealed class AgentBinding(string? parent, bool shared)
{
    readonly string processOwner = "pipe:" + Guid.NewGuid().ToString("N");
    string? clientName, field, pinned;

    public string Label => new string((clientName ?? parent ?? "MCP")
        .Where(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_' or '.').Take(40).ToArray()).Trim()
        is { Length: > 0 } label ? label : "MCP";

    public void Initialize(string? name)
    {
        if (field != null || name?.Length > 256) throw new ArgumentException();
        clientName = string.IsNullOrWhiteSpace(name) ? null : name;
    }

    public string Require(JsonObject parameters)
    {
        var meta = parameters["_meta"] as JsonObject;
        if (parameters.ContainsKey("_meta") && meta == null) throw InvalidSession();
        string key = meta?.ContainsKey("mqvirtualdesktop/sessionId") == true ? "mqvirtualdesktop/sessionId" :
            meta?.ContainsKey("threadId") == true ? "threadId" :
            !shared && meta?.ContainsKey("sessionId") == true ? "sessionId" : "";
        if (field != null && field != key) throw InvalidSession();
        if (key.Length == 0)
        {
            if (shared) throw InvalidSession();
            field = key;
            return processOwner;
        }
        if (meta![key] is not JsonValue value || !value.TryGetValue<string>(out var id) ||
            string.IsNullOrWhiteSpace(id) || id.Length > 512 || id.Any(char.IsControl) ||
            parent == null && clientName == null) throw InvalidSession();
        field = key;
        var identity = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new[] { parent, clientName, key, id });
        var owner = "session:" + Convert.ToHexString(SHA256.HashData(identity));
        if (!shared && (pinned ??= owner) != owner) throw InvalidSession();
        return owner;
    }

    static InvalidOperationException InvalidSession() => new(L.Get("SessionRequired"));
}
