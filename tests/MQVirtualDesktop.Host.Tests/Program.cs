using MQVirtualDesktop;
using System.Globalization;
using System.Text.Json.Nodes;

if (args is ["offline-lease-peer", var pipeId] && Guid.TryParseExact(pipeId, "N", out var offlineId))
{
    LifetimePipeChecks.Peer(offlineId).GetAwaiter().GetResult();
    return;
}
if (args is ["lifetime-pipes"])
{
    LifetimePipeChecks.Run().GetAwaiter().GetResult();
    return;
}
if (args is ["normal-close"])
{
    DoctorChecks.Run();
    LocalChecks.Run();
    NormalCloseChecks.Run();
    Console.WriteLine("Normal closure and owner guards passed (synthetic snapshots only).");
    return;
}
if (args is ["force-end-sample"])
{
    Thread.Sleep(15000);
    return;
}
if (args is ["folder-snapshot"])
{
    var server = new Thread(FolderSnapshots.Serve);
    server.SetApartmentState(ApartmentState.STA);
    server.Start();
    server.Join();
    return;
}
if (args.Length == 0 || args is ["folder-check"])
{
    FolderSnapshots.Run();
    if (args.Length != 0) return;
}

if (args is ["office-samples", var sampleLaunch, var sampleHost, var sampleStarted, "check" or "clean", ..])
{
    try
    {
        WorkspaceSamples.Documents(sampleLaunch, int.Parse(sampleHost, CultureInfo.InvariantCulture),
            long.Parse(sampleStarted, CultureInfo.InvariantCulture), args[5..], args[4] == "clean");
    }
    catch (Exception e) { Console.Error.WriteLine(e.Message); Environment.ExitCode = 1; }
    return;
}

if (args is ["folder-samples", var folderInstance, .., var hostProcess, var hostStart, "check" or "clean"] &&
    args.Length is 6 or 7)
{
    try
    {
        SampleCleanup.Check(folderInstance, int.Parse(hostProcess, CultureInfo.InvariantCulture),
            long.Parse(hostStart, CultureInfo.InvariantCulture), false,
            args[2..^3].ToDictionary(key => key, _ => "folder"), new Dictionary<string, byte[]>(), args[^1] == "clean");
    }
    catch (Exception e) { Console.Error.WriteLine(e.Message); Environment.ExitCode = 1; return; }
    Console.WriteLine(args[^1] == "clean" ? "已清理资源管理器测试空目录。" : "资源管理器测试空目录已核验。");
    return;
}

if (args is ["workspace-samples" or "browser-samples", var instance, var task, var pid, var started, "check" or "clean"])
{
    try
    {
        WorkspaceSamples.Check(instance, task, int.Parse(pid, CultureInfo.InvariantCulture),
            long.Parse(started, CultureInfo.InvariantCulture), args[^1] == "clean", args[0] == "workspace-samples");
    }
    catch (Exception e) { Console.Error.WriteLine(e.Message); Environment.ExitCode = 1; }
    return;
}

if (args.Length == 0 || args is ["ui-review"] or ["ui-review", _])
{
    var ui = new Thread(() =>
    {
        var probe = new System.Windows.Forms.NativeWindow();
        probe.CreateHandle(new System.Windows.Forms.CreateParams());
        nint hwnd = probe.Handle;
        try
        {
            if (DesktopWindows.RequirePid(hwnd) != Environment.ProcessId || DesktopWindows.ClassOf(hwnd).Length == 0)
                throw new TestFailureException("未认出本轮自建隐藏窗口");
        }
        finally { probe.DestroyHandle(); }
        foreach (nint invalid in new nint[] { 0, hwnd })
        {
            if (Layers.FocusOf(invalid) != 0 || Containment.InAnyJob(invalid, out _))
                throw new TestFailureException("错误采用前台焦点或作业");
            try { DesktopWindows.RequirePid(invalid); throw new TestFailureException("失效窗口返回进程"); }
            catch (InvalidOperationException e) when (e.Message == L.Get("WindowChanged")) { }
        }
        Frames.Run();
        UiReview.Run(args.Length == 2 ? args[1] : null);
    });
    ui.SetApartmentState(ApartmentState.STA);
    ui.Start();
    ui.Join();
    if (args.Length != 0) return;
    WorkspaceSamples.Run();
}

if (args is ["reader"] or ["reader", "--preview"])
{
    Console.WriteLine("reader");
    using var input = Console.OpenStandardInput();
    var requests = new WorkerReply(input);
    while (requests.Read(WorkerReply.RequestLimit, default) is { } line)
    {
        var job = JsonNode.Parse(line)!;
        int number = (int)job["number"]!;
        Console.WriteLine("read " + number);
        if ((bool?)job["request"]?["block"] == true) Thread.Sleep(5000);
        if ((bool?)job["request"]?["late"] == true) number--;
        if ((bool?)job["request"]?["damage"] == true)
        {
            Console.WriteLine("{");
            continue;
        }
        var reply = new JsonObject { ["number"] = number, ["result"] = new JsonObject { ["test"] = true, ["pid"] = Environment.ProcessId } }.ToJsonString();
        Console.WriteLine(reply.PadRight((int?)job["request"]?["pad"] ?? 0));
    }
    return;
}

if (args is ["reader-idle"])
{
    using var sampler = new ReadWorker();
    var window = new WindowTarget(0, 0, 0, Rectangle.Empty, "idle", Guid.Empty, []);
    var first = sampler.Read(window, new(), () => { });
    using var process = System.Diagnostics.Process.GetProcessById((int)first["pid"]!);
    var elapsed = System.Diagnostics.Stopwatch.StartNew();
    if (!process.WaitForExit(70000) || elapsed.ElapsedMilliseconds < 58000)
        throw new TestFailureException("读取进程未在空闲期结束时退出");
    var second = sampler.Read(window, new(), () => { });
    if ((bool?)second["worker"]!["reused"] != false || sampler.Starts != 2)
        throw new TestFailureException("空闲过期后仍在使用旧读取进程");
    Console.WriteLine($"已核验实际读取进程空闲 {elapsed.ElapsedMilliseconds} 毫秒后退出，下次观察成功换进程。");
    return;
}

// 由 AutomationWorker 通过重定向管道启动自身，模拟无响应的辅助功能提供程序。
if (args is ["worker"])
{
    using var input = Console.OpenStandardInput();
    var requests = new WorkerReply(input);
    var job = JsonNode.Parse(requests.Read(WorkerReply.RequestLimit, default)!)!;
    if (job["node"] != null)
    {
        Console.WriteLine("ready");
        if (requests.Read(5, default) != "apply") return;
    }
    if ((bool?)job["request"]!["block"] == true) Thread.Sleep(4500);
    Console.WriteLine("{\"test\":true}");
    return;
}

var cancelledPreview = new AgentClient();
cancelledPreview.Dispose();
try { cancelledPreview.Call(new() { ["op"] = "ping" }); throw new TestFailureException("取消后复用了旧观察管道"); }
catch (ObjectDisposedException) { }
DoctorChecks.Run();
NormalCloseChecks.Run();

// 消息循环在探测或完成中换代，只有仍属当前连接的异常可以通知宿主。
{
    int probes = 0, rejected = 0, stale = 0;
    using var watchdog = new System.Windows.Forms.Timer { Interval = 5000 };
    watchdog.Tick += (_, _) => Application.ExitThread();
    watchdog.Start();
    foreach (string stage in new[] { "probe", "ready", "current" })
    {
        bool changed = false;
        AgentWait.Start(Environment.TickCount64, () => changed, () =>
        {
            if (++probes == 3) Application.ExitThread();
            if (stage == "ready") return true;
            changed = stage == "probe";
            throw new IOException();
        }, () => { changed = true; throw new IOException(); },
        () => stale++, _ => { if (changed) stale++; else rejected++; });
    }
    Application.Run();
    if (probes != 3 || rejected != 1 || stale != 0)
        throw new TestFailureException("旧连接错误穿透或当前连接错误丢失");
    Console.WriteLine("探针和完成回调换代后丢弃旧异常，保留当前错误通过。");
}

if (HostForm.FallbackMode(false, true, "--skip-startup") != HostForm.LoginMode.Manual ||
    HostForm.FallbackMode(false, false, "--fallback") != HostForm.LoginMode.Saved ||
    HostForm.FallbackMode(false, false, "--skip-startup") != null ||
    HostForm.FallbackMode(true, true, "--fallback") != null)
    throw new TestFailureException("MCP、管理器或测试宿主登录回退方式错误");

int cases = 0, allowed = 0;
foreach (int reason in new[] { 0, 1, 2, 3, 4, 260, 516, 2055, 3847, 4615, 6151, 8455 })
{
    for (int flags = 0; flags < 16; flags++)
    {
        bool failed = (flags & 1) != 0, loggedIn = (flags & 2) != 0;
        bool first = (flags & 4) != 0, free = (flags & 8) != 0;
        bool actual = HostForm.CanRetry(reason, failed, loggedIn, first, free);
        bool expected = flags switch
        {
            12 => reason == 2055,
            13 => reason == 2055 || (reason >= 1 && reason <= 4),
            _ => false
        };
        if (actual != expected)
            throw new TestFailureException($"Unexpected credential fallback for reason {reason}, flags {flags}");
        if (actual) allowed++;
        cases++;
    }
}
Console.WriteLine($"Fallback tests: {cases} passed, allowed {allowed}");

foreach (var language in new[] { "en", "zh" })
{
    using var stream = typeof(HostForm).Assembly.GetManifestResourceStream($"MQVirtualDesktop.Locales.{language}.json")
        ?? throw new InvalidDataException(language);
    if (stream.Length == 0) throw new InvalidDataException(language);
}
Console.WriteLine("Embedded host languages OK");

