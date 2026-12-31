using System.Text.Json.Nodes;

namespace MQVirtualDesktop;

/// <summary>仅接受本机 Codex 启动的 stdio，通过宿主元数据绑定对话。模型参数不得指定所有者。</summary>
sealed class CodexBinding
{
    Guid? pinned;

    public string Require(JsonObject parameters)
    {
        if (!string.Equals(AgentBinding.ParentName(), "codex", StringComparison.OrdinalIgnoreCase) || !Guid.TryParseExact((string?)parameters["_meta"]?["threadId"], "D", out var id)
            || id == Guid.Empty || pinned.HasValue && pinned.Value != id)
            throw new InvalidOperationException(L.Get("ThreadRequired"));
        pinned = id;
        return id.ToString("N");
    }
}
