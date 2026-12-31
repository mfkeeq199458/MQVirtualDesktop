using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json.Nodes;
using MQVirtualDesktop;

// Uses a unique test pipe per connection, never the product listener, state directory, RDP or WTS.
static class LifetimePipeChecks
{
    static string Name(Guid id) => "MQVirtualDesktop-Offline-" + id.ToString("N");

    static void Check(bool condition, string message)
    {
        if (!condition) throw new TestFailureException(message);
    }

    static async Task<LifetimePipe> Connect(Guid id, string launch, CancellationToken stop)
    {
        var pipe = new NamedPipeClientStream(".", Name(id), PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            await pipe.ConnectAsync(stop);
            AccountPipe.VerifyOwner(pipe);
            return new(pipe, launch);
        }
        catch { pipe.Dispose(); throw; }
    }

    // Returning from this separate process without a finish message exercises OS handle cleanup.
    internal static async Task Peer(Guid id)
    {
        using var limit = new CancellationTokenSource(5000);
        var client = await Connect(id, id.ToString("N"), limit.Token);
        await client.Send("join", "session:departed");
        GC.KeepAlive(client);
    }

    internal static async Task Run()
    {
        using var limit = new CancellationTokenSource(15000);
        var stop = limit.Token;
        long now = 0;
        var life = new DesktopLifetime(DesktopOrigin.Mcp, () => Interlocked.Read(ref now));
        var id = Guid.NewGuid();
        string launch = id.ToString("N");
        int releases = 0;
        string? failure = null;
        Task<string?> Release(DesktopLifetime.Use use)
        {
            Interlocked.Increment(ref releases);
            if (failure == "finish_pending_unlock") life.Defer(use);
            else life.Complete(use, failure);
            return Task.FromResult(failure);
        }
        var channels = new LifetimeChannels(launch, life, () => false,
            () => new() { ["remainingUsers"] = life.Users, ["reason"] = life.Reason }, Release, () => { }, () => { }, stop);
        var servers = new List<Task>();
        async Task<LifetimePipe> Open(string expected, CancellationToken cancel, bool manager = false, LifetimeChannels? listener = null)
        {
            var name = Guid.NewGuid();
            var server = AccountPipe.Create(Name(name), 1);
            var accepted = server.WaitForConnectionAsync(stop);
            var client = await Connect(name, expected, cancel);
            await accepted;
            servers.Add((listener ?? channels).Serve(server, manager));
            return client;
        }
        using (var stale = await Open(Guid.NewGuid().ToString("N"), stop))
        {
            try { await stale.Send("join", "session:old"); throw new TestFailureException("Stale LaunchId accepted"); }
            catch (IOException) { }
        }
        using (var probe = await Open(launch, stop))
        {
            for (int n = 0; n < 3; n++) await probe.Send("status");
            try { await probe.Send("window"); throw new TestFailureException("Client registered a window"); }
            catch (InvalidOperationException) { }
        }
        Check(!life.HasWindows && life.Users == 0, "Probe reserved a lease");
        using var usage = new McpUsage((expected, token) => Open(expected, token));
        using var a = usage.Join("a", launch);
        Check(usage.Join("a", launch) == a && life.Users == 1, "Duplicate claim");
        var description = new JsonObject();
        usage.Describe("a", Guid.NewGuid().ToString("N"), description);
        Check(!description.ContainsKey("usageId"), "Old token leaked into another host's status");
        usage.Describe("a", launch, description);
        Check((string?)description["usageId"] == a.Token, "Current usage missing");
        using var b = usage.Join("b", launch);
        Check(life.Users == 2 && life.Prepare() == null, "Startup not protected");
        life.Ready();
        Check((bool?)usage.Finish("a", null)["finished"] == true && life.Users == 1, "A released B");
        usage.Flushed();
        await servers[^2].WaitAsync(stop);
        Check((bool?)usage.Finish("a", a.Token)["finished"] == true && releases == 1, "Duplicate finish replayed");
        Check((bool?)usage.Finish("a", b.Token)["finished"] == false, "Other receipt was accepted");
        using var next = usage.Join("a", launch);
        Check(next.Token != a.Token && (bool?)usage.Finish("a", null)["finished"] == false &&
            (bool?)usage.Finish("a", a.Token)["finished"] == false && releases == 1, "Old finish reached new task");
        failure = "user_confirmation_required";
        Check((bool?)usage.Finish("a", next.Token)["finished"] == false && life.Users == 2, "Blocked task dropped");
        failure = "busy";
        Check((string?)usage.Finish("b", b.Token)["reason"] == failure, "B received A's blocker");
        failure = "user_confirmation_required";
        Check((string?)usage.Finish("a", next.Token)["reason"] == failure, "A received B's blocker");
        failure = null;
        Check((bool?)usage.Finish("a", next.Token)["finished"] == true, "Corrected task could not finish");
        usage.Flushed();
        await servers[^1].WaitAsync(stop);
        Check((bool?)usage.Finish("b", b.Token)["finished"] == true && life.Users == 0 && life.Prepare() == null &&
            life.Prepare(true) == null, "Exit preceded final response");
        usage.Flushed();
        await Task.WhenAll(servers).WaitAsync(stop);
        Check(life.Prepare() != null, "Flush did not unblock exit");

        using var window = await Open(launch, stop, manager: true);
        await window.Send("window");
        Check(life.HasWindows && life.Prepare() == null, "Manager not protected");
        using var testServer = AccountPipe.Create(Name(id), 1);
        var wait = testServer.WaitForConnectionAsync(stop);
        using var peer = Process.Start(new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false, CreateNoWindow = true, ArgumentList = { "offline-lease-peer", launch }
        })!;
        await wait;
        await channels.Serve(testServer, false).WaitAsync(stop);
        await peer.WaitForExitAsync(stop);
        Check(peer.ExitCode == 0 && life.Users == 0 && life.Reason == "reconnect_grace", "Client exit missed");
        Interlocked.Add(ref now, 14999);
        using var resumed = usage.Join("session:departed", launch, resume: true);
        Check(life.Users == 1 && life.Due().Length == 0, "Resume lost original use");
        usage.Drop("session:departed");
        await servers[^1].WaitAsync(stop);
        Interlocked.Add(ref now, 15000);
        var expired = life.Due().Single();
        Check(expired.Task == resumed.Token && life.BeginRelease(expired), "Grace lost task generation");
        await Release(expired);
        Check(life.Reason == "manager_open", "Manager was released by client EOF");
        await channels.CloseManagers();
        Check(await window.WaitForExit(stop), "Manager missed final exit notification");
        window.Dispose();
        await Task.WhenAll(servers).WaitAsync(stop);
        Check(!life.HasWindows && life.Prepare() != null, "Window leaked after EOF");