// 纯协议测试，不连接宿主或启动模型。
{
    static JsonObject Chat(string id) => new() { ["_meta"] = new JsonObject { ["threadId"] = id } };
    static void MustReject(AgentBinding binding, JsonObject message)
    {
        try { binding.Require(message); }
        catch (InvalidOperationException e) when (e.Message == L.Get("SessionRequired")) { return; }
        throw new TestFailureException("错误接受不明确的对话标识");
    }
    var direct = new AgentBinding("CoDeX", false);
    try { direct.Require(new()); throw new TestFailureException("直接启动时缺少对话 ID 仍被接受"); }
    catch (InvalidOperationException e) when (e.Message == L.Get("ThreadRequired")) { }
    var sharedCodex = new AgentBinding("codex", true);
    if (sharedCodex.Require(Chat("first")) == sharedCodex.Require(Chat("second")))
        throw new TestFailureException("显式共享模式未隔离对话");
    var singleAgent = new AgentBinding("client", false);
    var processId = singleAgent.Require(new());
    if (processId != singleAgent.Require(new()) || processId == new AgentBinding("client", false).Require(new()))
        throw new TestFailureException("独立进程归属错误");
    MustReject(singleAgent, Chat("late"));
    var pinnedAgent = new AgentBinding("client", false);
    pinnedAgent.Require(Chat("first"));
    MustReject(pinnedAgent, Chat("second"));
    MustReject(pinnedAgent, new());
    var sharedAgent = new AgentBinding("client", true);
    MustReject(sharedAgent, new() { ["_meta"] = new JsonObject { ["sessionId"] = "connection" } });
    MustReject(sharedAgent, new());
    MustReject(sharedAgent, Chat(" "));
    var firstChat = sharedAgent.Require(Chat("first"));
    if (firstChat == sharedAgent.Require(Chat("second")) || firstChat != sharedAgent.Require(Chat("first")) ||
        firstChat != new AgentBinding("client", false).Require(Chat("first")) ||
        firstChat == new AgentBinding("other", true).Require(Chat("first")) ||
        firstChat.Contains("first"))
        throw new TestFailureException("共享对话隔离或恢复错误");
    MustReject(sharedAgent, new());
    MustReject(sharedAgent, new() { ["_meta"] = new JsonObject { ["sessionId"] = "first" } });
    MustReject(sharedAgent, new() { ["_meta"] = new JsonObject { ["threadId"] = 123 } });
}

// 连接在分配后、触及桌面之前中断。即使连续断开，也不能留下空作业或要求检查不存在的窗口。
Common.Testing = true;
const string owner = "offline";
for (int i = 0; i < 8; i++)
{
    using var router = new Router(1, () =>
    {
        if (Router.FrozenKeys() != null) throw new TestFailureException("分配中的临时作业进入恢复清单");
        Router.PauseAll();
        if (Router.FrozenKeys() != null) throw new TestFailureException("未完成回收就确认了冻结名单");
        return false;
    });
    try
    {
        router.Route(new() { ["op"] = "fixture", ["test"] = true, ["owner"] = owner }, false, 1);
        throw new TestFailureException("路由将旧连接替换成了当前连接");
    }
    catch (InvalidOperationException ex) when (ex.Message == L.Get("ConnectionChanged")) { }
    try
    {
        router.Route(new() { ["op"] = "fixture", ["test"] = true, ["owner"] = owner }, false, 0);
        throw new TestFailureException("断线启动未被拒绝");
    }
    catch (IOException ex) when (ex.Message == L.Get("Disconnected")) { }
    if (Layers.List().Count != 0 || !Layers.Tiles.IsEmpty || Router.FrozenKeys() != "") throw new TestFailureException("失败后仍然占用区域");
}
var empty = Layers.Allocate();
try
{
    if (Router.FrozenKeys() != null) throw new TestFailureException("任务和作业清单不同仍允许恢复");
    if (empty.Run(() => Thread.CurrentThread.GetApartmentState()) != ApartmentState.STA) throw new TestFailureException("区域线程缺少 STA 剪贴板支持");
    if (empty.ActiveProcesses != 0 || empty.Run(() => 17) != 17) throw new TestFailureException("空作业状态异常");
}
finally { Layers.Release(empty); }
Console.WriteLine("启动中断、同对话重试与空作业检查通过。");

var launchedWindow = Guid.NewGuid();
foreach (Guid? before in new Guid?[] { null, Guid.NewGuid(), launchedWindow })
    foreach (Guid? after in new Guid?[] { null, Guid.NewGuid(), launchedWindow })
        foreach (bool responds in new[] { false, true })
        {
            int probes = 0;
            var state = LayerLauncher.ProbeWindow(launchedWindow, () => probes == 0 ? before : after,
                () => { probes++; return responds; });
            string? expected = before == launchedWindow && after == launchedWindow ? responds ? "responsive" : "appeared" : null;
            if (state != expected || probes != (before == launchedWindow ? 1 : 0))
                throw new TestFailureException("窗口消失或实例已更换时仍然报告启动就绪");
        }
Console.WriteLine("启动窗口在响应前后消失、替换和原窗挂起检查通过。");

if (ToolCatalog.Validate("list_tasks", new() { ["owner"] = "other" }) == null ||
    ToolCatalog.Validate("force_end_task", new() { ["taskId"] = Guid.NewGuid().ToString("N") }) != null ||
    Router.CanEndTask("session:a", "session:a", false, true, false) || Router.CanEndTask("session:a", "session:a", false, false, true) ||
    Router.CanEndTask("session:a", "pipe:b", true, true, false) || Router.CanEndTask("session:a", "pipe:b", true, false, true) ||
    !Router.CanEndTask("session:a", "session:a", false, false, false) || !Router.CanEndTask("session:a", "pipe:b", true, false, false) ||
    Router.CanEndTask("session:a", "session:b", true, false, false) || Router.CanEndTask("session:a", "pipe:b", false, false, false) ||
    Router.CanEndTask("session:a", null, true, false, false)) throw new TestFailureException("强制结束范围错误");

if (LaunchTarget.HasProfileArgument("\"example --user-data-dir=test\"") ||
    LaunchTarget.HasProfileArgument("-- --user-data-dir=test") ||
    !LaunchTarget.HasProfileArgument("--user-\"data\"-dir=\"C:\\Test Profile\""))
    throw new TestFailureException("浏览器参数边界错误");
foreach (var arg in new[] { "--user-data-dir=", "--user-data-dir", "--user-data-dir=\" \"", "--user-data-dir=ok --user-data-dir=" })
{
    try { LaunchTarget.HasProfileArgument(arg); throw new TestFailureException("空资料目录"); }
    catch (ArgumentException) { }
}
using (var program = LaunchTarget.OpenValidated(Environment.ProcessPath!))
    if (program.Position != 0) throw new TestFailureException("程序格式检查后流位置错误");
using (var command = LaunchTarget.OpenValidated(Path.Combine(Environment.SystemDirectory, "cmd.exe"), out bool console))
using (var gui = LaunchTarget.OpenValidated(Path.Combine(Environment.SystemDirectory, "notepad.exe"), out bool graphicalConsole))
    if (!console || graphicalConsole || command.Position != 0 || gui.Position != 0)
        throw new TestFailureException("未按 PE 子系统区分控制台与图形程序");
{
    var refs = new DesktopReferences();
    var client = new WindowTarget(1, 23, 20, Rectangle.Empty, "console", Guid.NewGuid(), []);
    var hosted = client with { ConsoleHost = new(42, 10) };
    int Matches(WindowTarget window, int pid) =>
        refs.List([(window, new JsonObject())], 0, pid)["windows"]!.AsArray().Count;
    if (Matches(hosted, 23) != 1 || Matches(hosted, 42) != 1 || Matches(hosted, 43) != 0 ||
        Matches(client, 42) != 0 || Matches(client, 23) != 1)
        throw new TestFailureException("控制台宿主与客户进程的窗口筛选错误");
}
var launchTemp = Directory.CreateTempSubdirectory();
try
{
    string fake = Path.Combine(launchTemp.FullName, "invalid.exe");
    File.WriteAllText(fake, "text");
    string library = Path.Combine(launchTemp.FullName, "library.exe");
    File.Copy(typeof(object).Assembly.Location, library);
    foreach (var path in new[] { fake, library })
    {
        try { LaunchTarget.Validate(path); throw new TestFailureException("接受了无效程序"); }
        catch (ArgumentException) { }
    }
}
finally { launchTemp.Delete(true); }

// 只把本次启动的测试子进程放入独立作业，不连接正在运行的 MQ。
[System.Runtime.InteropServices.DllImport("kernel32.dll")]
static extern bool AssignProcessToJobObject(nint job, nint process);
static System.Diagnostics.Process StartEndSample() =>
    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
    {
        FileName = Environment.ProcessPath!, UseShellExecute = false, CreateNoWindow = true,
        Arguments = (Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "dotnet" ?
            $"\"{System.Reflection.Assembly.GetExecutingAssembly().Location}\" " : "") + "force-end-sample"
    })!;
var sampleLayer = Layers.Allocate();
try
{
    using var sample = StartEndSample();
    try
    {
        if (!AssignProcessToJobObject(sampleLayer.Job, sample.Handle)) throw new TestFailureException("测试进程未加入作业");
        sampleLayer.ProcessCreated = true;
        Layers.TerminateNow(sampleLayer);
        if (!sample.WaitForExit(3000) || sample.ExitCode != 0) throw new TestFailureException("测试进程未终止");
    }
    finally { if (!sample.HasExited) sample.Kill(); }
}
finally { Layers.Release(sampleLayer); }
try { Layers.TerminateNow(sampleLayer); throw new TestFailureException("已释放的任务仍可终止"); }
catch (InvalidOperationException e) when (e.Message == L.Get("CloseFailed")) { }
Console.WriteLine("强制结束范围、作业终止与已释放任务拒绝通过。");

