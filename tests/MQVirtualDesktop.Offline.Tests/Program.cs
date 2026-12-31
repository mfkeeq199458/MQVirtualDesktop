using System.Drawing;
using System.Text.Json.Nodes;
using MQVirtualDesktop;

int checks = 0;
void Assert(bool ok, string name)
{
    if (!ok) throw new Exception(name);
    Interlocked.Increment(ref checks);
}
void Deny(Action action, string name)
{
    try { action(); }
    catch (InvalidOperationException) { Assert(true, name); return; }
    throw new Exception($"未拦截{name}");
}

LifetimeChecks.Run(Assert);
var proof = new SessionEvidence(7, 15, 7, 15, true, true, true);
foreach (var invalid in new[] {
    proof with { Main = 0 }, proof with { Child = 0 }, proof with { Child = 7, AgentSession = 7 },
    proof with { Parent = 1 }, proof with { AgentSession = 7 }, proof with { CreatedHere = false },
    proof with { AgentPathVerified = false }, proof with { AgentResponding = false }
}) Deny(() => new OfflineDesktop(invalid), "未知会话");

var desk = new OfflineDesktop(proof);
Deny(() => desk.Connect(new(false)), "共享连接");
var channel = new Connection(true);
var a = desk.Connect(channel);
Deny(() => desk.Connect(channel), "重复连接");
var b = desk.Connect(new(true));
var c = desk.Connect(new(true));
var d = desk.Connect(new(true));
var all = new[] { a, b, c, d };
Deny(() => desk.Connect(new(true)), "第五个区域");
Deny(() => desk.SetExclusive(true), "忙时切换");
WindowInfo Sample(Client client) => new(new(15, client.Generation, 100, 200, 1), client.Tile, "同名编辑器");
foreach (var client in all)
{
    var tile = client.Tile;
    Assert(all.All(x => x == client || !tile.IntersectsWith(x.Tile)), "区域重叠");
    Assert(desk.Translate(client, new(0, 0)) == tile.Location, "原点");
    Assert(desk.Translate(client, new(1439, 899)) == new Point(tile.Right - 1, tile.Bottom - 1), "右下角");
    foreach (var p in new Point[] { new(-1, 0), new(0, -1), new(1440, 0), new(0, 900), new(int.MaxValue, 0) })
        Deny(() => desk.Translate(client, p), "越界坐标");
    desk.Observe(client, Sample(client));
}
Guid Find(Client client) => desk.Find(client, "同名编辑器");
var refs = all.ToDictionary(x => x, Find);
var wa = refs[a];
var wb = refs[b];
var original = Sample(a);
Deny(() => desk.Observe(b, original with { Bounds = b.Tile }), "接管窗口");
Deny(() => desk.Read(a, Guid.NewGuid()), "伪造引用");

var first = desk.RequestInput(a)!;
Assert(desk.RequestInput(b) == null && desk.RequestInput(c) == null && desk.RequestInput(b) == null, "竞争");
var status = desk.Status();
Assert(status.Holder == a.Generation && status.Waiting.SequenceEqual([b.Generation, c.Generation]), "等待顺序");
Deny(() => desk.Append(b, first, wb, "错"), "借用租约");
Deny(() => desk.Release(a), "操作中释放");
first.Dispose();
Assert(desk.RequestInput(c) == null, "插队");
using (var second = desk.RequestInput(b)!)
{
    first.Dispose();
    desk.Append(b, second, wb, "");
}
using (var third = desk.RequestInput(c)!) desk.Append(c, third, refs[c], "");
Deny(() => desk.Append(a, first, wa, "错"), "过期租约");

string Line(Client client, int round) => $"区域{client.Generation}第{round}轮\n";
using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
await Task.WhenAll(all.Select(client => Task.Run(async () =>
{
    string expected = "";
    for (int i = 1; i <= 12; i++)
    {
        OfflineDesktop.InputLease? lease;
        while ((lease = desk.RequestInput(client)) == null) await Task.Delay(1, deadline.Token);
        using (lease)
        {
            foreach (var other in all.Where(x => x != client))
            {
                Deny(() => desk.Read(client, refs[other]), "跨区读取");
                Deny(() => desk.Append(client, lease, refs[other], "错"), "跨区写入");
            }
            var line = Line(client, i);
            desk.Append(client, lease, Find(client), line);
            expected += line;
        }
        desk.SetClipboard(client, expected);
        await Task.Yield();
        Assert(desk.Clipboard(client) == expected, "区域剪贴板");
        Assert(desk.Read(client, refs[client]) == expected, "完整中文文本");
    }
})));
Console.WriteLine("内存模拟通过，四个客户端各 12 轮，同名窗口跨区读写均被拒绝。");

