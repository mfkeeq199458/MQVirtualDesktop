using MQVirtualDesktop;

static class LifetimeChecks
{
    internal static void Run(Action<bool, string> check)
    {
        long now = 0;
        var life = new DesktopLifetime(DesktopOrigin.Mcp, () => now);
        now += 60000;
        check(life.Prepare() == null, "credentials pending");
        var waiting = new DesktopLifetime(DesktopOrigin.Mcp, () => now);
        waiting.Join("waiting");
        var cancel = waiting.Prepare(true)!.Value;
        waiting.Join("late");
        check(waiting.Users == 2 && !waiting.Commit(cancel), "late caller invalidates startup cancellation");
        life.Ready();
        check(life.Prepare() == null, "first claim");
        var a = life.Join("a")!;
        var b = life.Join("b")!;
        check(life.Join("a") == null && life.Users == 2, "duplicate owner");
        life.Leave(a);
        now += 14999;
        check(life.Due().Length == 0, "reconnect grace");
        var newer = life.Join("a")!;
        life.Leave(a);
        check(newer != a && newer.Task == a.Task && !life.BeginRelease(a) && life.Users == 2, "late EOF");
        life.Leave(newer);
        now += 15000;
        check(life.Due().Single() == newer && life.Join("a") == null, "expired lease");
        check(life.BeginRelease(newer) && !life.BeginRelease(newer), "single cleanup");
        life.Complete(newer, null);
        check(life.Prepare() == null && life.Users == 1, "B still working");
        var w1 = Guid.NewGuid(); var w2 = Guid.NewGuid();
        life.Window(w1, true); life.Window(w2, true);
        life.BeginRelease(b); life.Complete(b, "user_confirmation_required");
        life.Retry();
        check(life.Blocker == "user_confirmation_required" && life.Prepare() == null && life.Due().Length == 0,
            "tray retry must not discard a connected client's blocker");
        life.BeginRelease(b); life.Complete(b, null); life.Leave(b);
        life.Window(w1, false);
        check(life.Prepare() == null && life.Reason == "manager_open", "second minimized window");
        life.Window(w2, false);
        var ticket = life.Prepare()!.Value;
        var c = life.Join("c")!;
        check(!life.Commit(ticket), "join cancels automatic exit");
        life.BeginRelease(c); life.Complete(c, null);
        life.SystemEnding(true);
        check(life.Join("d") == null && life.Prepare() == null, "system ending");
        life.SystemEnding(false);
        ticket = life.Prepare()!.Value;
        life.Window(w1, true);
        check(!life.Commit(ticket), "manager cancels drain");
        life.Window(w1, false);
        ticket = life.Prepare()!.Value;
        int submissions = 0;
        Parallel.For(0, 64, _ => { if (life.Commit(ticket)) Interlocked.Increment(ref submissions); });
        check(submissions == 1 && life.Join("d") == null && !life.Window(w1, true), "one fake signout");
        life.Block("veto");
        check(life.Prepare() == null && life.Prepare(true) != null, "veto requires review");
        foreach (var origin in new[] { DesktopOrigin.Unknown, DesktopOrigin.User, DesktopOrigin.Mcp })
        {
            var other = new DesktopLifetime(origin, () => now);
            other.Ready(); now += 30000;
            check((other.Prepare() != null) == (origin == DesktopOrigin.Mcp), "orphan and origin");
            other.Block("review");
            check((other.Prepare(true) != null) == (origin != DesktopOrigin.Unknown), "explicit exit");
        }
        var blocked = new DesktopLifetime(DesktopOrigin.Mcp, () => now);
        blocked.Ready();
        check(blocked.Join("query", resumeOnly: true) == null && blocked.Users == 0, "list cannot create usage");
        var abandoned = blocked.Join("abandoned")!;
        var otherUser = blocked.Join("still working")!;
        blocked.Leave(abandoned);
        now += 15000;
        blocked.Observe(_ => "busy");
        check(blocked.BeginRelease(abandoned), "due while B is active");
        blocked.Complete(abandoned, "busy");
        blocked.Observe(_ => "busy");
        check(blocked.Due().Length == 0, "no retry on same heartbeat");
        blocked.Observe(_ => "ready");
        check(blocked.Due().Single() == abandoned && blocked.BeginRelease(abandoned), "unblocked task");
        blocked.Complete(abandoned, "manual_control");
        blocked.Observe(_ => "protected");
        check(blocked.Due().Length == 0, "rotation takeover still blocks other tasks");
        blocked.Observe(_ => "ready");
        check(blocked.BeginRelease(abandoned) && blocked.Blocker == null, "takeover ended");
        blocked.Complete(abandoned, "manual_control");
        blocked.Observe(_ => "ready");
        check(blocked.Due().Single() == abandoned && blocked.BeginRelease(abandoned), "short takeover between heartbeats");
        blocked.Complete(abandoned, "user_confirmation_required");
        blocked.Observe(_ => "ready");
        check(blocked.Due().Length == 0, "never dismiss a save dialog");
        blocked.Observe(_ => "empty");
        check(blocked.Due().Single() == abandoned && blocked.Users == 1, "empty after user action");
        check(blocked.BeginRelease(otherUser), "finish B while A is detached");
        blocked.Complete(otherUser, null);
        var replacement = blocked.Join("still working")!;
        blocked.Leave(otherUser);
        check(replacement.RequiresId && !otherUser.RequiresId && replacement.Task != otherUser.Task && !blocked.BeginRelease(otherUser) && blocked.Users == 1, "old finish after reuse");
        Console.WriteLine("Desktop lifetime: simulated clock, EOF, drain and commit passed.");
    }
}
