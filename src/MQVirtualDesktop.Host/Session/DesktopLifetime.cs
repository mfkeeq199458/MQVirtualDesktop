namespace MQVirtualDesktop;

internal enum DesktopOrigin { Unknown, User, Mcp }

// One registry per LaunchId. Each verified owner has its own channel even in shared stdio mode.
internal sealed class DesktopLifetime(DesktopOrigin origin, Func<long> clock)
{
    internal sealed class Use(string owner, string token, bool requiresId)
    {
        internal readonly string Owner = owner, Task = token;
        internal readonly bool RequiresId = requiresId;
        internal long? Until;
        internal bool Finishing, Deferred;
        internal string? Blocker, Observed;
    }
    internal readonly record struct Ticket(long Revision, bool Explicit);
    const int Grace = 15000;
    readonly Lock gate = new();
    readonly Dictionary<string, Use> uses = [];
    readonly HashSet<string> priorUsers = [];
    readonly HashSet<Guid> windows = [];
    long? ready;
    long revision;
    int receipts;
    bool claimed, committed, ending;
    string? blocker;
    internal DesktopOrigin Origin => origin;
    internal int Users { get { lock (gate) return uses.Values.Count(u => u.Until == null); } }
    internal bool Running(Func<string, bool> running)
    {
        lock (gate) return !Closing && uses.Values.Any(u => u.Until == null && !u.Finishing &&
            u.Blocker == null && running(u.Task));
    }
    internal bool HasWindows { get { lock (gate) return windows.Count != 0; } }
    internal bool Closing { get { lock (gate) return committed || ending; } }
    internal void Ready() { lock (gate) ready ??= clock(); }
    internal void SystemEnding(bool value) { lock (gate) { ending = value; revision++; } }

    internal Use? Join(string owner, bool resumeOnly = false)
    {
        lock (gate)
        {
            if (Closing) return null;
            uses.TryGetValue(owner, out var prior);
            if (prior == null ? resumeOnly : prior.Deferred || prior.Until == null || prior.Until <= clock() || prior.Finishing) return null;
            claimed = true;
            revision++;
            return uses[owner] = new(owner, prior?.Task ?? Guid.NewGuid().ToString("N"), priorUsers.Contains(owner));
        }
    }

    internal bool Window(Guid id, bool open)
    {
        lock (gate)
        {
            if (open ? Closing || !windows.Add(id) : !windows.Remove(id)) return false;
            revision++;
            return true;
        }
    }

    internal void Leave(Use use)
    {
        lock (gate)
            if (uses.GetValueOrDefault(use.Owner) == use && use.Until == null)
            {
                use.Until = clock() + Grace;
                revision++;
            }
    }

    // 主动完成不走 EOF 宽限。管道回执仍由 HoldReceipt 保护。
    internal void Defer(Use use)
    {
        lock (gate)
        {
            if (!use.Finishing || uses.GetValueOrDefault(use.Owner) != use) return;
            use.Deferred = true;
            use.Finishing = false;
            use.Until = clock();
            use.Blocker = null;
            revision++;
        }
    }

    internal Dictionary<string, string> RecoveryUses()
    {
        lock (gate) return uses.Values.Where(u => !u.Finishing && u.Blocker == null)
            .ToDictionary(u => u.Task, u => u.Deferred ? "finish" : u.Until.HasValue ? "detached" : "resume");
    }

    internal Use[] Due()
    {
        lock (gate) return Closing ? [] : uses.Values.Where(u => !u.Finishing && u.Blocker == null && u.Until <= clock()).ToArray();
    }

    internal bool BeginRelease(Use use)
    {
        lock (gate)
        {
            if (Closing || uses.GetValueOrDefault(use.Owner) != use || use.Finishing || use.Until > clock()) return false;
            revision++;
            return use.Finishing = true;
        }
    }

    internal void Complete(Use use, string? failure)
    {
        lock (gate)
        {
            if (!use.Finishing || uses.GetValueOrDefault(use.Owner) != use) return;
            revision++;
            use.Finishing = false;
            if (failure == null)
            {
                priorUsers.Add(use.Owner);
                uses.Remove(use.Owner);
            }
            else
            {
                use.Blocker = failure;
                // A short takeover can start and end between two identical ready heartbeats.
                // The verified refusal is newer than the last observation before this attempt.
                if (failure == "manual_control") use.Observed = "protected";
                if (failure == "still_connected") use.Observed = "attached";
            }
        }
    }

    internal string? Blocker { get { lock (gate) return blocker ?? uses.Values.FirstOrDefault(u => u.Blocker != null)?.Blocker; } }
    internal void Observe(Func<string, string> state)
    {
        lock (gate)
        {
            foreach (var use in uses.Values)
            {
                if (use.Until == null || use.Finishing) continue;
                var current = state(use.Task);
                if (current == use.Observed) continue;
                use.Observed = current;
                if (current is "absent" or "empty" || current == "ready" &&
                    use.Blocker is "busy" or "still_connected" or "manual_control" or "paused" or "private" or "link_unavailable")
                    use.Blocker = null;
            }
        }
    }

    internal void Retry()
    {
        lock (gate)
        {
            blocker = null;
            // An attached client must explicitly finish its current usage again.
            foreach (var use in uses.Values)
                if (use.Until != null) use.Blocker = null;
            revision++;
        }
    }
    internal string Reason
    {
        get
        {
            lock (gate)
            {
                if (Closing) return "signing_out";
                if (Blocker != null) return Blocker;
                if (ready == null || !claimed && clock() - ready < Grace) return "starting";
                if (uses.Values.Any(u => u.Finishing || u.Deferred)) return "draining";
                if (Users > 0) return "in_use";
                if (uses.Count > 0) return "reconnect_grace";
                if (HasWindows) return "manager_open";
                return origin == DesktopOrigin.Mcp ? "idle" : "user_desktop";
            }
        }
    }
    // A completed task may already be gone, but its success response has not reached stdio yet.
    internal void HoldReceipt() { lock (gate) { receipts++; revision++; } }
    internal void ReleaseReceipt() { lock (gate) { receipts--; revision++; } }

    internal Ticket? Prepare(bool explicitExit = false)
    {
        lock (gate)
        {
            if (Closing || receipts != 0 || origin == DesktopOrigin.Unknown || uses.Values.Any(u => u.Finishing) ||
                !explicitExit && Reason != "idle") return null;
            return new(revision, explicitExit);
        }
    }
    internal bool Commit(Ticket ticket)
    {
        lock (gate)
        {
            if (Prepare(ticket.Explicit) != ticket) return false;
            return committed = true;
        }
    }
    internal void Block(string reason) { lock (gate) { committed = false; blocker = reason; revision++; } }
}
