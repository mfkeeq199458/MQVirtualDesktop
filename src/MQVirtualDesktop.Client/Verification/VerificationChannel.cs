using System.Diagnostics;
using System.Text.Json.Nodes;

namespace MQVirtualDesktop;

// 每个验证客户端经独立的 stdio 子进程走完整的 MCP 请求链。
sealed class VerificationChannel : IDisposable
{
    readonly Process server;
    int sequence;

    public VerificationChannel()
    {
        server = Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "MQVirtualDesktop.exe"), "verify-stdio")
        {
            RedirectStandardInput = true, RedirectStandardOutput = true,
            UseShellExecute = false, CreateNoWindow = true
        })!;
        try
        {
            Request("initialize", new() { ["protocolVersion"] = "2025-06-18" });
            server.StandardInput.WriteLine("{\"jsonrpc\":\"2.0\",\"method\":\"notifications/initialized\"}");
            var names = Request("tools/list", new())["tools"]!.AsArray()
                .Select(tool => (string)tool!["name"]!).ToHashSet(StringComparer.Ordinal);
            if (!names.SetEquals(ToolCatalog.Names))
                throw new InvalidOperationException(L.Get("CatalogMismatch"));
        }
        catch { Dispose(); throw; }
    }

    JsonObject Request(string method, JsonObject parameters)
    {
        var msg = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = ++sequence, ["method"] = method, ["params"] = parameters };
        server.StandardInput.WriteLine(msg.ToJsonString());
        server.StandardInput.Flush();
        using var timeout = new CancellationTokenSource(55000);
        var line = server.StandardOutput.ReadLineAsync(timeout.Token).AsTask().GetAwaiter().GetResult();
        var reply = JsonNode.Parse(line ?? throw new IOException(L.Get("Disconnected")))!.AsObject();
        if ((int?)reply["id"] != sequence || reply["result"] is not JsonObject result)
            throw new IOException(L.Get("InvalidResponse"));
        return result;
    }

    public JsonObject Call(string name, JsonObject? args = null)
    {
        var r = Request("tools/call", new() { ["name"] = name, ["arguments"] = args ?? new() });
        var content = r["content"]![0]!;
        if ((bool?)r["isError"] == true)
        {
            if (((string?)content["text"])?.Contains(L.Get("ClipboardBusy").TrimEnd('。', '.')) == true)
                Console.Error.WriteLine($"clipboard error: {name} #{sequence}");
            throw new InvalidOperationException((string?)content["text"]);
        }
        if (name == "screenshot")
        {
            var frame = JsonNode.Parse((string)r["content"]![1]!["text"]!)!.AsObject();
            frame["png"] = (string)content["data"]!;
            return frame;
        }
        var result = JsonNode.Parse((string)content["text"]!)!.AsObject();
        if (name == "inspect" && result["screenshot"] is JsonObject crop)
        {
            if (r["content"] is not JsonArray { Count: 2 } parts || (string?)parts[1]?["type"] != "image" ||
                (string?)parts[1]?["mimeType"] != "image/png" || (string?)parts[1]?["data"] is not { Length: > 0 } png)
                throw new IOException(L.Get("InvalidResponse"));
            crop["png"] = png;
        }
        return result;
    }

    public void Dispose()
    {
        try
        {
            server.StandardInput.Close();
            if (!server.WaitForExit(10000) || server.ExitCode != 0) Console.Error.WriteLine(L.Get("ClientStillRunning"));
        }
        finally { server.Dispose(); }
    }
}