desk.Observe(a, original with { Password = true });
Deny(() => desk.Read(a, wa), "密码读取");
var reused = original with { Identity = original.Identity with { Started = 201 } };
desk.Observe(a, reused);
Deny(() => desk.Read(a, wa), "进程重启");
var previous = Find(a);
desk.Observe(a, reused with { Identity = reused.Identity with { Instance = 2 } });
Deny(() => desk.Read(a, previous), "同进程句柄复用");
desk.Destroy(reused.Identity);
Assert(desk.Read(a, Find(a)) == "", "迟到销毁事件");
desk.Destroy(Sample(b).Identity);
Deny(() => desk.Read(b, wb), "窗口销毁");
desk.Observe(b, Sample(b));
var fresh = Find(b);
Deny(() => desk.Observe(b, Sample(b) with { Identity = Sample(b).Identity with { Session = 7 } }), "主会话窗口");
Deny(() => desk.Read(b, fresh), "身份异常后旧引用");
Deny(() => desk.Clipboard(b), "暂停后剪贴板");
Deny(() => desk.Observe(c, Sample(c) with { Bounds = new(c.Tile.X, c.Tile.Y, int.MaxValue, 50) }), "溢出窗口");
Deny(() => desk.RequestInput(c), "越界暂停");
using (var lease = desk.RequestInput(d)!)
{
    desk.Pause(d);
    Deny(() => desk.Append(d, lease, refs[d], "错"), "暂停后写入");
    Assert(desk.RequestInput(a) == null, "清理期间抢占");
}
var last = Find(a);
foreach (var client in all) desk.Release(client);
Assert(desk.Status().Waiting.Length == 0 && desk.Status().Holder == null, "租约清理");
desk.SetExclusive(true);
var next = desk.Connect(channel);
Assert(desk.Clipboard(next) == "", "区域复用后剪贴板已清空");
Assert(next.Tile.Size == new Size(3240, 2160), "独占工作区");
Deny(() => desk.Connect(new(true)), "独占冲突");
desk.Observe(next, original);
Deny(() => desk.Read(next, last), "旧引用");
Deny(() => desk.Read(a, Find(next)), "旧代次");
desk.Release(next);
desk.SetExclusive(false);
var final = desk.Connect(new(true));
Deny(() => desk.VerifySession(proof with { AgentResponding = false }), "代理中断");
Deny(() => desk.VerifySession(proof), "自动恢复");
Deny(() => desk.RequestInput(final), "失联后写入");
desk.Release(final);
Assert(InputPolicy.Decide(Outcome.NotExecuted) == NextStep.TryAlternative, "未执行");
Assert(InputPolicy.Decide(Outcome.Confirmed) == NextStep.Complete, "成功");
Assert(InputPolicy.Decide(Outcome.Unknown) == NextStep.Observe, "结果不明");
Assert(InputPolicy.Decide((Outcome)99) == NextStep.Observe, "未知结果");

// 以下直接编译实机的引用表和等待逻辑。时间、窗口和控件均来自本地测试数据。
long now = 0;
var handles = new DesktopReferences(() => now);
var otherTask = new DesktopReferences(() => now);
var target = new WindowTarget(4, 8, 12, new Rectangle(0, 0, 320, 200), "first", Guid.NewGuid(),
    [new OwnerIdentity(3, 8, 12, Guid.NewGuid())]);