// 在启动前的第一次连接检查卡住请求，模拟忙碌任务。始终返回 false，手动加入本测专用子进程。
foreach (bool manager in new[] { false, true })
{
    using var entered = new ManualResetEventSlim();
    using var unblock = new ManualResetEventSlim();
    using var original = new Router(1, () => { entered.Set(); unblock.Wait(10000); return false; });
    using var cleanup = new Router(1, () => true);
    var launch = Task.Run(() =>
    {
        try
        {
            original.Route(new() { ["op"] = "fixture", ["test"] = true, ["owner"] = "pipe:first" }, false, 0);
            throw new TestFailureException("已断线的启动未被拦截");
        }
        catch (IOException ex) when (ex.Message == L.Get("Disconnected")) { }
    });
    JsonArray ListTasks() => cleanup.Route(new() { ["op"] = "list_tasks", ["test"] = true, ["owner"] = "pipe:second" }, false, 0)["tasks"]!.AsArray();
    try
    {
        if (!entered.Wait(3000)) { launch.GetAwaiter().GetResult(); throw new TestFailureException("未进入启动检查"); }
        var id = (string)Layers.List().Single()!;
        JsonObject Force(int version = 0) => cleanup.Route(manager ? new() { ["op"] = "force_end_task", ["key"] = id, ["version"] = version } :
            new() { ["op"] = "force_end_task", ["test"] = true, ["owner"] = "pipe:second", ["taskId"] = id }, manager, 0);
        if (manager)
        {
            try
            {
                cleanup.Route(new() { ["op"] = "force_end_task", ["key"] = id }, true, 0);
                throw new TestFailureException("强制结束接受了缺失的确认版本");
            }
            catch (InvalidOperationException e) when (e.Message == L.Get("StaleApproval")) { }
            try
            {
                cleanup.Route(new() { ["op"] = "force_end_task", ["key"] = id, ["version"] = -1 }, true, 0);
                throw new TestFailureException("强制结束接受了失效的确认版本");
            }
            catch (InvalidOperationException e) when (e.Message == L.Get("StaleApproval")) { }
        }
        if (ListTasks().Count != 0) throw new TestFailureException("列出了其他连接的活跃任务");
        if (!manager)
        {
            try { Force(); throw new TestFailureException("错误结束了其他连接的活跃任务"); }
            catch (InvalidOperationException e) when (e.Message == L.Get("Unavailable")) { }
            original.Dispose();
            if ((string?)ListTasks().Single()?["taskId"] != id) throw new TestFailureException("未列出断线任务");
        }
        using var sample = StartEndSample();
        try
        {
            if (!AssignProcessToJobObject(Layers.Tiles[id].Job, sample.Handle)) throw new TestFailureException("测试进程未加入忙碌作业");
            if ((bool?)Force()["cleanupPending"] != true || !sample.WaitForExit(500) || sample.ExitCode != 0)
                throw new TestFailureException("强制结束未在忙碌操作退出前终止进程");
            // 首次强制结束撤销许可，任务版本从 0 变为 1。
            if ((bool?)Force(1)["cleanupPending"] != true) throw new TestFailureException("重复请求未复用回收任务");
        }
        finally { if (!sample.HasExited) sample.Kill(); }
    }
    finally { unblock.Set(); launch.GetAwaiter().GetResult(); }
    if (!SpinWait.SpinUntil(() => Layers.List().Count == 0 && ListTasks().Count == 0, 3000)) throw new TestFailureException("任务未回收");
}
Console.WriteLine("管理器强制结束忙碌任务、MCP 断线任务清理和跨连接隔离通过。");

// 宿主直接使用同一组参数规则。协议在路由前阻止无效请求，不访问桌面。
foreach (var (name, payload) in new[] {
    ("batch", """{"window":"w","steps":[{"action":"set_value","name":"a","value":"first"},{"action":"check_checked","name":"b"}]}"""),
    ("batch", """{"window":"w","steps":[{"action":"set_value","name":"password","value":"a"}]}"""),
    ("batch", """{"window":"w","steps":[{"action":"select","name":"a","window":"other"}]}"""),
    ("wait", """{"window":"w"}"""), ("wait", """{"window":"w","text":"t","state":"missing"}"""),
    ("force_end_task", """{}"""), ("force_end_task", """{"taskId":"13864"}"""),
    ("force_end_task", """{"taskId":"zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz"}"""),
    ("list_tasks", """{"key":"other"}"""),
    ("ask_user", """{"message":"  "}"""), ("element", """{"element":"e","action":"set_range"}"""),
    ("window", """{"window":"w","action":"set_bounds","y":2}"""), ("screenshot", """{"x":1}"""),
    ("inspect", """{"window":"w","maxDepth":21}"""), ("list_windows", """{"offset":-1}""") })
{
    var request = System.Text.Json.Nodes.JsonNode.Parse(payload)!.AsObject();
    string error = ToolCatalog.Validate(name, request) ?? throw new TestFailureException("未拦截 " + name);
    request["op"] = name;
    request["test"] = true;
    using var router = new Router(1, () => false);
    try { router.Route(request, false, 0); throw new TestFailureException("执行层未拦截 " + name); }
    catch (ArgumentException ex) when (ex.Message == error) { }
}

// 明确分别验证请求与实测值，任务栏移到左侧时不能分配超出工作区的格子。
foreach (var (name, expected) in new[] { ("single", 1), ("dual", 2), ("quad", 4) })
{
    var canvas = Canvas.For(name);
    var bounds = new Rectangle(0, 0, canvas.Width, canvas.Height);
    var work = bounds with { Height = canvas.Height - 40 };
    var slots = Layers.LayOutTiles(bounds, work);
    if (slots.Count != expected || slots.Any(r => !work.Contains(r))) throw new TestFailureException(name);
    if (expected > 1 && slots.Any(r => r.Size != new Size(1440, 900))) throw new TestFailureException(name);
}
var officeTile = new System.Drawing.Rectangle(1680, 120, 1440, 900);
if (Containment.ContentArea(officeTile, "OpusApp", 96) != new System.Drawing.Rectangle(1690, 130, 1420, 880) ||
    Containment.ContentArea(officeTile, "XLMAIN", 144) != new System.Drawing.Rectangle(1695, 135, 1410, 870) ||
    Containment.ContentArea(officeTile, "Test", 144) != officeTile)
    throw new TestFailureException("Office 外边框预留错误");
var reduced = Layers.LayOutTiles(new(0, 0, 3240, 2208), new(160, 0, 3080, 2208));
if (reduced.Count != 2 || reduced.Any(r => r.X < 160)) throw new TestFailureException("实测画布未重算");
Layers.BeginResize(1);
try { Layers.Allocate(); throw new TestFailureException("调整时分配了任务"); }
catch (InvalidOperationException e) when (e.Message == L.Get("DisplayChanged")) { }
Layers.SampleResize(1);
Layers.BeginResize(2);
foreach (Action old in new Action[] { () => Layers.BeginResize(1), () => Layers.SampleResize(1),
    () => Layers.FinishResize(1), () => Layers.FinishResize(2) })
{
    try { old(); throw new TestFailureException("迟到的画布请求或缺少首次测量时解除限制"); }
    catch (InvalidOperationException e) when (e.Message == L.Get("DisplayChanged")) { }
}
Layers.BeginResize(3, measureOnly: true);
Layers.SampleResize(3);
Layers.FinishResize(3);
if (Layers.Resizing) throw new TestFailureException("重测后仍然锁定画布");
try { Layers.BeginResize(4, measureOnly: true); throw new TestFailureException("错误接受空闲重测"); }
catch (InvalidOperationException e) when (e.Message == L.Get("DisplayChanged")) { }
try { SessionLink.Require(99); throw new TestFailureException("旧代次未被拦截"); }
catch (InvalidOperationException e) when (e.Message == L.Get("ConnectionChanged")) { }
if (SessionLink.Renew(7000, 2000, 3999) != 8000 || SessionLink.Renew(8300, 2100, 2200) != 8300)
    throw new TestFailureException("心跳排队时间被错误计入租期或迟到请求缩短租期");
foreach (var (expires, observed, now) in new[] { (3000, 2999, 3000), (3000, 2999, 3002),
    (7800, 3000, 5000), (9000, 4001, 4000), (5000, 0, 3000), (0, 3000, 3001) })
{
    try { SessionLink.Renew(expires, observed, now); throw new TestFailureException("过期或无效的心跳获准续期"); }
    catch (InvalidOperationException e) when (e.Message == L.Get("ConnectionChanged")) { }
}
Console.WriteLine("画布容量、任务栏裁剪、调整互斥、旧连接与迟到心跳检查通过。");

foreach (bool late in new[] { false, true })
foreach (bool moved in new[] { false, true })
{
    int down = 0, up = 0;
    try
    {
        WindowMessages.SendPair(() => { down++; if (late) throw new TimeoutException(); }, () => !moved, () => up++);
        if (late || moved) throw new TestFailureException("按下状态未知被当作成功");
    }
    catch (TimeoutException) when (late) { }
    catch (InvalidOperationException e) when (moved && e.Message == L.Get("MessageUnknown")) { }
    if (down != 1 || up != (moved ? 0 : 1)) throw new TestFailureException("迟答后重发按下、重复松开或复用句柄");
}
var a1 = new Layers.Waiter("a", false);
var human = new Layers.Waiter("h", false, Manual: true);
var background = new Layers.Waiter("b", false, Message: true);
if (Layers.Choose([a1, human], false, null, false) != human ||
    Layers.Choose([human, a1], true, null, false) != a1 ||
    Layers.Choose([a1, background], false, "other", false) != background ||
    Layers.Choose([a1, background], false, "other", true) != null ||
    Layers.Choose([background, a1], false, "a", true) != a1)
    throw new TestFailureException("输入优先级、菜单保护或捕获互斥异常");
if (!WindowMessages.Supports("scroll", "Chrome_WidgetWin_1", "Chrome_RenderWidgetHostHWND", true) ||
    WindowMessages.Supports("click", "Chrome_WidgetWin_1", "Chrome_RenderWidgetHostHWND", false) ||
    WindowMessages.Supports("scroll", "other", "Chrome_RenderWidgetHostHWND", true) ||
    WindowMessages.Supports("key", "Chrome_WidgetWin_0", "Chrome_RenderWidgetHostHWND", true))
    throw new TestFailureException("消息允许列表错误");
Console.WriteLine("人工有限优先、消息输入范围、捕获与公平性检查通过。");

