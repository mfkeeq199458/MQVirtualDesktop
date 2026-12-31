using System.Text.Json.Nodes;
using MQVirtualDesktop;

// 仅使用合成快照和假投递；不创建进程、任务或真实窗口。
static class NormalCloseChecks
{
    internal static void Run()
    {
        var child = new LocalSession.Child(7, 10, 123);
        if (!LocalSession.Matches(child, child) || LocalSession.Matches(child, null) ||
            LocalSession.Matches(child, child with { Logon = 124 }) || LocalSession.Matches(child, child with { Id = 7 }) ||
            SessionShutdown.MayReopen(true, true) || SessionShutdown.MayReopen(false, false) || !SessionShutdown.MayReopen(false, true))
            throw new TestFailureException("Reused session or unverified sign-out");
        var offline = new AgentClient();
        offline.Dispose(); // Fail before any connection attempt; no product pipe is opened.
        bool writing = false;
        try
        {
            offline.Call(new() { ["op"] = "ping" }, beforeWrite: () => writing = true);
            throw new TestFailureException("Disposed agent accepted a request");
        }
        catch (ObjectDisposedException) { }
        if (writing) throw new TestFailureException("Preflight failure treated as possible delivery");
        var id = Guid.NewGuid();
        if (Router.ParseUsage(JsonValue.Create(id.ToString("N"))) != id) throw new TestFailureException("使用权解析失败");
        foreach (JsonNode? invalid in new JsonNode?[] { null, 1, "", Guid.Empty.ToString("N"), id.ToString("D"), " " + id.ToString("N") })
        {
            try { Router.ParseUsage(invalid); throw new TestFailureException("错误代次被接受"); }
            catch (ArgumentException) { }
        }
        using var router = new Router(1, () => true);
        foreach (string op in new[] { "finish_owned", "finish_reviewed" })
        {
            try { router.Route(new() { ["op"] = op, ["test"] = true }, false, 0); throw new TestFailureException("非管理通道获准结束任务"); }
            catch (InvalidOperationException e) when (e.Message == L.Get("AgentInvalid")) { }
        }
        var request = new JsonObject { ["op"] = "finish_owned", ["owner"] = "session:absent", ["usage"] = id.ToString("N") };
        for (int i = 0; i < 2; i++)
            if ((bool?)router.Route(request, true, 0)["finished"] != true) throw new TestFailureException("空使用权完成不幂等");
        var stale = new JsonObject { ["op"] = "list_windows", ["owner"] = "session:absent", ["usage"] = id.ToString("N"), ["test"] = Common.Testing };
        try { router.Route(stale, false, 0); throw new TestFailureException("迟到的已释放使用权通过准入"); }
        catch (InvalidOperationException e) when (e.Message == L.Get("TaskStopped")) { }
        if (stale.ContainsKey("usage")) throw new TestFailureException("内部代次残留在工具参数中");

        var member = new CloseReview.Member(1, 100, "sample");
        var first = new CloseReview.Top(10, 1, Guid.NewGuid(), 0, Guid.Empty);
        var second = first with { Handle = 20, Instance = Guid.NewGuid() };
        var snapshot = new CloseReview.Snapshot([member], [first, second]);
        var plan = new NormalClose();
        int sent = 0;
        bool Post() { sent++; return true; }
        if (plan.Submit(snapshot, first, () => false) || !plan.Submit(snapshot, first, Post) ||
            plan.Submit(snapshot, first, Post) || sent != 1 || plan.Submitted != 1)
            throw new TestFailureException("投递失败后不能重查，或重复发送关闭");
        foreach (var changed in new[]
        {
            snapshot with { Processes = [member with { Started = 200 }] },
            snapshot with { Windows = [second, first with { Instance = Guid.NewGuid() }] },
            snapshot with { Windows = [second, first with { Owner = second.Handle }] }
        })
            if (plan.Submit(changed, second, Post)) throw new TestFailureException("新窗口或进程进入旧关闭范围");
        if (!plan.Submit(snapshot with { Windows = [second] }, second, Post) || sent != 2)
            throw new TestFailureException("前一窗口消失后不能继续关闭原有窗口");

        const long normal = 0x00C80000;
        if (!NormalClose.Candidate("sample", "clean", normal, 0) || NormalClose.Candidate("sample", "*dirty", normal, 0) ||
            NormalClose.Candidate("#32770", "sample", normal, 0) || NormalClose.Candidate("ConsoleWindowClass", "sample", normal, 0) ||
            NormalClose.Candidate("sample", null, normal, 0) || NormalClose.Candidate("sample", "sample", normal | 0x80000000, 0))
            throw new TestFailureException("窗口关闭准入错误");
    }
}
