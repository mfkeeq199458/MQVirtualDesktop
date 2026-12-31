using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace MQVirtualDesktop;

// 仅从客户端协议层取标识。无标识时，一条 stdio 连接只能服务一个对话。
sealed class AgentBinding(string? parent, bool shared)
{
    readonly CodexBinding? strict = !shared && string.Equals(parent, "codex", StringComparison.OrdinalIgnoreCase)
        ? new CodexBinding() : null;

    public static AgentBinding ForStdio(bool shared, bool verifyCodex)
    {
        var binding = new AgentBinding(ParentName(), shared);
        if (verifyCodex && binding.strict == null)
            throw new InvalidOperationException(L.Get("ThreadRequired"));
        return binding;
    }

    readonly string processOwner = "pipe:" + Guid.NewGuid().ToString("N");
    string? clientName, field, pinned;

    public string Label => strict != null ? "Codex" : new string((clientName ?? parent ?? "MCP")
        .Where(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_' or '.').Take(40).ToArray()).Trim()
        is { Length: > 0 } label ? label : "MCP";

    public void Initialize(string? name)
    {
        if (field != null || name?.Length > 256) throw new ArgumentException();
        clientName = string.IsNullOrWhiteSpace(name) ? null : name;
    }

    public string Require(JsonObject parameters)
    {
        if (strict != null) return strict.Require(parameters);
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

    // PROCESS_BASIC_INFORMATION 最后一个指针为父进程 ID。拒绝已退出或 PID 已复用的父进程。
    internal static string? ParentName()
    {
        try
        {
            using var self = Process.GetCurrentProcess();
            var info = new IntPtr[6];
            if (!Console.IsInputRedirected || !Console.IsOutputRedirected ||
                NtQueryInformationProcess(self.Handle, 0, info, IntPtr.Size * info.Length, out _) != 0) return null;
            using var parent = Process.GetProcessById(info[5].ToInt32());
            return parent.SessionId == self.SessionId && parent.StartTime <= self.StartTime ? parent.ProcessName : null;
        }
        catch { return null; }
    }

    [DllImport("ntdll.dll")]
    static extern int NtQueryInformationProcess(IntPtr process, int kind, [Out] IntPtr[] info, int size, out int returned);
}
