using MQVirtualDesktop;
using System.Text.Json.Nodes;

static class LocalChecks
{
    internal static void Run()
    {
        // 不 Show，不触发 Loaded、计时器、宿主登记或任何真实取图。
        var ui = new Thread(() =>
        {
            var manager = new Manager();
            try
            {
                var state = new JsonObject { ["started"] = 1L, ["testing"] = true };
                var task = new JsonObject { ["key"] = "a", ["slot"] = 1 };
                var reply = new JsonObject { ["session"] = 2, ["rotation"] = true,
                    ["activeKey"] = "b", ["tasks"] = new JsonArray(task) };
                for (int i = 0; i < 20; i++)
                {
                    task["busy"] = i % 2 == 0;
                    manager.Display(state, reply);
                    if (manager.PreviewHint.Text != L.Get("InactiveFrame")) throw new Exception("inactive polling");
                }
                reply["activeKey"] = "a";
                manager.Display(state, reply);
                if (manager.PreviewHint.Text != L.Get("WaitingPreview")) throw new Exception("activation");
                task["private"] = true;
                manager.Display(state, reply);
                if (manager.PreviewHint.Text != L.Get("Shielded")) throw new Exception("privacy");
                state["usage"] = new JsonObject { ["desktop"] = "blocked", ["reason"] = "review_required" };
                manager.Display(state, reply);
                if (manager.ReviewSignOut.Visibility == System.Windows.Visibility.Visible) throw new Exception("review with tasks");
                reply["tasks"] = new JsonArray();
                manager.Display(state, reply);
                if (manager.ReviewSignOut.Visibility != System.Windows.Visibility.Visible) throw new Exception("missing idle review");
            }
            finally { manager.Close(); }
        });
        ui.SetApartmentState(ApartmentState.STA);
        ui.Start();
        ui.Join();
        for (int tick = 0; tick < 20; tick++)
            if (PreviewRate.Hint(true, false, false, false) != "InactiveFrame" ||
                PreviewRate.Hint(true, false, true, false) != "Switching" ||
                PreviewRate.Hint(true, false, true, true) != "WaitingForIdle" ||
                PreviewRate.Hint(false, false, false, false) != "WaitingPreview")
                throw new Exception("preview");
        var fence = new SessionFence();
        for (int cycle = 0; cycle < 3; cycle++)
        {
            if (!fence.Observe(LocalSession.Phase.Unlocked) || fence.Observe(LocalSession.Phase.Locked) ||
                fence.Observe(LocalSession.Phase.Unlocked) || !fence.LockOnly)
                throw new Exception("short lock reused an old generation");
            var stale = fence;
            fence = new SessionFence();
            stale.Observe(LocalSession.Phase.Disconnected);
            if (stale.LockOnly || !fence.Open) throw new Exception("late disconnect");
            var use = Guid.NewGuid();
            var active = new LockPause(use, 7);
            var cleanup = active with { CleanupOnly = true };
            if (!active.Matches(use, 7, "resume", false, true) || active.Matches(use, 8, "resume", false, true) ||
                active.Matches(Guid.NewGuid(), 7, "resume", false, true) || active.Matches(use, 7, null, false, true) ||
                active.Matches(use, 7, "resume", true, false) || cleanup.Matches(use, 7, "resume", false, true) ||
                !cleanup.Matches(use, 7, "finish", true, false) || active.Matches(use, 7, "detached", false, true) ||
                !active.Matches(use, 7, "detached", true, false))
                throw new Exception("lock ownership");
            foreach (var delivery in new[] { "unknown", "pending" })
                if (LockPause.Eligible(false, false, false, delivery)) throw new Exception("delivery");
            if (LockPause.Eligible(true, false, false, null) || LockPause.Eligible(false, true, false, null) ||
                LockPause.Eligible(false, false, true, null) || !LockPause.Eligible(false, false, false, "not_submitted"))
                throw new Exception("pause");
        }
        if (fence.Observe(LocalSession.Phase.Unknown) || fence.Observe(LocalSession.Phase.Locked) || fence.LockOnly)
            throw new Exception("unknown promoted to lock");
        (int, string, int) title = (12, "ApplicationFrameTitleBarWindow", 0), sink = (12, "ApplicationFrameInputSinkWindow", 0);
        if (!VirtualWorkspace.FrameControlsOnly(12, [title, sink, title]) ||
            VirtualWorkspace.FrameControlsOnly(12, [title, sink, (13, title.Item2, 0)]) ||
            VirtualWorkspace.FrameControlsOnly(12, [title, sink, (12, title.Item2, 1)]) ||
            VirtualWorkspace.FrameControlsOnly(12, [title, sink, (12, title.Item2, -1)]) ||
            VirtualWorkspace.FrameControlsOnly(12, [title, sink, title, (12, "Windows.UI.Core.CoreWindow", 0)]) ||
            VirtualWorkspace.FrameControlsOnly(12, [title, title, title])) throw new Exception("shell frame controls");
        var tile = new System.Drawing.Rectangle(0, 0, 800, 600);
        if (!WindowAccess.ShellHidden(2, tile, tile) || WindowAccess.ShellHidden(1, tile, tile) ||
            WindowAccess.ShellHidden(3, tile, tile) || WindowAccess.ShellHidden(0, tile, tile) ||
            WindowAccess.ShellHidden(2, System.Drawing.Rectangle.Empty, tile) ||
            WindowAccess.ShellHidden(2, tile with { X = 1 }, tile)) throw new Exception("hidden window bounds");
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            var initial = new DesktopOptions(SetupPending: true);
            var staged = (initial with { KeepAwake = true }).SaveChanges(initial, folder.FullName);
            if (!staged.SetupPending || !staged.KeepAwake) throw new Exception("first settings");
            (staged with { KeepAwake = false }).SaveChanges(staged, folder.FullName);
            var started = (staged with { SetupPending = false }).SaveChanges(staged, folder.FullName);
            if (started.SetupPending || started.KeepAwake) throw new Exception("stale manager");
            File.WriteAllText(Path.Combine(folder.FullName, "desktop-options.json"), """{"AutoOpen":false}""");
            var old = DesktopOptions.Read(folder.FullName)!;
            if (old.SetupPending || old.KeepAwake || old.AutoOpen) throw new Exception("options");
            (old with { KeepAwake = true }).SaveChanges(old, folder.FullName);
            if (!(old with { Language = "en" }).SaveChanges(old, folder.FullName).KeepAwake)
                throw new Exception("merge");
        }
        finally { folder.Delete(true); }