var windowId = handles.List([(target, new JsonObject())], 0)["windows"]![0]!["window"]!.GetValue<string>();
var nodes = new JsonArray(new JsonObject
{
    ["id"] = "e0", ["depth"] = 0, ["role"] = "Button", ["name"] = "确认", ["enabled"] = true,
    ["processId"] = 8, ["actions"] = new JsonArray("invoke"), ["automationId"] = "submit",
    ["path"] = new JsonArray(0, 1), ["runtimeId"] = new JsonArray(8, 9),
    ["text"] = "正文", ["selectedText"] = "选区"
});
var firstSnapshot = handles.RememberObservation(target, nodes);
Deny(() => otherTask.Window(windowId), "跨任务窗口表");
Deny(() => otherTask.TakeElement(firstSnapshot, "e0"), "跨任务快照");
nodes[0]!["name"] = "更改";
var taken = handles.TakeElement(firstSnapshot, "e0");
Assert(taken.Element.Name == "确认" && taken.Window.Instance == target.Instance &&
    taken.Window.Owners.Single() == target.Owners.Single(), "快照独立副本及所有者链");
Assert(taken.Element.Actions.SequenceEqual(["invoke"]) && taken.Element.Path.SequenceEqual([0, 1]) &&
    taken.Element.RuntimeId.SequenceEqual([8, 9]) && taken.Element.AutomationId == "submit" && taken.Element.ProcessId == 8,
    "控件动作所需的身份和能力");
var fields = System.Text.Json.JsonSerializer.SerializeToNode(taken.Element)!.AsObject();
Assert(fields.Count == 8 && !fields.ContainsKey("Text") && !fields.ContainsKey("SelectedText"), "控件引用不缓存正文或选区");
Deny(() => handles.TakeElement(firstSnapshot, "e0"), "实机快照重复使用");
var wrong = handles.RememberObservation(target, nodes);
try { handles.TakeElement(wrong, "other"); throw new Exception("未知控件未被拦截"); }
catch (ArgumentException) { Assert(true, "错误控件"); }
Deny(() => handles.TakeElement(wrong, "e0"), "错误动作消耗快照");
var expiring = handles.RememberObservation(target, nodes);
now += 89999;
Assert(handles.Window(windowId) == target && handles.RemainingMs == 1, "引用到期前一毫秒");
now++;
Deny(() => handles.Window(windowId), "窗口 90 秒到期");
Deny(() => handles.TakeElement(expiring, "e0"), "控件 90 秒到期");
var refreshed = handles.List([(target, new JsonObject())], 0)["windows"]![0]!["window"]!.GetValue<string>();
Assert(refreshed != windowId, "到期后重新分配窗口标识");
var invalidated = handles.RememberObservation(target, nodes);
handles.InvalidateObservations();
Deny(() => handles.TakeElement(invalidated, "e0"), "输入后控件失效");
Assert(handles.Window(refreshed) == target, "控件失效保留窗口引用");
handles.Clear();
Deny(() => handles.Window(refreshed), "重新列窗清空引用");

foreach (int count in new[] { 0, 1, 255, 256, 257, 300, 512, 513 })
{
    int readCount = 0, offset = 0;
    string? priorWindow = null;
    while (true)
    {
        var page = handles.List(Enumerable.Range(1, count).Select(i => (target with { Handle = i }, new JsonObject())), offset);
        var items = page["windows"]!.AsArray();
        Assert(items.Count == Math.Min(256, count - offset), "窗口分页大小");
        if (priorWindow != null) Deny(() => handles.Window(priorWindow), "换页后旧引用失效");
        foreach (var item in items)
        {
            string id = item!["window"]!.GetValue<string>();
            Assert(handles.Window(id).Handle == ++readCount, "本页每一条引用均可用");
            priorWindow = id;
        }
        Assert((bool?)page["truncated"] == (readCount < count), "窗口截断提示");
        if ((int?)page["nextOffset"] is not int nextOffset) break;
        Assert(nextOffset == readCount, "下一页偏移");
        offset = nextOffset;
    }
    Assert(readCount == count, "各页合计");
}
// 过滤只发生在已核实的自有窗口集合上，offset 从匹配结果计算。
var matches = handles.List(Enumerable.Range(1, 600).Select(i => (
    target with { Handle = i, Pid = i % 2 == 0 ? 8 : 9 },
    new JsonObject { ["title"] = "窗口" + i, ["process"] = "MyApp" })), 256, 8, "MYapp");
