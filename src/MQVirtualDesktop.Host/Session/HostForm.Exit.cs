using System.Text.Json.Nodes;

namespace MQVirtualDesktop;

public sealed partial class HostForm
{
    bool exiting, explicitQuit, unknownSubmission;
    int submittedAfter = -1;

    async void ExitFromTray(object? sender, EventArgs e)
    {
        if (_closing || exiting || lifetime.Closing) return;
        if (!_loggedIn)
        {
            if (Common.State.BoundChild != null || !Common.NoChild() || lifetime.Prepare(true) is not { } startupTicket)
            {
                ShowWarning(L.Get("VerifyLink"));
                return;
            }
            int waiting = lifetime.Users;
            if (waiting > 0 && MessageBox.Show(L.Format("ExitStartupImpact", waiting), L.Get("ExitTitle"),
                MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            // The modal dialog pumps messages: a child or another caller could have arrived.
            if (_closing) return;
            if (_loggedIn || Common.State.CleanupOnly || Common.State.BoundChild != null || !Common.NoChild() ||
                lifetime.Prepare(true) != startupTicket) { ShowWarning(L.Get("VerifyLink")); return; }
            explicitQuit = true;
            CancelLogin();
            return;
        }
        if (!CanReview || Environment.TickCount64 < handoffUntil || lifetime.Prepare(true) is not { } ticket)
        {
            ShowWarning(L.Get("ReviewExit"));
            return;
        }
        await ExitDesktop(ticket);
    }

    async Task ExitDesktop(DesktopLifetime.Ticket ticket)
    {
        bool releaseControl = ticket.Explicit && controlHeld;
        bool CanProceed() => releaseControl ? CanReview && controlHeld : CanClean;
        if (exiting || !CanProceed()) return;
        exiting = true;
        bool committed = false, sent = false;
        int generation = Common.State.Connection;
        bool Current() => CanProceed() && generation == Common.State.Connection && lifetime.Prepare(ticket.Explicit) == ticket;
        try
        {
            if (ticket.Explicit)
            {
                var snapshot = await AdminCall(new() { ["op"] = "ping" });
                if (!Current() || (bool?)snapshot["ok"] != true || (bool?)snapshot["available"] != true ||
                    snapshot["tasks"] is not JsonArray tasks) throw new InvalidOperationException();
                if ((tasks.Count > 0 || lifetime.Users > 0) && MessageBox.Show(
                    L.Format("ExitImpact", lifetime.Users, tasks.Count), L.Get("ExitTitle"),
                    MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
                if (!Current()) return;
                if (releaseControl)
                {
                    HideControl(true);
                    releaseControl = false;
                }
                foreach (var task in tasks)
                {
                    if (!Current()) throw new InvalidOperationException();
                    var result = await AdminCall(new() { ["op"] = "finish_reviewed", ["key"] = (string)task!["key"]!,
                        ["version"] = (int)task["version"]! });
                    if ((bool?)result["finished"] != true) throw new InvalidOperationException();
                }
            }
            if (!Current()) return;
            var review = await AdminCall(new() { ["op"] = "review_signout" });
            if (!Current()) return;
            if ((bool?)review["idle"] != true) throw new InvalidOperationException();
            if ((int?)review["pendingDesktops"] > 0)
            {
                var cleanup = await AdminCall(new() { ["op"] = "review_desktops" });
                if (!Current()) return;
                if ((int?)cleanup["pendingDesktops"] != 0) throw new InvalidOperationException();
                review = await AdminCall(new() { ["op"] = "review_signout" });
                if (!Current()) return;
            }
            if ((bool?)review["idle"] != true || (int?)review["pendingDesktops"] != 0)
                throw new InvalidOperationException();
            VerifyOriginal();
            if (!WtsActive() || !Current() || !lifetime.Commit(ticket)) return;
            committed = true;
            explicitQuit = ticket.Explicit;
            submittedAfter = Common.State.ShutdownAttempt;
            Common.State.Lifetime = UsageStatus();
            Common.State.Write("signing-out", L.Get("EndRequested"), _width, _height);
            SessionLog.Write("exit-commit", Common.State.BoundChild);
            var reply = await AdminCall(new() { ["op"] = "logoff" }, beforeWrite: () => sent = true);
            if ((bool?)reply["ok"] != true)
            {
                if ((bool?)reply["ok"] == false) sent = false;
                throw new InvalidOperationException();
            }
            // Capture the actual receipt even if Windows tears down the agent before the next beat.
            if (!_closing && submittedAfter >= 0 && generation == Common.State.Connection &&
                (string?)reply["shutdown"] == "checking" && (int?)reply["shutdownAttempt"] is int attempt && attempt > submittedAfter)
                Common.State.ObserveAttempt(attempt);
            // Only MonitorDisplay can declare success after verifying the child has disappeared.
        }
        catch
        {
            // A cancellation heartbeat may have resolved this attempt while the reply was in flight.
            if (_closing || (committed ? submittedAfter < 0 : !Current())) return;
            if (!sent)
            {
                explicitQuit = false;
                submittedAfter = -1;
                lifetime.Block("review_required");
                // Before commitment the heartbeat must still see a change and publish the blocker.
                if (committed && !lost)
                {
                    Common.State.Lifetime = UsageStatus();
                    Try(() => Common.State.Write("logged-in", LoginNotice(), _width, _height));
                }
            }
            else
            {
                unknownSubmission = true;
                Try(() => Common.State.Write("unknown", L.Get("VerifyLink"), _width, _height));
            }
            SessionLog.Write(sent ? "exit-unknown" : "exit-blocked", Common.State.BoundChild);
            ShowWarning(L.Get(sent ? "VerifyLink" : "ReviewExit"));
        }
        finally { exiting = false; }
    }

    void ObserveShutdown(string? phase, int attempt)
    {
        if (submittedAfter < 0 || attempt <= submittedAfter) return;
        unknownSubmission = false;
        if (phase == "cancelled") CancelExit();
    }

    void CancelExit()
    {
        unknownSubmission = false;
        lifetime.Block("signout_cancelled");
        explicitQuit = false;
        submittedAfter = -1;
        SessionLog.Write("exit-cancelled", Common.State.BoundChild);
    }
}
