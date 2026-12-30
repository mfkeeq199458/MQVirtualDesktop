using System.Diagnostics;
using System.Text.Json.Nodes;

namespace MQVirtualDesktop;

/// <summary>每次调用前重新核对主会话、子会话和宿主身份，隔离验证通道。</summary>
static class DesktopClient
{
    public static JsonObject Call(AgentClient client, JsonObject q, bool test = false)
    {
        var st = Common.State.Read();
        using var self = Process.GetCurrentProcess();
        if (!HostState.IsAlive(st) || (string?)st?["state"] != "logged-in" ||
            (int?)st?["parentSession"] != self.SessionId || !Common.WTSGetChildSessionId(out var child) ||
            child == uint.MaxValue || child == self.SessionId || (int?)st?["childSession"] != (int)child ||
            ((bool?)st?["testing"] == true) != test && (string?)q["op"] != "ping")
            throw new InvalidOperationException(L.Get("StartSession"));
        if (test) q["test"] = true;
        var r = client.Call(q);
        if ((bool?)r["ok"] != true) throw new InvalidOperationException((string?)r["error"]);
        return r;
    }
}
