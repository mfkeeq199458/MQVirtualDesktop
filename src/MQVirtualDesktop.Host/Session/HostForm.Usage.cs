using System.Text.Json.Nodes;

namespace MQVirtualDesktop;

public sealed partial class HostForm
{
    readonly DesktopLifetime lifetime;
    readonly TaskPower power = new();
    bool keepAwake;

    void UpdatePower(JsonObject? states)
    {
        bool failed = power.Status == "failed";
        if (states != null) keepAwake = DesktopOptions.Read()?.KeepAwake == true;
        power.Update(keepAwake && states != null && CanReview && !controlHeld && !controlling && lifetime.Running(id => (string?)states[id] == "running"));
        if (!failed && power.Status == "failed") ShowWarning(L.Get("PowerFailed"));
    }

    readonly LifetimeChannels channels;
    bool drainingUsage;
    long handoffUntil;
    bool UserControl => controlHeld || controlling || Environment.TickCount64 < handoffUntil;
    bool CanReview => !_closing && _loggedIn && !lost && !locked && !ending && !reconnecting && resize == null &&
        !lifetime.Closing && shutdownState is "idle" or "cancelled" && LocalSession.Unlocked(parent);
    bool CanClean => CanReview && !UserControl;

    JsonObject UsageStatus()
    {
        bool unknown = shutdownState == "unknown" || submittedAfter >= 0 && (lost || unknownSubmission);
        string reason = unknown ? "result_unknown" : locked ? "locked" : lost ? "link_lost" : UserControl ? "manual_control" : lifetime.Reason;
        return new()
        {
            ["recovering"] = lockRecovery ? "lock" : null,
            ["keepAwake"] = keepAwake, ["power"] = power.Status,
            ["origin"] = lifetime.Origin.ToString(), ["remainingUsers"] = lifetime.Users,
            ["managerOpen"] = lifetime.HasWindows, ["reason"] = reason,
            ["desktop"] = unknown ? "unknown" : lifetime.Closing ? "signing_out" : lost || lifetime.Blocker != null ? "blocked" :
                reason is "draining" or "idle" ? "draining" : "running",
            ["next"] = locked ? L.Get("ParentLocked") : lockRecovery ? L.Get("UnlockReview") : unknown ? L.Get("VerifyLink") : lifetime.Blocker != null ? L.Get("ReviewExit") : lost ? L.Get("Reconnect") : null
        };
    }

    static Task<JsonObject> AdminCall(JsonObject request, Action? beforeWrite = null)
    {
        VerifyOriginal();
        var generation = Common.State.Connection;
        request["expectedSession"] = Common.State.BoundChild;
        request["hostPid"] = Environment.ProcessId;
        return Task.Run(() =>
        {
            using var client = new AgentClient(Common.State.LaunchId, generation);
            return client.Call(request, responseTimeoutMs: 30000, beforeWrite: beforeWrite);
        });
    }

    async Task<string?> ReleaseUsage(DesktopLifetime.Use use)
    {
        if (!use.Deferred && !use.Until.HasValue && LocalSession.Snapshot(parent).State == LocalSession.Phase.Locked)
        {
            lifetime.Defer(use);
            if (_loggedIn && !lost) PauseForLock();
            return "finish_pending_unlock";
        }
        string? failure = "cleanup_failed";
        try
        {
            if (!CanClean) failure = UserControl ? "manual_control" : "link_unavailable";
            else
            {
                var r = await AdminCall(new() { ["op"] = "finish_owned", ["owner"] = use.Owner,
                    ["usage"] = use.Task, ["detached"] = !use.Deferred && use.Until.HasValue });
                if ((bool?)r["ok"] == true) failure = (bool?)r["finished"] == true ? null : (string?)r["reason"] ?? failure;
            }
        }
        catch { failure = "cleanup_unknown"; }
        finally { lifetime.Complete(use, failure); }
        if (failure != null && !_closing) ShowWarning(L.Get("ReviewExit"));
        return failure;
    }

    async void CheckUsage()
    {
        if (Common.Testing || drainingUsage || !CanClean) return;
        drainingUsage = true;
        try
        {
            foreach (var use in lifetime.Due())
                if (CanClean && lifetime.BeginRelease(use)) await ReleaseUsage(use);
            if (CanClean && lifetime.Prepare() is { } ticket) await ExitDesktop(ticket);
        }
        catch { if (!lifetime.Closing) lifetime.Block("cleanup_failed"); }
        finally { drainingUsage = false; }
    }
}