        // An owner can survive its host in shared mode. The new host knows nothing about old IDs.
        string oldLaunch = Guid.NewGuid().ToString("N");
        var oldLife = new DesktopLifetime(DesktopOrigin.Mcp, () => 0);
        var oldHost = new LifetimeChannels(oldLaunch, oldLife, () => false, () => new(),
            _ => throw new TestFailureException("Old host received finish"), () => { }, () => { }, stop);
        using var shared = new McpUsage((expected, token) => Open(expected, token, listener: expected == oldLaunch ? oldHost : channels));
        foreach (string owner in new[] { "survivor", "lost-check" })
        {
            var old = shared.Join(owner, oldLaunch);
            if (owner == "lost-check")
            {
                old.Dispose();
                try { shared.Join(owner, oldLaunch); throw new TestFailureException("Dead lease remained current"); }
                catch (ObjectDisposedException) { }
                catch (IOException) { }
                Check(shared.Current(owner) == null, "Failed check left a live lease");
            }
            var replacement = shared.Join(owner, launch);
            Check(shared.Current(owner) == replacement && replacement != old &&
                (bool?)shared.Finish(owner, null)["finished"] == false && (bool?)shared.Finish(owner, old.Token)["finished"] == false &&
                (bool?)shared.Finish(owner, replacement.Token)["finished"] == true, "Host change accepted a stale completion");
            shared.Flushed();
        }
        await Task.WhenAll(servers).WaitAsync(stop);
        Check(oldLife.Users == 0 && life.Prepare() != null, "Host change leaked a lease");
        failure = "finish_pending_unlock";
        var paused = usage.Join("paused", launch);
        var deferred = usage.Finish("paused", paused.Token);
        int submitted = releases;
        Check((bool?)deferred["finished"] == false && (string?)deferred["reason"] == failure &&
            (string?)usage.Finish("paused", paused.Token)["reason"] == failure &&
            (string?)usage.Finish("paused", Guid.NewGuid().ToString("N"))["reason"] == "usage_id_required" && releases == submitted,
            "Deferred finish replayed or reported as complete");
        var queued = life.Due().Single();
        Check(queued.Task == paused.Token && life.BeginRelease(queued), "Wrong deferred lease");
        failure = null;
        await Release(queued);
        Check(life.Prepare() == null, "Deferred finish lost receipt barrier");
        usage.Flushed();
        await Task.WhenAll(servers).WaitAsync(stop);
        Check(life.Prepare() != null, "Deferred finish leaked a lease");
        Console.WriteLine("Lifetime pipes: shared leases, per-owner blockers, host replacement, receipt barrier, manager, peer exit and reconnect passed.");
    }
}