Assert(matches["windows"]!.AsArray().Count == 44 && (bool?)matches["truncated"] == false, "筛选后分页");
Assert(handles.Window((string)matches["windows"]![0]!["window"]!).Handle == 514, "筛选后偏移量");
Assert((long?)matches["expiresInMs"] == 90000, "窗口引用剩余有效期");
var titleMatches = handles.List([(target, new JsonObject { ["title"] = "工作 Test" })], 0, query: "作 t");
Assert(titleMatches["windows"]!.AsArray().Count == 1, "中英文标题子串");
var none = handles.List([(target, new JsonObject { ["process"] = "myapp" })], 0, pid: 9);
Assert(none["windows"]!.AsArray().Count == 0, "PID 过滤不能触及其他任务");

var tree = new JsonObject { ["elements"] = nodes, ["truncated"] = false, ["warnings"] = new JsonArray() };
bool Matches(string state, string name) => DesktopWait.Matches(tree, new JsonObject { ["state"] = state, ["name"] = name });
Assert(Matches("enabled", "更改") && !Matches("disabled", "更改"), "可用状态");
Assert(Matches("exists", "更改") && !Matches("unknown", "更改"), "等待条件白名单");
Assert(Matches("missing", "确认") && !Matches("missing", "更改"), "控件消失");
tree["truncated"] = true;
Assert(!Matches("missing", "确认"), "截断时不报告消失");
tree["truncated"] = false;
tree["warnings"]!.AsArray().Add("unavailable");
Assert(!Matches("missing", "确认"), "漏读时不报告消失");
tree["warnings"] = new JsonArray();
Assert(!DesktopWait.Matches(tree, new() { ["state"] = "missing", ["text"] = "确认" }), "禁止按部分文字判断消失");
// 被裁短的前缀不能当作完整标识，最终比较应由持有原始属性的控件工作进程完成。
foreach (var field in new[] { "name", "automationId" })
{
    var clipped = tree.DeepClone().AsObject();
    var entry = clipped["elements"]![0]!.AsObject();
    entry[field] = "前缀";
    entry[field + "Exact"] = false;
    Assert(!DesktopWait.Matches(clipped, new() { [field] = "前缀" }), field + " 截断后不能误认前缀");
    entry[field + "Exact"] = true;
    Assert(!DesktopWait.Matches(clipped, new() { [field] = "前缀后缀", ["state"] = "missing" }), field + " 截断后误报消失");
    var complete = await DesktopWait.RunAsync(new() { [field] = "前缀后缀", ["timeout"] = 0 }, (request, _) =>
    {
        Assert((string?)request[field] == "前缀后缀", "准确条件必须传给控件读取进程");
        return Task.FromResult(clipped);
    }, default);
    Assert((bool?)complete["matched"] == true, "原始长属性可精确匹配");
}
int observations = 0;
var observed = await DesktopWait.RunAsync(new() { ["timeout"] = 0, ["name"] = "更改" },
    (_, _) => { observations++; return Task.FromResult(tree); }, CancellationToken.None);
Assert(observations == 1 && (bool?)observed["matched"] == true, "零等待仅观察一次");
try
{
    await DesktopWait.RunAsync(new() { ["timeout"] = 1, ["name"] = "更改" }, async (_, _) =>
    {
        await Task.Delay(15);
        return tree;
    }, default);
    throw new Exception("接受了超过截止时间的观察");
}
catch (TimeoutException) { Assert(true, "迟到的观察不得解除等待"); }
using (var cancelled = new CancellationTokenSource())
{
    cancelled.Cancel();
    try
    {
        await DesktopWait.RunAsync(new() { ["timeout"] = 0, ["name"] = "更改" },
            (_, _) => throw new Exception("取消后仍调用观察"), cancelled.Token);
        throw new Exception("忽略取消");
    }
    catch (OperationCanceledException) { Assert(true, "取消优先于零超时观察"); }
}
nodes[0]!["depth"] = 1;
Assert(!DesktopWait.HasRoot(nodes) && !Matches("missing", "确认") && !Matches("exists", "更改"), "根控件缺失不得恢复或确认条件");
nodes.Clear();
Assert(!DesktopWait.HasRoot(nodes) && !Matches("missing", "确认"), "空观察不能确认恢复或消失");
tree.Remove("elements");
Assert(!Matches("missing", "确认"), "无观察结果不能确认消失");
Console.WriteLine("实机引用期限、快照消费与条件等待离线检查通过。");
Console.WriteLine($"MQVirtualDesktop 离线检查通过 {checks} 项。");