// 只切换当前测试进程中的布局，不登录或操作实际桌面。
Layers.SetLayout(true);
if (!Layers.Exclusive || Layers.Capacity != 1) throw new TestFailureException("独占模式未生效");
var occupied = Layers.Allocate();
try
{
    try { Layers.SetLayout(false); throw new TestFailureException("任务占用期间切换了布局"); }
    catch (InvalidOperationException ex) when (ex.Message == L.Get("LayoutBusy")) { }
    if (!Layers.Exclusive) throw new TestFailureException("切换被拒绝后状态错误");
}
finally { Layers.Release(occupied); Layers.SetLayout(false); }
if (Layers.Exclusive || Layers.Capacity is < 1 or > 4) throw new TestFailureException("并行模式未恢复");
if (Takeover.ToPixel(new(1500, 960), new(1440, 900), new(0, 0)) != null ||
    Takeover.ToPixel(new(1500, 960), new(1440, 900), new(750, 480)) != new Point(720, 450) ||
    Takeover.ToPixel(new(900, 450), new(1440, 900), new(809.9, 449.9)) != new Point(1439, 899) ||
    Takeover.ToPixel(new(900, 450), new(1440, 900), new(810, 224)) != null)
    throw new TestFailureException("接管缩放坐标转换或边缘检测失败");

var tile = new Rectangle(120, 150, 1440, 900);
if (DesktopWindows.RegionOf(tile, new()) != tile ||
    DesktopWindows.RegionOf(tile, new() { ["x"] = 1439, ["y"] = 899, ["width"] = 1, ["height"] = 1 }) !=
        new Rectangle(1559, 1049, 1, 1)) throw new TestFailureException("区域坐标转换");
if (WindowAccess.RectangleJson(new Rectangle(5, 5, 10, 10), tile) != null ||
    WindowAccess.RectangleJson(Rectangle.Empty, tile) != null ||
    (int?)WindowAccess.RectangleJson(new Rectangle(118, 147, 21, 12), tile)?["width"] != 19)
    throw new TestFailureException("区域外控件应省略坐标，部分可见控件应裁剪坐标");
