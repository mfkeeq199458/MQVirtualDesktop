using System.Text.Json.Nodes;

namespace MQVirtualDesktop;

internal sealed class McpUsage : IDisposable
{
    readonly Dictionary<string, LifetimePipe> leases = [];
    readonly HashSet<string> requiresId = [];
    readonly Dictionary<string, string> completed = [];
    readonly HashSet<string> uncertain = [];
    readonly Dictionary<string, string> deferred = [];
    readonly Func<string, CancellationToken, Task<LifetimePipe>> connect;

    internal McpUsage() : this(LifetimePipe.Open) { }
    internal McpUsage(Func<string, CancellationToken, Task<LifetimePipe>> connect) => this.connect = connect;
    LifetimePipe? receipt;

    internal static JsonObject Status(DesktopStartup state)
    {
        var result = JsonNode.Parse(state.Describe())!.AsObject();
        var host = Common.State.Read();
        if (HostState.IsAlive(host) && (bool?)host?["lifetime"] == true)
        {
            try
            {
                using var limit = new CancellationTokenSource(600);
                using var info = LifetimePipe.Open((string?)host["launchId"], limit.Token).GetAwaiter().GetResult();
                var status = info.Send("status", timeout: 800).GetAwaiter().GetResult();
                result["lifetime"] = status;
                if ((string?)status["desktop"] == "signing_out")
                {
                    result["ready"] = false;
                    result["state"] = "SigningOut";
                    result["next"] = L.Get("EndRequested");
                }
            }
            catch { result["lifetime"] = "unknown"; }
        }
        return result;
    }

    internal LifetimePipe Join(string owner, string launch, bool resume = false)
    {
        if (leases.TryGetValue(owner, out var current) && current.Launch == launch)
        {
            try { current.Send("check").GetAwaiter().GetResult(); return current; }
            catch { Drop(owner); throw; }
        }
        Drop(owner);
        using var limit = new CancellationTokenSource(2500);
        var pipe = connect(launch, limit.Token).GetAwaiter().GetResult();
        try
        {
            var registration = pipe.Send(resume ? "resume" : "join", owner).GetAwaiter().GetResult();
            if ((bool?)registration["requiresId"] == true) requiresId.Add(owner);
            if (!Guid.TryParseExact(pipe.Token, "N", out var token) || token == Guid.Empty)
                throw new IOException(L.Get("HostLost"));
            completed.Remove(owner);
            deferred.Remove(owner);
            return leases[owner] = pipe;
        }
        catch { pipe.Dispose(); throw; }
    }

    internal LifetimePipe? Current(string owner) => leases.GetValueOrDefault(owner);
    internal void Drop(string owner)
    {
        if (!leases.Remove(owner, out var pipe)) return;
        // A later claim may belong to a different host, which has no history of this owner.
        requiresId.Add(owner);
        pipe.Dispose();
    }

    internal void Describe(string owner, string? launch, JsonObject result)
    {
        if (leases.TryGetValue(owner, out var pipe) && pipe.Launch == launch) result["usageId"] = pipe.Token;
    }

    internal JsonObject Finish(string owner, string? expected)
    {
        if (!leases.TryGetValue(owner, out var pipe))
        {
            if (deferred.TryGetValue(owner, out var pending))
            {
                if (expected != null && expected != pending)
                    return new() { ["finished"] = false, ["reason"] = "usage_id_required", ["next"] = L.Get("UsageId") };
                return new() { ["finished"] = false, ["reason"] = "finish_pending_unlock",
                    ["duplicate"] = true, ["desktop"] = "unchanged", ["next"] = L.Get("FinishPending") };
            }
            bool duplicate = !uncertain.Contains(owner) && completed.TryGetValue(owner, out var last) &&
                (expected == null || expected == last);
            return new() { ["finished"] = duplicate, ["reason"] = duplicate ? "already_finished" :
                uncertain.Contains(owner) ? "result_unknown" : "no_current_usage", ["desktop"] = "unchanged" };
        }
        if (expected != null ? expected != pipe.Token : requiresId.Contains(owner))
            return new() { ["finished"] = false, ["reason"] = "usage_id_required", ["next"] = L.Get("UsageId") };
        JsonObject result;
        try { result = pipe.Send("finish", timeout: 40000).GetAwaiter().GetResult(); }
        catch { Drop(owner); uncertain.Add(owner); throw; }
        if ((string?)result["reason"] == "finish_pending_unlock")
        {
            leases.Remove(owner);
            requiresId.Add(owner);
            deferred[owner] = pipe.Token!;
            result["next"] = L.Get("FinishPending");
            receipt = pipe;
        }
        if ((bool?)result["finished"] == true)
        {
            leases.Remove(owner);
            requiresId.Add(owner);
            completed[owner] = pipe.Token!;
            uncertain.Remove(owner);
            receipt = pipe;
        }
        return result;
    }

    // Acknowledge to the host only after the stdio response has been flushed.
    internal void Flushed() { receipt?.Dispose(); receipt = null; }
    public void Dispose()
    {
        Flushed();
        foreach (var pipe in leases.Values) pipe.Dispose();
        leases.Clear();
    }
}