        if (LocalSession.Classify(0, 0) != LocalSession.Phase.Locked ||
            LocalSession.Classify(0, 1) != LocalSession.Phase.Unlocked ||
            LocalSession.Classify(4, 1) != LocalSession.Phase.Disconnected ||
            LocalSession.Classify(null, 1) != LocalSession.Phase.Unknown) throw new Exception("session");
        foreach (var (expires, observed, now) in new[] { (7000L, 2000L, 4000L), (7000L, 6900L, 7000L) })
        {
            try { SessionLink.Renew(expires, observed, now); throw new Exception("late beat"); }
            catch (InvalidOperationException) { }
        }
        var journal = new ActionJournal();
        try
        {
            journal.Track("click", () =>
            {
                journal.Sending();
                if ((string?)journal.Interrupt()?["delivery"] != "unknown") throw new Exception("uncertain");
                journal.Sending();
                throw new Exception("replayed");
            });
        }
        catch (InvalidOperationException e) when (e.Data["delivery"] is "unknown" && e.Data["operationId"] is string) { }
        journal.Track("move", () => new JsonObject { ["verified"] = true });
        if (!journal.NeedsReview || (string?)journal.Receipt?["operation"] != "click" ||
            (string?)journal.Receipt?["delivery"] != "unknown") throw new Exception("later receipt hid uncertainty");
        journal.Observed();
        if (journal.NeedsReview || (string?)journal.Receipt?["operation"] != "move") throw new Exception("inspection ignored");
        try
        {
            journal.Track("type", () =>
            {
                journal.Sending();
                journal.Typed(1);
                throw new IOException();
            });
        }
        catch (IOException) { }
        if (!journal.NeedsReview) throw new Exception("partial input hidden");
        var pending = new DesktopLifetime(DesktopOrigin.Mcp, () => 100);
        var original = pending.Join("one")!;
        var other = pending.Join("two")!;
        if (!pending.BeginRelease(original)) throw new Exception("release");
        pending.Defer(original);
        pending.Leave(original);
        var restore = pending.RecoveryUses();
        if (restore[original.Task] != "finish" || restore[other.Task] != "resume")
            throw new Exception("mixed lock recovery");
        if (pending.Join("one") != null || pending.Due().Single() != original || pending.Users != 1 ||
            !pending.BeginRelease(original) || pending.BeginRelease(original)) throw new Exception("defer");
        pending.Complete(original, null);
        if (pending.Due().Length != 0 || !pending.Running(id => id == other.Task)) throw new Exception("duplicate");

        long clock = 0;
        var eof = new DesktopLifetime(DesktopOrigin.Mcp, () => clock);
        var gone = eof.Join("gone")!;
        eof.Leave(gone);
        if (eof.RecoveryUses()[gone.Task] != "detached" || eof.Due().Length != 0)
            throw new Exception("lock lost grace");
        clock = 15000;
        if (eof.Join("gone", true) != null || eof.Due().Single() != gone)
            throw new Exception("expired grace");
        var life = new DesktopLifetime(DesktopOrigin.User, () => 0);
        var a = life.Join("a")!;
        var b = life.Join("b")!;
        var states = new JsonObject { [a.Task] = "attached", [b.Task] = "protected" };
        var calls = new List<bool>();
        int thread = Environment.CurrentManagedThreadId;
        using (var power = new TaskPower(on =>
        {
            if (thread != Environment.CurrentManagedThreadId) throw new Exception("thread");
            calls.Add(on);
            return true;
        }))
        {
            void Update() => power.Update(life.Running(id => (string?)states[id] == "running"));
            Update();
            states[a.Task] = "running";
            states[b.Task] = "running";
            Update();
            life.BeginRelease(a);
            life.Complete(a, null);
            Update();
            power.Update(false);
            Update();
            life.Leave(b);
            Update();
            power.Update(true);
        }
        if (!calls.SequenceEqual([true, false, true, false, true, false])) throw new Exception("power");
        using var failed = new TaskPower(_ => false);
        failed.Update(true);
        if (failed.Status != "failed") throw new Exception("failure");
    }
}