foreach (int x in new[] { -1, 1440, int.MaxValue })
{
    try { DesktopWindows.RegionOf(tile, new() { ["x"] = x, ["width"] = 1 }); throw new TestFailureException("越界裁剪未拦截"); }
    catch (ArgumentException) { }
}
foreach (var size in new[] { new Size(5, 9), new Size(1440, 900) })
{
    using var a = new Bitmap(size.Width, size.Height, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
    using var b = new Bitmap(size.Width, size.Height, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
    if (!ScreenSettle.EqualPixels(a, b) || !ScreenSettle.Fingerprint(a).SequenceEqual(ScreenSettle.Fingerprint(b)))
        throw new TestFailureException("相同画面误判");
    b.SetPixel(size.Width - 1, size.Height - 1, Color.FromArgb(0, 0, 1));
    if (ScreenSettle.EqualPixels(a, b) || ScreenSettle.Fingerprint(a).SequenceEqual(ScreenSettle.Fingerprint(b)))
        throw new TestFailureException("末像素变化未识别");
}
// 用内存图像模拟第三帧发生阻塞，不读取真实窗口。
var settled = ScreenSettle.Wait(_ => new Bitmap(4, 5), 3000, () => { });
if ((bool?)settled["stable"] != true || (int?)settled["samples"] != 3) throw new TestFailureException("三帧相同未识别");
int captured = 0;
var delayed = ScreenSettle.Wait(_ =>
{
    if (++captured == 3) Thread.Sleep(500);
    return new Bitmap(4, 5);
}, 500, () => { });
if ((bool?)delayed["stable"] != false || (long?)delayed["elapsedMs"] < 500) throw new TestFailureException("超时后错误报告画面稳定");
captured = 0;
try
{
    ScreenSettle.Wait(_ => { captured++; return new Bitmap(4, 5); }, 3000,
        () => { if (captured == 3) throw new OperationCanceledException(); });
    throw new TestFailureException("采样期间暂停仍确认画面稳定");
}
catch (OperationCanceledException) { }
using (var before = new Bitmap(3, 3))
{
    var unchanged = ScreenSettle.Wait(_ => new Bitmap(3, 3), 400, () => { }, ScreenSettle.Fingerprint(before), true);
    if ((string?)unchanged["state"] != "unchanged" || (bool?)unchanged["stable"] != false) throw new TestFailureException("未变化");
    var changed = ScreenSettle.Wait(_ =>
    {
        var frame = new Bitmap(3, 3);
        frame.SetPixel(2, 1, Color.Red);
        return frame;
    }, 1500, () => { }, ScreenSettle.Fingerprint(before), true);
    if ((string?)changed["state"] != "changed_stable" || (bool?)changed["stable"] != true) throw new TestFailureException("变化后稳定");
    foreach (var conflict in new Exception[] { new AreaConflictException(), new WorkspaceChangedException("binding") })
    {
        try { ScreenSettle.Wait(_ => throw conflict, 500, () => { }); throw new TestFailureException("越界或桌面冲突被忽略"); }
        catch (Exception error) when (ReferenceEquals(error, conflict)) { }
    }
    var failed = ScreenSettle.Wait(_ => throw new InvalidOperationException(), 1000, () => { });
    if ((string?)failed["state"] != "capture_failed" || failed["stable"] != null) throw new TestFailureException("采集异常");
}
if (Inspector.PageAction(100, 80, true, false, 3, 5) != "recheck" ||
    Inspector.PageAction(100, 100, true, true, 3, 5) != "boundary" ||
    Inspector.PageAction(50, 100, true, true, 3, 5) != "scroll" ||
    Inspector.PageAction(50, 100, true, true, 5, 5) != "limit" ||
    Inspector.PageAction(0, 0, false, true, 3, 5) != "boundary" ||
    Inspector.PageAction(54, 54, false, true, 3, 5) != "unchanged") throw new TestFailureException("滚动末页复查错误");
foreach (double? bad in new double?[] { null, -1, double.NaN, double.PositiveInfinity, 101 })
{
    try { Inspector.PageAction(bad, 50, false, false, 1, 4); throw new TestFailureException("无效位置未拦截"); }
    catch (InvalidOperationException) { }
}
var data = new JsonArray(new JsonObject { ["depth"] = 0, ["id"] = "e0" },
    new JsonObject { ["depth"] = 1, ["id"] = "e1", ["parent"] = "e0" });
for (int i = 2; i < 500; i++)
    data.Add(new JsonObject { ["depth"] = 2, ["id"] = "e" + i, ["parent"] = "e1", ["name"] = "Item " + i });
var tree = new JsonObject { ["elements"] = data, ["truncated"] = false, ["warnings"] = new JsonArray() };
int fullSize = tree.ToJsonString().Length;
var compact = DesktopWait.RunAsync(new() { ["name"] = "Item 499", ["matchesOnly"] = true },
    (_, _) => Task.FromResult(tree), default).GetAwaiter().GetResult();
if (compact["elements"]!.AsArray().Count != 3 || (int?)compact["omitted"] != 497 || (int?)compact["matchCount"] != 1 ||
    (string?)compact["matches"]?[0] != "e499" || compact.ToJsonString().Length >= fullSize / 10)
    throw new TestFailureException("精简等待未保留目标与祖先");
Console.WriteLine($"精简观察 {fullSize} → {compact.ToJsonString().Length} 字符，协议、裁剪、差异与稳定期限通过。");

DocumentTests.Run();
if ((bool?)DocumentExcerpt.Cells(1, 1, (_, _) => new string('甲', 499) + "😀")["truncated"] != true ||
    (bool?)DocumentExcerpt.Cells(1, 8, (_, _) => new string('b', 500))["truncated"] != false ||
    (bool?)DocumentExcerpt.Cells(12, 8, (_, _) => new string('c', 500))["truncated"] != true ||
    (bool?)DocumentExcerpt.Cells(13, 1, (_, _) => "")["truncated"] != true)
    throw new TestFailureException("表格摘录截断判定错误");

if (AccessibilityReader.Clip("甲😀乙", 2) != "甲" || AccessibilityReader.Clip("甲😀乙", 3) != "甲😀" ||
    AccessibilityReader.Clip(null, 5) != "" || AccessibilityReader.Clip("😀", 0) != "")
    throw new TestFailureException("文本截断产生孤立代理项");
if (Input.ParseKeys("ctrl+a ctrl+end").Count != 2) throw new TestFailureException("组合键解析");
try { Input.ParseKeys(string.Join(' ', Enumerable.Repeat("ctrl+a", 129))); throw new TestFailureException("未拦截过长按键序列"); }
catch (ArgumentException ex) when (ex.Message == L.Get("TooManyKeys")) { }
// 随本机布局挑选需要修饰键的标点。测试只做映射，不发送键盘输入。
foreach (char mark in "!@#$%^&*()_?<>:")
{
    short mapped = VkKeyScan(mark);
    if (mapped is >= 0 and < 256 or -1) continue;
    try { Input.ParseKeys("ctrl+" + mark); throw new TestFailureException($"按键 {mark} 被当成 0x{mapped & 255:X2}"); }
    catch (ArgumentException) { }
}
if (!Input.ParseKeys("shift+1 Ctrl+A")[1].SequenceEqual(new ushort[] { 0x11, 0x41 }))
    throw new TestFailureException("组合键大小写或修饰符错误");
if (Input.CheckBudget("甲e\u0301👋🏽👨‍👩‍👧‍👦\r\n", 15, 1000).Length != 5)
    throw new TestFailureException("组合字符计时错误");
try { Input.CheckBudget("0123456789", 100, 900); throw new TestFailureException("超出剩余输入预算"); }
catch (InvalidOperationException e) when (e.Message == L.Get("TypingBudget")) { }
if (Input.ImeBusy(0, 0, 0) || Input.ImeBusy(-1, 0, 0) || !Input.ImeBusy(6, 0, 0) ||
    !Input.ImeBusy(-2, 0, 0) || !Input.ImeBusy(0, 50, 2) || !Input.ImeBusy(0, 0, 1))
    throw new TestFailureException("输入法组合或候选状态判定错误");
var partial = new ActionJournal();
var scalars = new List<int>();
try
{
    Input.KeyGuard = () => { if (scalars.Count == 4) throw new InvalidOperationException(L.Get("ImeBusy")); };
    partial.Track("type", () =>
    {
        Input.TypeScalars("全e\u0301😀余", 1, Environment.TickCount64 + 2000, partial.Typed, r => scalars.Add(r.Value));
        throw new TestFailureException("候选出现后继续输入");
    });
}
catch (InvalidOperationException e) when (e.Message.Contains(L.Format("TypePartial", 4)) && e.Message.Contains(L.Get("ImeBusy"))) { }
finally { Input.KeyGuard = null; }
if (!scalars.SequenceEqual("全e\u0301😀".EnumerateRunes().Select(r => r.Value)) ||
    (int?)partial.Recent()[0]!["submitted"] != 4 || (string?)partial.Recent()[0]!["delivery"] != "pending" ||
    partial.Recent().ToJsonString().Contains("😀"))
    throw new TestFailureException("中断未保留正确的标量数");
try
{
    Input.KeyGuard = () => Thread.Sleep(220);
    Input.TypeScalars("全", 0, Environment.TickCount64 + 180, null, _ => throw new TestFailureException("超时后仍提交字符"));
    throw new TestFailureException("迟到的焦点核验未拦截");
}
catch (TimeoutException e) when (e.Message == L.Get("TypingBudget")) { }
finally { Input.KeyGuard = null; }
if (!Input.Paste([0x11], 'V') || !Input.Paste([0x10], 0x2D) || Input.Paste([0x10], 'V') ||
    Input.Paste([0x11], 0x2D) || Input.Paste([], 'V'))
    throw new TestFailureException("粘贴组合键识别错误");
var releaseOrder = new List<int>();
var inputFailure = new AreaConflictException();
var held = new ActionJournal();
try
{
    held.Track("key", () =>
    {
        Input.Hold(4, i =>
        {
            if (i == 3) throw inputFailure;
            held.Sending();
        }, () => throw new TestFailureException("按下中断后仍执行操作"), i =>
        {
            releaseOrder.Add(i);
            if (i != 1) throw new InvalidOperationException();
        });
        throw new TestFailureException("按下失败被忽略");
    });
}
catch (AreaConflictException e) when (ReferenceEquals(e, inputFailure) &&
    e.Data["inputRelease"] is AggregateException { InnerExceptions.Count: 2 } &&
    Input.FailureDetail(e) == e.Message + " " + L.Format("ReleaseFailed", 2) &&
    (string?)e.Data["delivery"] == "unknown" && e.Data["operationId"] != null) { }
if (!releaseOrder.SequenceEqual([2, 1, 0])) throw new TestFailureException("逆序释放失败或误发松开");
releaseOrder.Clear();
try
{
    Input.Hold(2, _ => { }, () => { }, i =>
    {
        releaseOrder.Add(i);
        throw new InvalidOperationException();
    });
    throw new TestFailureException("释放失败被忽略");
}
catch (InvalidOperationException e) when (e.InnerException is AggregateException { InnerExceptions.Count: 2 } &&
    Input.FailureDetail(e) == L.Format("ReleaseFailed", 2)) { }
if (!releaseOrder.SequenceEqual([1, 0])) throw new TestFailureException("首次释放失败后漏掉按键");
try
{
    Input.Hold(1, _ => { }, () =>
        Input.Hold(1, _ => { }, () => throw new TimeoutException(), _ => throw new InvalidOperationException("mouse")),
        _ => throw new InvalidOperationException("ctrl"));
    throw new TestFailureException("拖动超时被忽略");
}
catch (TimeoutException e) when (e.Data["inputRelease"] is AggregateException releases &&
    releases.InnerExceptions.Select(x => x.Message).SequenceEqual(["mouse", "ctrl"]) &&
    Input.FailureDetail(new InvalidOperationException("test", e)) == "test " + L.Format("ReleaseFailed", 2)) { }
// 释放前已持续占有剪贴板。读取版本时原持有窗口退出，不能让失效句柄冒充新的写入者。
bool exitedDuringRead = false;
if (!LayerClipboard.MayClearEnded(42, 20, () => { exitedDuringRead = true; return 21; }, () => exitedDuringRead ? 0 : 42) ||
    !LayerClipboard.MayClearEnded(42, 20, () => 20, () => 42) ||
    LayerClipboard.MayClearEnded(42, 20, () => 20, () => 43) ||
    LayerClipboard.MayClearEnded(42, 20, () => 21, () => 42) ||
    LayerClipboard.MayClearEnded(0, 20, () => 20, () => 0) ||
    LayerClipboard.MayClearEnded(42, 0, () => 0, () => 0))
    throw new TestFailureException("延迟剪贴板所有者交接不符合预期");
var clipboardLayer = Layers.Allocate();
try
{
    var write = Layers.Clipboard(clipboardLayer, "组合😀", () => { });
    var read = Layers.Clipboard(clipboardLayer, null, () => { });
    if ((string?)read["text"] != "组合😀" || (bool?)write["pending"] != true || (long?)read["version"] != 1 ||
        (string?)read["route"] != "memory" || Layers.InputStatus(clipboardLayer.Key) != (0L, 0))
        throw new TestFailureException("非活动任务读写错误");
    int checks = 0;
    try
    {
        clipboardLayer.Actions.Track("clipboard_write", () => Layers.Clipboard(clipboardLayer, "拒绝", () =>
        {
            if (++checks == 2) clipboardLayer.Actions.Interrupt();
        }));
        throw new TestFailureException("暂停后仍写入非活动剪贴板");
    }
    catch (InvalidOperationException e) when (e.Message == L.Get("TaskStopped") && (string?)e.Data["delivery"] == "not_submitted") { }
    var intact = Layers.Clipboard(clipboardLayer, null, () => { });
    if (checks != 2 || (long?)intact["version"] != 1 || (string?)intact["text"] != "组合😀")
        throw new TestFailureException("非活动剪贴板撤销后内容或版本变化");
    var source = new DataObject();
    source.SetData(DataFormats.UnicodeText, false, "中文");
    source.SetData(DataFormats.Html, false, "<p>测试</p>");
    source.SetData(DataFormats.Rtf, false, @"{\rtf1 text}");
    string[] paths = [@"C:\fixture.txt"];
    source.SetData(DataFormats.FileDrop, false, paths);
    using var image = new Bitmap(2, 3);
    source.SetData(DataFormats.Bitmap, false, image);
    var copy = LayerClipboard.Copy(source);
    paths[0] = @"C:\changed.txt";
    using var clone = copy.GetData(DataFormats.Bitmap, false) as Bitmap;
    if (clone == null || clone == image || clone.Size != image.Size || copy.GetFormats(false).Length != 5 ||
        copy.GetData(DataFormats.FileDrop, false) is not string[] { Length: 1 } copied || copied[0] != @"C:\fixture.txt" ||
        (string?)copy.GetData(DataFormats.UnicodeText) != "中文") throw new TestFailureException("格式副本不完整");
}
finally { Layers.Release(clipboardLayer); }
Console.WriteLine("组合键预算、键盘布局、Unicode 字符分组和非活动任务剪贴板通过。");

static MemoryStream Wire(string value) => new(System.Text.Encoding.UTF8.GetBytes(value));
foreach (int size in new[] { 1023, 1024, 1025, 2048, 3072, 4096 })
{
    // 实际匿名管道不关闭写端。整块结束于换行时必须立即返回，不能等下一条命令。
    using var input = new System.IO.Pipes.AnonymousPipeServerStream(System.IO.Pipes.PipeDirection.In);
    using var output = new System.IO.Pipes.AnonymousPipeClientStream(System.IO.Pipes.PipeDirection.Out, input.ClientSafePipeHandle);
    var line = new string('x', size - 2);
    var receive = new WorkerReply(input);
    using var deadline = new CancellationTokenSource(1500);
    var read = Task.Run(() => receive.Read(size, deadline.Token));
    output.Write(System.Text.Encoding.UTF8.GetBytes(line + "\r\n"));
    output.Flush();
    if (read.GetAwaiter().GetResult() != line) throw new TestFailureException("整块管道回执被阻塞");
}
var split = new string('x', 4095) + "😀甲";
if (new WorkerReply(Wire(split + "\n")).Read(split.Length, default) != split)
    throw new TestFailureException("跨块 UTF-8 字符错误");
try { new WorkerReply(new MemoryStream([0xE0, 0x80, 0x0A])).Read(4, default); throw new TestFailureException("无效 UTF-8 未拒绝"); }
catch (IOException) { }
Console.WriteLine("匿名管道 1023、1024、1025、2048、3072、4096 字节回执及跨块 UTF-8 通过。");
var boundaryLine = new string('A', 4095);
var lines = new WorkerReply(Wire(boundaryLine + "\r\n第二行\n尾部"));
if (lines.Read(4095, default) != boundaryLine || lines.Read(3, default) != "第二行")
    throw new TestFailureException("跨缓冲区的行边界处理错误");
try { lines.Read(20, default); throw new TestFailureException("管道尾部被当成完整应答"); }
catch (IOException) { }
foreach (var oversized in new[] { "12345\n", "12345\r\n", new string('A', 4097) })
{
    try { new WorkerReply(Wire(oversized)).Read(4, default); throw new TestFailureException("超长应答未拦截"); }
    catch (IOException) { }
}
// 在内存管道中模拟控件查找耗时、授权失败与异常响应，不访问桌面。
foreach (var (action, reply, error, permits) in new (bool, string, Type?, int)[] {
    (false, "{}", null, 0), (false, "ready\n{}", typeof(IOException), 0),
    (true, "{}", typeof(InvalidOperationException), 0), (true, "{\"error\":true}", typeof(InvalidOperationException), 0),
    (true, "", typeof(IOException), 0), (true, "ready\n", typeof(IOException), 1),
    (true, "ready\nready\n{}", typeof(IOException), 1),
    (true, "ready\n{\"error\":true}", typeof(InvalidOperationException), 1), (true, "ready\n{}", null, 1) })
{
    using var sent = new StringWriter();
    using var incoming = Wire(reply.EndsWith('}') ? reply + "\n" : reply);
    int checks = 0;
    try
    {
        AutomationWorker.Exchange(sent, incoming, "job", action, () => checks++, default);
        if (error != null) throw new TestFailureException("无效的控件响应被接受");
    }
    catch (Exception ex) when (ex.GetType() == error) { }
    if (sent.ToString().ReplaceLineEndings("\n") != (permits == 1 ? "job\napply\n" : "job\n") || checks != permits + 1)
        throw new TestFailureException("控件授权次数错误");
}
foreach (Exception? failure in new Exception?[] { new IOException(), new InvalidOperationException(), new TimeoutException(), null })
{
    using var sent = new StringWriter();
    using var incoming = Wire("ready\n{}\n");
    using var cancel = new CancellationTokenSource();
    try
    {
        AutomationWorker.Exchange(sent, incoming, "job", true, () =>
        {
            if (failure != null) throw failure;
            cancel.Cancel();
        }, cancel.Token);
        throw new TestFailureException("暂停、取消或过期后仍许可操作");
    }
    catch (Exception ex) when (ReferenceEquals(ex, failure) || failure == null && ex is OperationCanceledException) { }
    if (sent.ToString().TrimEnd() != "job") throw new TestFailureException("许可发出过晚");
}
using (var sent = new StringWriter())
using (var incoming = Wire("ready\n{}\n"))
{
    var journal = new ActionJournal();
    try
    {
        journal.Track("element", () => AutomationWorker.Exchange(sent, incoming, "job", true, () => { },
            default, journal, authorize: () => journal.Interrupt()));
        throw new TestFailureException("暂停后仍发出了控件许可");
    }
    catch (InvalidOperationException ex) when (ex.Message == L.Get("TaskStopped") && (string?)ex.Data["delivery"] == "not_submitted") { }
    if (sent.ToString().TrimEnd() != "job" || journal.Current != null)
        throw new TestFailureException("中断许可后未释放回执");
}
Console.WriteLine("控件提交前复查、断线、过期、取消及拒绝重复许可通过。");

var longName = new string('甲', 499) + "😀乙";
var longId = new string('x', 257);
foreach (var full in new[] { true, false })
{
    var node = new JsonObject { ["name"] = longName, ["automationId"] = longId, ["actions"] = new JsonArray("invoke") };
    AccessibilityReader.LimitIdentity(node, new()
    {
        ["name"] = full ? longName : longName[..499], ["automationId"] = full ? longId : longId[..256]
    });
    if ((bool?)node["nameExact"] != full || (bool?)node["automationIdExact"] != full ||
        (string?)node["name"] != longName[..499] || (string?)node["automationId"] != longId[..256] ||
        (bool?)node["identityTruncated"] != true || node["actions"]!.AsArray().Count != 0)
        throw new TestFailureException("长控件属性未按原文比对或仍允许写入");
}
Console.WriteLine("控件身份截断与原文匹配通过。");

var projection = new ObservationView();
var firstInstance = Guid.NewGuid();
JsonObject FixtureTree(string label) => new()
{
    ["truncated"] = false, ["warnings"] = new JsonArray(), ["elements"] = new JsonArray(
        new JsonObject { ["id"] = "e0", ["depth"] = 0, ["runtimeId"] = new JsonArray(1), ["name"] = "group" },
        new JsonObject { ["id"] = "e1", ["depth"] = 1, ["runtimeId"] = new JsonArray(2), ["parent"] = "e0",
            ["name"] = label, ["text"] = "sensitive", ["selectedText"] = "selection" },
        new JsonObject { ["id"] = "e2", ["depth"] = 1, ["runtimeId"] = new JsonArray(3), ["parent"] = "e0", ["name"] = "second" })
};
var outline = FixtureTree("second");
projection.Project(outline, new() { ["view"] = "outline" }, firstInstance, 10);
if (outline.ToJsonString().Contains("sensitive") || (int?)outline["elements"]![1]!["sameNameCount"] != 2)
    throw new TestFailureException("大纲未裁剪或同名控件未标记");
var delta = FixtureTree("renamed");
projection.Project(delta, new() { ["view"] = "changes" }, firstInstance, 10);
if (delta["elements"]!.AsArray().Count != 2 || (string?)delta["view"] != "changes") throw new TestFailureException("差异祖先丢失");
foreach (int groupId in new[] { 11, 11, 12 })
{
    var reset = FixtureTree("renamed");
    reset["truncated"] = true;
    projection.Project(reset, new() { ["view"] = "changes" }, firstInstance, groupId);
    if ((string?)reset["view"] != "full") throw new TestFailureException("缺失完整基线时返回了差异");
}
Console.WriteLine("同名项、大纲、变化祖先和截断重建通过。");
foreach (var title in new[] { "确认另存为", "Windows Security - Credentials", "Login", "Save changes?", "MQVirtualDesktop Sign in", "是否替换" })
    if (!SensitivePolicy.Decision(title)) throw new TestFailureException("漏掉敏感窗口 " + title);
if (SensitivePolicy.Decision("Editing a letter") || !SensitivePolicy.Password("WindowsForms10.EDIT.test", 0x20) ||
    !SensitivePolicy.Password("RichEdit20W", 0x20) || SensitivePolicy.Password("Button", 0x20) ||
    SensitivePolicy.Password("Edit", 0x08)) throw new TestFailureException("敏感样式判断错误");
Console.WriteLine("认证窗口、未保存与覆盖确认、密码样式及普通表单检查通过。");
{
    var fractional = new System.Windows.Rect(-1.25, 10.5, 3.75, 7.25);
    if (WindowAccess.ControlBounds(fractional) != new Rectangle(-1, 10, 3, 7) ||
        WindowAccess.ControlBounds(fractional, mask: true) != Rectangle.FromLTRB(-4, 8, 5, 20))
        throw new TestFailureException("控件位置变化或遮罩未覆盖边缘");
    foreach (var invalid in new System.Windows.Rect[] {
        System.Windows.Rect.Empty, new(0, 0, 0, 4), new(double.NaN, 1, 10, 20),
        new(1, 2, double.NaN, 3), new(1, 1, 3, double.PositiveInfinity),
        new(int.MinValue, 1, 1, 1), new(0, int.MaxValue - 2, 1, 1), new(-1, 0, int.MaxValue, 1) })
        if (!WindowAccess.ControlBounds(invalid, mask: true).IsEmpty)
            throw new TestFailureException("接受无效或溢出的密码遮罩");
    Console.WriteLine("控件小数坐标、遮罩外扩及非有限和溢出边界检查通过。");
}
using (var window = new Form())
{
    var handle = window.Handle;
    if (WindowAccess.PublicTitle(handle) != "" || WindowAccess.PublicTitle(0) != null)
        throw new TestFailureException("空标题与无效窗口未区分");
    window.Text = new string('字', 520) + " 确认付款";
    if (WindowAccess.PublicTitle(handle) != null) throw new TestFailureException("标题截断后漏掉确认提示");
    window.Text = new string('字', 508) + " Sign in";
    if (WindowAccess.PublicTitle(handle) != null) throw new TestFailureException("标题边界漏掉登录提示");
    window.Text = new string('字', 510) + "🌍";
    if (WindowAccess.PublicTitle(handle) != new string('字', 510)) throw new TestFailureException("标题截断拆开代理对");
    window.Text = new string('字', 511);
    if (WindowAccess.PublicTitle(handle) != window.Text) throw new TestFailureException("完整短标题被误拦截");
    if (!SensitivePolicy.Decision(new string('字', SensitivePolicy.MaxDecisionChars + 1)))
        throw new TestFailureException("超长确认正文未阻断");
}
Console.WriteLine("长标题尾部、跨边界提示、空标题和代理对截断检查通过。");
var basis = new Size(1920, 1080);
var firstArea = new Rectangle(0, 0, 1920, 1040);
List<Rectangle> previousTiles = [];
foreach (var (count, expected) in new (int, Size)[] { (1, basis), (2, new(3840, 1080)), (3, new(3840, 2160)), (4, new(3840, 2160)) })
{
    var target = Layers.TargetSize(basis, count);
    var screen = new Rectangle(Point.Empty, target);
    var work = new Rectangle(0, 0, target.Width, target.Height - 40);
    var areas = Layers.AdaptiveTiles(basis, firstArea, screen, work);
    if (target != expected || areas.Count != (count == 3 ? 4 : count) ||
        !areas.Take(previousTiles.Count).SequenceEqual(previousTiles) || areas.Any(a => !work.Contains(a)) ||
        areas.Any(a => areas.Count(b => a.IntersectsWith(b)) != 1) ||
        !Layers.MatchesScale(target, screen, work, 144, (screen, work, 144), 144) ||
        Layers.MatchesScale(target, screen, work, 144, (screen, work, 96), 144) ||
        Layers.MatchesScale(target, screen, work, 144, (screen, work, 144), 96) ||
        Layers.MatchesScale(target, screen, work, 144, null, 144))
        throw new TestFailureException("动态区域、DPI 或采样复核错误");
    previousTiles = areas;
}
if (Layers.TargetSize(basis, 0) != basis ||
    Layers.MatchesScale(new(3840, 2160), new(0, 0, 3840, 1080), firstArea, 96, (new(0, 0, 3840, 1080), firstArea, 96), 96) ||
    Layers.MatchesScale(new(3840, 1080), new(Point.Empty, basis), firstArea, 96, (new(Point.Empty, basis), firstArea, 96), 96) ||
    new DesktopOptions(Width: 1600, Height: 900).Initial() != new Canvas("auto", 1600, 900))
    throw new TestFailureException("不应接受部分扩容或系统拒绝");
foreach (var invalid in new Size[] { new(5120, 1440), new(4096, 2160), new(799, 600) })
{
    try { Layers.TargetSize(invalid, 4); throw new TestFailureException("未拒绝超出预算的分辨率"); }
    catch (InvalidOperationException ex) when (ex.Message == L.Get("ScaleFailed")) { }
}
Console.WriteLine("动态区域、旧坐标保留、采样变化、部分应用和预算校验通过。");
var optionsDir = Directory.CreateTempSubdirectory("mq-options-");
try
{
    var options = new DesktopOptions(false, false, 1600, 900, "en");
    options.Save(optionsDir.FullName);
    if (DesktopOptions.Read(optionsDir.FullName) != options) throw new TestFailureException("自定义选项没有保存");
    (options with { Rotation = true }).SaveChanges(options, optionsDir.FullName);
    var mergedOptions = (options with { Width = 1280, Height = 720 }).SaveChanges(options, optionsDir.FullName);
    if (mergedOptions != new DesktopOptions(false, true, 1280, 720, "en"))
        throw new TestFailureException("旧窗口覆盖了另一个窗口保存的模式");
    new DesktopOptions().Save(optionsDir.FullName);
    if (DesktopOptions.Read(optionsDir.FullName) != new DesktopOptions() || optionsDir.GetFiles().Length != 1)
        throw new TestFailureException("重新设置跟随主屏失败");
    File.WriteAllText(Path.Combine(optionsDir.FullName, "desktop-options.json"), "{");
    if (DesktopOptions.Read(optionsDir.FullName) != null) throw new TestFailureException("接受损坏的配置");
    string copy = Path.Combine(optionsDir.FullName, Guid.NewGuid().ToString("N") + ".exe");
    File.Copy(Path.Combine(AppContext.BaseDirectory, "MQVirtualDesktop.Host.exe"), copy);
    // 随机路径从未登记，显式启动仍应通过。创建进程前保持文件锁。
    using (AllowedApps.OpenForStart(copy, false, null))
    {
        try { using var writer = File.OpenWrite(copy); throw new TestFailureException("启动前文件可被改写"); }
        catch (IOException) { }
    }
    var registered = AllowedApps.Inspect(copy);
    try { using var denied = AllowedApps.VerifyAuto(registered); throw new TestFailureException("未勾选应用自启动"); }
    catch (InvalidOperationException e) when (e.Message == L.Get("AppChanged")) { }
    registered = registered with { Auto = true };
    using (AllowedApps.VerifyAuto(registered)) { }
    using (var modified = File.Open(copy, FileMode.Append)) modified.WriteByte(0);
    using (AllowedApps.OpenForStart(copy, false, registered.Hash)) { }
    try { using var changed = AllowedApps.VerifyAuto(registered); throw new TestFailureException("接受发生变化的文件"); }
    catch (InvalidOperationException e) when (e.Message == L.Get("AppChanged")) { }
}
finally { optionsDir.Delete(true); }
Console.WriteLine("设置写入、重置、损坏回退与白名单文件替换检查通过。");
// 使用当前进程的空作业和只读尺寸，模拟 RDP 拒绝扩容，不修改系统显示。
if (Layers.InputDesktopName() == "Default" && Layers.Display.Width is >= 800 and <= 4096 &&
    Layers.Display.Height is >= 600 and <= 4000)
{
    Common.State.Adaptive = true;
    Layers.SetLayout(false);
    var original = Layers.Allocate();
    try
    {
        var version = Layers.LayoutVersion;
        var ticket = Layers.BeginAdaptive(false);
        var offer = new JsonObject();
        Layers.OfferChange(offer);
        int revision = (int)offer["scaleRevision"]!;
        var repeated = new JsonObject();
        Layers.OfferChange(repeated);
        if (repeated.Count != 0 || !Layers.Resizing || version == Layers.LayoutVersion || ticket.IsCompleted)
            throw new TestFailureException("扩容请求重复发送或未锁定旧引用");
        try { Layers.Allocate(); throw new TestFailureException("扩容期间分配了新任务"); }
        catch (InvalidOperationException ex) when (ex.Message == L.Get("DisplayChanged")) { }
        Layers.CheckAdaptive(revision, false, false);
        if (Layers.CheckAdaptive(revision, true, false) || !Layers.Resizing || ticket.IsCompleted)
            throw new TestFailureException("未改变的屏幕被当成扩容成功");
        Layers.CheckAdaptive(revision, false, true);
        if (!Layers.CheckAdaptive(revision, true, true) || !ticket.IsCompletedSuccessfully || ticket.Result ||
            Layers.Resizing || Layers.Tiles[original.Key].Tile != original.Tile)
            throw new TestFailureException("回滚未保留原任务或错误放行新增任务");
        var missing = Layers.BeginAdaptive(false);
        var lostOffer = new JsonObject();
        Layers.OfferChange(lostOffer);
        long expired = Environment.TickCount64 + 12000;
        Layers.OfferChange(new(), false, expired);
        if (!missing.IsCompletedSuccessfully || missing.Result || !Layers.Resizing)
            throw new TestFailureException("宿主调整未结束时错误恢复输入");
        Layers.OfferChange(new(), true, expired + 300);
        if (!Layers.Resizing) throw new TestFailureException("单次测量解锁");
        Layers.OfferChange(new(), true, expired + 600);
        if (Layers.Resizing || Layers.Scaling || Layers.Tiles[original.Key].Tile != original.Tile)
            throw new TestFailureException("丢失回执未能恢复原任务");
        Console.WriteLine("空作业扩容封锁、拒绝、重新采样及恢复原布局通过。");
    }
    finally { Layers.Release(original); Common.State.Adaptive = false; Layers.SetLayout(false); }
}
int attempts = 0;
if (!LayerClipboard.OpenStable(3, () => 3, () => ++attempts == 3) ||
    LayerClipboard.OpenStable(3, () => 4, () => true))
    throw new TestFailureException("剪贴板短暂占用及来源变化");
var expectedChild = new LocalSession.Child(1, 4, 1000);
const long backgroundStyle = 0x08000080 | 0x100;
var visibleStyle = HostForm.ControlStyle(backgroundStyle, true);
if (visibleStyle != (0x40000 | 0x100) || HostForm.ControlStyle(visibleStyle, false) != backgroundStyle)
    throw new TestFailureException("手动控制窗口必须能激活、出现在任务栏并可还原离屏样式");
if (!LocalSession.Matches(expectedChild, expectedChild) || LocalSession.Matches(expectedChild, null) ||
    LocalSession.Matches(expectedChild, expectedChild with { Logon = 2000 }) ||
    LocalSession.Matches(expectedChild, expectedChild with { Id = 5 }) ||
    LocalSession.Matches(new(1, 1, 1000), new(1, 1, 1000)) ||
    LocalSession.Matches(new(1, 0, 1000), new(1, 0, 1000)))
    throw new TestFailureException("应急注销目标检查错误");
if (!VirtualWorkspace.PassiveShadow("SysShadow", 0x94000000, 0x800A8, false, false) ||
    VirtualWorkspace.PassiveShadow("Other", 0x94000000, 0x800A8, false, false) ||
    VirtualWorkspace.PassiveShadow("SysShadow", 0x94000000, 0x80088, false, false) ||
    VirtualWorkspace.PassiveShadow("SysShadow", 0x94000000, 0x800A8, true, false) ||
    VirtualWorkspace.PassiveShadow("SysShadow", 0x94000000, 0x800A8, false, true) ||
    VirtualWorkspace.PassiveShadow("SysShadow", 0x94C00000, 0x800A8, false, false))
    throw new TestFailureException("阴影窗口身份核对失败");
if (!VirtualWorkspace.EmptyShellFrame(12, 12, "ApplicationFrameWindow", 2, false, 0) ||
    VirtualWorkspace.EmptyShellFrame(12, 13, "ApplicationFrameWindow", 2, false, 0) ||
    VirtualWorkspace.EmptyShellFrame(12, 12, "ApplicationFrameWindow", 2, true, 0) ||
    VirtualWorkspace.EmptyShellFrame(12, 12, "ApplicationFrameWindow", 2, false, 1) ||
    VirtualWorkspace.EmptyShellFrame(12, 12, "ApplicationFrameWindow", 0, false, 0) ||
    VirtualWorkspace.EmptyShellFrame(12, 12, "Other", 2, false, 0))
    throw new TestFailureException("隐藏外壳识别错误");
if (new AllowedApps.Item("app.exe", "test").Auto || !SessionLog.IsWatched("dingTalk"))
    throw new TestFailureException("应用默认策略错误");
Console.WriteLine("注销目标、隐藏外壳与应用默认策略检查通过。");
if (!SessionShutdown.ShellPath("explorer", @"C:\Windows\explorer.exe", @"C:\Windows") ||
    !SessionShutdown.ShellPath("ShellExperienceHost", @"C:\Windows\SystemApps\ShellExperienceHost_cw5n1h2txyewy\ShellExperienceHost.exe", @"C:\Windows") ||
    SessionShutdown.ShellPath("ShellExperienceHost", @"C:\Windows\SystemApps\Other\ShellExperienceHost.exe", @"C:\Windows") ||
    SessionShutdown.ShellPath("explorer", @"C:\Windows\Temp\explorer.exe", @"C:\Windows") ||
    SessionShutdown.ShellPath("SearchApp", @"C:\Windows\SystemApps-copy\SearchApp.exe", @"C:\Windows") ||
    SessionShutdown.ShellPath("ctfmon", @"C:\Windows\System32\..\Temp\ctfmon.exe", @"C:\Windows"))
    throw new TestFailureException("系统窗口路径检查错误");
if (SessionShutdown.MayReopen(true, true) || SessionShutdown.MayReopen(false, false) ||
    SessionShutdown.MayReopen(true, false) || !SessionShutdown.MayReopen(false, true))
    throw new TestFailureException("注销结果未知时错误解除限制");
long sinceHelp = 1;
var assistance = new Assistance(() => sinceHelp);
string firstHelp = assistance.Ask("一", 1000);
assistance.Require(firstHelp);
assistance.Take();
if (assistance.State != "taking") throw new TestFailureException("接管未反映求助状态");
assistance.Release();
if (assistance.State != "pending") throw new TestFailureException("断管后应继续等待");
sinceHelp += 1000;
if (assistance.State != "timed_out" || assistance.Message != null) throw new TestFailureException("求助超时未清除");
assistance.Ask("二", 1000);
try { assistance.Require(firstHelp); throw new TestFailureException("未拒绝旧求助"); }
catch (InvalidOperationException e) when (e.Message == L.Get("OldRequest")) { }
assistance.Reject();
if (assistance.State != "rejected" || assistance.Message != null) throw new TestFailureException("拒绝后仍保留正文");
assistance.Ask("三", 1000);
assistance.End();
if (assistance.State != "ended" || assistance.ActiveId != null) throw new TestFailureException("任务结束未撤回求助");
Console.WriteLine("求助编号、接管中断、超时、拒绝与任务结束通过。");
var member = new CloseReview.Member(12, 98765, "form");
var top = new CloseReview.Top(42, member.Pid, Guid.NewGuid(), 0, Guid.Empty);
var shown = new CloseReview.Snapshot([member], [top]);
if (!shown.Matches(new([member], [top])) || shown.Matches(new([member with { Started = 98766 }], [top])) ||
    shown.Matches(new([member], [top with { Instance = Guid.NewGuid() }])) ||
    shown.Matches(new([member], [top with { Owner = 100 }])) || shown.Matches(new([member], [top, top with { Handle = 99 }])))
    throw new TestFailureException("进程复用或窗口变化后仍接受原确认");
Console.WriteLine("结束任务前核实进程启动时间、窗口实例及所有者通过。");
if (Takeover.Chord(System.Windows.Input.Key.A, System.Windows.Input.ModifierKeys.Control) != "ctrl+a" ||
    Takeover.Chord(System.Windows.Input.Key.Tab, System.Windows.Input.ModifierKeys.Alt) != null ||
    Takeover.Chord(System.Windows.Input.Key.Tab, System.Windows.Input.ModifierKeys.Shift) != "shift+tab")
    throw new TestFailureException("接管组合键错误");
foreach (string state in new[] { "not_submitted", "unknown", "pending" })
{
    var stopped = new ActionJournal();
    try
    {
        stopped.Track("type", () =>
        {
            if (state != "not_submitted") stopped.Sending();
            if (state == "pending") stopped.Typed(2);
            var snapshot = stopped.Interrupt();
            if ((string?)snapshot?["delivery"] != state || state == "pending" && (int?)snapshot["submitted"] != 2)
                throw new TestFailureException("暂停瞬间的回执不准确");
            stopped.Sending();
            throw new TestFailureException("已撤销的动作再次取得提交许可");
        });
    }
    catch (InvalidOperationException e) when (e.Message == L.Get("TaskStopped") && (string?)e.Data["delivery"] == state) { }
    if (stopped.Current != null) throw new TestFailureException("暂停后动作仍在途");
}
var actions = new ActionJournal();
foreach (var phase in new[] { "not_submitted", "unknown", "pending", "verified" })
{
    try
    {
        var result = actions.Track("element", () =>
        {
            if (phase == "not_submitted") throw new OperationCanceledException();
            actions.Sending();
            if (phase == "unknown") throw new IOException();
            actions.Acknowledged();
            return new() { ["verified"] = phase == "verified", ["text"] = "must-not-retain" };
        });
        if ((string?)result["delivery"] != phase) throw new TestFailureException(phase);
    }
    catch (OperationCanceledException e) when (phase == "not_submitted" && (string?)e.Data["delivery"] == phase) { }
    catch (IOException e) when (phase == "unknown" && (string?)e.Data["delivery"] == phase) { }
}
var actionWindow = Guid.NewGuid();
int ScrollId(string direction, string? amount = null) => ActionJournal.Signature(actionWindow, [1, 2], new()
    { ["action"] = "scroll", ["direction"] = direction, ["amount"] = amount });
int ValueId(string value) => ActionJournal.Signature(actionWindow, [1, 2], new()
    { ["action"] = "set_value", ["value"] = value });
actions.Effect(ScrollId("down"), true);
actions.Effect(ScrollId("down", "small"), true);
actions.CheckEffect(ScrollId("up"));
actions.CheckEffect(ScrollId("down", "large"));
if (ValueId("one") == ValueId("two")) throw new TestFailureException("目标值改变仍按同一动作处理");
try { actions.CheckEffect(ScrollId("down")); throw new TestFailureException("连续无效操作未拦截"); }
catch (InvalidOperationException ex) when (ex.Message == L.Get("NoEffect")) { }
var lost = actions.FinishBatch(2, 1, 1, "interrupted", new JsonArray(new JsonObject { ["step"] = 2,
    ["delivery"] = "unknown", ["operationId"] = Guid.NewGuid().ToString("N"), ["text"] = "must-not-retain" }));
lost["verified"] = 2;
if (actions.LastBatch is not { } summary || summary.ToJsonString().Contains("must-not-retain") ||
    (int?)summary["verified"] != 1 || (int?)summary["unknown"] != 1 || (int?)summary["abortedAt"] != 2)
    throw new TestFailureException("批次回执未隔离");
actions.BeginBatch();
if (actions.LastBatch != null) throw new TestFailureException("串用了上一批回执");
var receipts = actions.Recent();
if (receipts.Count != 4 || receipts.ToJsonString().Contains("must-not-retain") ||
    receipts.Select(r => (string?)r?["operationId"]).Distinct().Count() != 4) throw new TestFailureException("操作回执错误");
Console.WriteLine("四种送达状态、重复无效果保护与回执脱敏通过。");
var mockTarget = new WindowTarget(0, 0, 0, Rectangle.Empty, "test", Guid.Empty, []);
using (var reader = new ReadWorker())
{
    for (int i = 0; i < 30; i++)
    {
        var r = reader.Read(mockTarget, new(), () => { });
        if ((bool?)r["test"] != true || (bool?)r["worker"]!["reused"] != (i > 0) || reader.Starts != 1)
            throw new TestFailureException("只读工作进程没有复用");
    }
    // 等待前已取消的请求不应触碰目标，也不能回收仍可复用的读取进程。
    try
    {
        reader.Read(mockTarget, new(), () => throw new TestFailureException("已取消仍复查目标"),
            new CancellationToken(canceled: true));
        throw new TestFailureException("忽略已取消的读取请求");
    }
    catch (OperationCanceledException) { }
    foreach (int pad in new[] { 1022, 2046, 4094 })
    {
        var response = reader.Read(mockTarget, new() { ["pad"] = pad, ["sample"] = new string('甲', 900) + "👋" }, () => { });
        if ((bool?)response["test"] != true || reader.Starts != 1) throw new TestFailureException("等长管道应答异常");
    }
    try { reader.Read(mockTarget, new() { ["late"] = true }, () => { }); throw new TestFailureException("乱序回复未被拒绝"); }
    catch (InvalidOperationException e) when (e.Message == L.Get("ControlUnavailable")) { }
    using var limit = new CancellationTokenSource(500);
    try { reader.Read(mockTarget, new() { ["block"] = true }, () => { }, limit.Token); throw new TestFailureException("卡死未回收"); }
    catch (OperationCanceledException) when (limit.IsCancellationRequested) { }
    reader.Read(mockTarget, new(), () => { });
    reader.Reset();
    reader.Read(mockTarget, new(), () => { });
    if (reader.Starts != 4) throw new TestFailureException("失败或重置时未换工作进程");
    try { reader.Read(mockTarget, new() { ["damage"] = true }, () => { }); throw new TestFailureException("损坏回复被接受"); }
    catch (System.Text.Json.JsonException) { }
    for (int i = 0; i < 201; i++)
    {
        var sample = reader.Read(mockTarget, new(), () => { });
        if ((bool?)sample["worker"]!["reused"] != (i is > 0 and < 200)) throw new TestFailureException("进程复用期错误");
    }
    if (reader.Starts != 6) throw new TestFailureException("损坏报告或请求数到期时未换进程");
    Console.WriteLine("连续 30 次只启动一个读取进程，200 次到期，损坏、乱序、取消与重置回收通过。");
}
int targetChecks = 0;
var mockElement = new ElementTarget("e0", "提交", "submit", "Button", 0, [1], [], ["invoke"]);
var confirmation = AutomationWorker.Execute(mockTarget, new(), mockElement, () => targetChecks++, layer: null);
if ((bool?)confirmation["test"] != true || targetChecks < 3) throw new TestFailureException("工作进程未在提交前后复核目标");
using (var cancel = new CancellationTokenSource(600))
{
    var watch = System.Diagnostics.Stopwatch.StartNew();
    try
    {
        AutomationWorker.Execute(mockTarget, new() { ["block"] = true }, null, () => { }, layer: null, cancel: cancel.Token);
        throw new TestFailureException("未中止阻塞的工作进程");
    }
    catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
    if (watch.ElapsedMilliseconds > 3000) throw new TestFailureException($"取消后阻塞了 {watch.ElapsedMilliseconds} 毫秒");
    Console.WriteLine($"工作进程管道中断回收通过，共 {watch.ElapsedMilliseconds} 毫秒。");
}

// 一条未登记的桌面编号不能触发外壳操作。空作业仍可退出，后续新分配保持关闭。
var retained = Layers.Allocate();
retained.DesktopId = Guid.NewGuid();
Layers.Release(retained);
if (Layers.List().Count != 0 || !Layers.Tiles.IsEmpty || VirtualWorkspace.PendingCount != 1)
    throw new TestFailureException("空作业与未核实桌面未分开处理");
using (var manager = new Router(1, () => true))
{
    var result = manager.Route(new() { ["op"] = "review_desktops" }, true, 0);
    if ((int?)result["pendingDesktops"] != 1) throw new TestFailureException("未登记桌面被自动移除");
}
foreach (Action attempt in new Action[] { () => Layers.Allocate(), () => Layers.BeginResize(5), () => Layers.SetLayout(true) })
{
    try { attempt(); throw new TestFailureException("未知桌面状态下允许重新分配"); }
    catch (InvalidOperationException e) when (e.Message == L.Get("PendingDesktops")) { }
}
Layers.BeginEnd();
Layers.CancelEnd();
Console.WriteLine("空作业退出、保留未知桌面及分配拦截通过。");

[System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
static extern short VkKeyScan(char ch);

// 断言失败必须与被测接口的预期异常分开，否则异常分支可能吞掉失败。
sealed class TestFailureException(string message) : Exception(message);
