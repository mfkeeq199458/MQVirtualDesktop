using System.Security.Cryptography;

namespace MQVirtualDesktop;

// 连接归属只依赖通用协议字段，不按客户端产品名分支。
static class SessionIdentity
{
    internal static string Owner(string? parent, string? clientName, string key, string id)
    {
        var identity = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new[] { parent, clientName, key, id });
        return "session:" + Convert.ToHexString(SHA256.HashData(identity));
    }
}
