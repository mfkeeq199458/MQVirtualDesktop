using MQVirtualDesktop;
using Microsoft.Win32;
using Item = MQVirtualDesktop.StartupSelection.Item;
using System.Diagnostics;
using System.Globalization;

// 子进程只能在父用例已创建的随机测试键内写入。直接退出，不执行任何正常回收代码。
if (args is ["--crash", var home, var token, var point] && Guid.TryParseExact(token, "N", out _) &&
    point is "1" or "2" && Directory.Exists(home) && Path.GetFileName(home) == "startup-" + token)
{
    var testKey = @"Software\MQVirtualDesktop.Test-" + token;
    using var existing = Registry.CurrentUser.OpenSubKey(testKey);
    if (existing is not { ValueCount: 0, SubKeyCount: 0 }) return 2;
    new AgentStartup(testKey, testKey, home, index =>
    {
        if (index == int.Parse(point, CultureInfo.InvariantCulture)) Environment.Exit(100 + index);
    }).Register();
    return 3;
}

if (args.Length is < 1 or > 2 || (args.Length == 2 && args[1] != "--registry-fixture") || !Directory.Exists(args[0])) return 2;
var root = Directory.CreateDirectory(Path.Combine(args[0], "startup-" + Guid.NewGuid().ToString("N"))).FullName;
// 只在本轮目录验证状态发布，查询空目录不能创建用户资料。
var stateDir = Path.Combine(root, "state");
var state = new HostState(stateDir);
Check(AgentStartup.Mode(["host"], false) == AgentStartup.StartupMode.Skip &&
    AgentStartup.Mode(["host", "--targeted-once"], false) == AgentStartup.StartupMode.Skip &&
    AgentStartup.Mode(["host", "--skip-startup"], false) == AgentStartup.StartupMode.Skip &&
    AgentStartup.Mode(["host", "--windows-startup"], false) == AgentStartup.StartupMode.Windows &&
    AgentStartup.Mode(["host", "--select-startup"], false) == AgentStartup.StartupMode.Select &&
    AgentStartup.Mode(["host", "--skip-startup", "--select-startup"], false) == null &&
    AgentStartup.Mode(["test-host", "--windows-startup"], true) == null &&
    AgentStartup.Mode(["test-host", "--select-startup"], true) == null);
using var self = Process.GetCurrentProcess();
Check(!AgentStartup.MarkChildSession(0) && !AgentStartup.MarkChildSession(uint.MaxValue) &&
    !AgentStartup.MarkChildSession((uint)self.SessionId));
Check(state.Read() == null && !Directory.Exists(stateDir));
state.Write("begin", null, 1, 1);
Check((bool?)state.Read()?["startExclusive"] == false);
state.StartExclusive = true;
using (var snapshot = new FileStream(state.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
using (var stop = new CancellationTokenSource())
using (var ready = new CountdownEvent(3))
{
    int reads = 0;
    var readers = Enumerable.Range(0, 3).Select(_ => Task.Run(() =>
    {
        ready.Signal();
        do
        {
            var data = state.Read();
            Check((int?)data?["pid"] == Environment.ProcessId && (int?)data["width"] == (int?)data["height"]);
            Interlocked.Increment(ref reads);
        } while (!stop.IsCancellationRequested);
    })).ToArray();
    try
    {
        Check(ready.Wait(TimeSpan.FromSeconds(10)));
        for (int i = 0; i < 128; ++i) state.Write("updated", null, i, i);
    }
    finally { stop.Cancel(); Task.WaitAll(readers); }
    Check((string?)System.Text.Json.Nodes.JsonNode.Parse(snapshot)?["state"] == "begin");
    Check((int?)state.Read()?["width"] == 127 && reads >= 3 && (bool?)state.Read()?["startExclusive"] == true);
    Console.WriteLine($"State snapshots, 128 replacements and {reads} concurrent reads OK");
}
using (File.Open(state.FilePath, FileMode.Open, FileAccess.Read, FileShare.None))
{
    try { state.Write("blocked", null, 0, 0); throw new UnreachableException("Exclusive lock ignored"); }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
}
Check((int?)state.Read()?["width"] == 127 && Directory.GetFiles(stateDir).Length == 1);
// A quick Windows sign-out can destroy the agent before the next heartbeat.
state.Lifetime = new() { ["origin"] = "Mcp", ["desktop"] = "running", ["reason"] = "in_use",
    ["power"] = "active", ["recovering"] = "lock", ["remainingUsers"] = 2, ["managerOpen"] = true, ["next"] = "stale" };
Check(state.ObserveAttempt(1) && !state.ObserveAttempt(0) && state.ShutdownAttempt == 1);
state.Write("signing-out", null, 1, 1);
Check((string?)state.Read()?["usage"]?["desktop"] == "signing_out");
state.Write("unknown", null, 1, 1);
Check((string?)state.Read()?["usage"]?["desktop"] == "unknown");
state.BoundChild = -1;
state.Write("ended", null, 1, 1);
var final = state.Read()!;
Check((int?)final["shutdownAttempt"] == 1 && (string?)final["usage"]?["desktop"] == "ended" &&
    (string?)final["usage"]?["origin"] == "Mcp" && (string?)final["usage"]?["reason"] == "session_ended" &&
    (string?)final["usage"]?["power"] == "idle" && final["usage"]?["recovering"] == null &&
    (int?)final["usage"]?["remainingUsers"] == 0 && (bool?)final["usage"]?["managerOpen"] == false && final["usage"]?["next"] == null);
Console.WriteLine("Fast sign-out: receipt, late heartbeat, unknown and confirmed end OK");
var later = new HostState(stateDir);
later.Write("next", null, 2, 2);
try { state.Write("ended", null, 1, 1); throw new UnreachableException("Stale launch overwrote newer state"); }
catch (IOException) { }
Check((string?)later.Read()?["launchId"] == later.LaunchId);
File.WriteAllText(state.FilePath, "{");
Check(state.Read() == null);
File.WriteAllText(state.FilePath, """{"pid":1,"pid":2}""");
Check(state.Read() == null);
File.WriteAllText(state.FilePath, "{\"detail\":\"" + new string('a', 1048576) + "\"}");
Check(state.Read() == null);
File.Delete(state.FilePath);
Directory.Delete(stateDir);

string links = Directory.CreateDirectory(Path.Combine(root, "links")).FullName;
string file = Path.Combine(links, "fixture.lnk");
var run = new MemoryEntries();
var original = new Item("test", RegistryValueKind.ExpandString, "%TEMP%\\fixture", null);
var untouched = new Item("ignore", RegistryValueKind.String, "fixture", null);
run.Items.AddRange([original, untouched]);
File.WriteAllText(file, "fixture");
var selection = new StartupSelection(run, links, root);
var oversized = new Item("large", RegistryValueKind.String, new string('x', 4 * 1024 * 1024), null);
run.Items.Add(oversized);
try { selection.Hold([original, oversized]); throw new UnreachableException("Unrestorable journal accepted"); }
catch (InvalidDataException) { Check(!selection.Pending && run.Items[0] == original && run.Items[2] == oversized); }
run.Items.Remove(oversized);
Item[] picked = selection.Entries().Where(x => x.Name != "ignore").ToArray();
selection.Hold(picked);
Check(selection.Pending && !File.Exists(file) && run.Items[0].Value == "" && run.Items[1] == untouched);
var recovered = new StartupSelection(run, links, root);
Check(recovered.Restore() && !selection.Pending && File.ReadAllText(file) == "fixture" && run.Items[0] == original);
selection.Hold(picked);
run.Items[0] = original with { Value = "user" };
File.WriteAllText(file, "user");
Check(!selection.Restore() && File.ReadAllText(file) == "user" && run.Items[0].Value == "user" && selection.Pending);
run.Items[0] = original with { Value = "" };
File.Move(file, file + ".user");
var held = Path.Combine(root, "fixture.lnk.held");
File.WriteAllText(held, "changed");
Check(!selection.Restore() && !File.Exists(file) && selection.Pending);
File.WriteAllText(held, "fixture");
Check(selection.Restore() && !selection.Pending && run.Items[0].Value == "");
Check(!Directory.EnumerateFiles(root, "startup.pending.*.tmp").Any());
try { selection.Hold(picked); throw new UnreachableException("Changed selection accepted"); }
catch (InvalidOperationException) { Check(!selection.Pending); }
// 列表核对完成后，另一程序先于本次暂存清空第二项。只回滚第一项。
run.Items[0] = original;
run.BeforeReplace = name =>
{
    if (name == untouched.Name) run.Items[1] = untouched with { Value = "" };
};
try { selection.Hold([original, untouched]); throw new UnreachableException("Concurrent modification accepted"); }
catch (InvalidOperationException) { Check(!selection.Pending && run.Items[0] == original && run.Items[1].Value == ""); }
run.BeforeReplace = null;
run.Items[1] = untouched;
selection.Hold(picked);
using (File.Open(held, FileMode.Open, FileAccess.Read, FileShare.None))
{
    Check(!selection.Restore() && selection.Pending && run.Items[0] == original);
}
run.Items[0] = original with { Value = "" };
Check(recovered.Restore() && !selection.Pending && run.Items[0].Value == "" && File.ReadAllText(file) == "fixture");
// 暂存文件丢失时验证原位置的内容。只留下同名外部文件不能当作恢复成功。
var shortcut = picked.Single(x => x.Hash != null);
selection.Hold([shortcut]);
File.Delete(held);
File.WriteAllText(file, "external");
bool leftConflict = !recovered.Restore() && recovered.Pending && File.ReadAllText(file) == "external";
File.WriteAllText(file, "fixture");
Check(recovered.Restore() && !selection.Pending);
// 没有快照但存在暂存文件时，不得报告恢复成功、创建新批次或移动未知文件。
File.WriteAllText(held, "unknown");
bool orphan = selection.Pending && !selection.Restore();
bool rejected = false;
try { selection.Hold([untouched]); }
catch (InvalidOperationException) { rejected = true; }
if (!rejected) selection.Restore();
Check(File.ReadAllText(held) == "unknown" && File.ReadAllText(file) == "fixture");
File.Delete(held);
Check(!selection.Pending && run.Items[1] == untouched);
if (!leftConflict || !orphan || !rejected)
    throw new UnreachableException($"恢复保护未生效，同名冲突 {leftConflict}，无快照暂存 {orphan}，拒绝再次暂存 {rejected}");
Console.WriteLine("Startup selection, recovery, conflicts, missing journal, DPAPI and shortcut hashes OK");
SchedulerTrial.Check(root);
if (args.Length == 2) CheckRegistry(root, links, file);
// 成功后只删除本轮生成的伪快捷方式。意外文件会让空目录删除失败，保留现场。
foreach (var suffix in new[] { "", ".user", ".conflict" }) File.Delete(file + suffix);
Directory.Delete(links);
Directory.Delete(root);
return 0;

// 仅显式授权后使用随机测试子键。不得接受真实 Run 路径参数。
static void CheckRegistry(string root, string links, string file)
{
    // 只建一个随机测试子键，避免留下空的产品测试目录。
    const string parent = "Software";
    string token = Path.GetFileName(root)["startup-".Length..];
    string id = "MQVirtualDesktop.Test-" + token, key = parent + "\\" + id;
    using var tests = Registry.CurrentUser.OpenSubKey(parent, writable: true) ?? throw new InvalidOperationException(parent);
    Check(tests.OpenSubKey(id) == null);
    try
    {
        using var registry = tests.CreateSubKey(id);
        using (var readOnly = tests.OpenSubKey(id)!)
            Check(!AgentStartup.EnsureMarkers(readOnly) && !AgentStartup.EnsureMarkers(readOnly, true) && registry.SubKeyCount == 0);
        Check(AgentStartup.EnsureMarkers(registry) && AgentStartup.EnsureMarkers(registry) && registry.SubKeyCount == 2);
        using (var readOnly = tests.OpenSubKey(id)!) Check(AgentStartup.EnsureMarkers(readOnly, true));
        string[] markers = ["StartupHasBeenRun", "RunStuffHasBeenRun"];
        foreach (string marker in markers)
        {
            using (var sub = registry.OpenSubKey(marker)) Check(sub is { SubKeyCount: 0, ValueCount: 0 });
            // 模拟会话初始化重置其一。只读复查不得补写，重新应用不得改动另一个键的内容。
            string other = markers.Single(m => m != marker);
            using var remaining = registry.OpenSubKey(other, true)!;
            remaining.SetValue("fixture", "preserve");
            registry.DeleteSubKey(marker);
            Check(!AgentStartup.EnsureMarkers(registry, true) && registry.SubKeyCount == 1);
            Check(AgentStartup.EnsureMarkers(registry) && AgentStartup.EnsureMarkers(registry, true) &&
                registry.SubKeyCount == 2 && (string?)remaining.GetValue("fixture") == "preserve");
            remaining.DeleteValue("fixture");
        }
        foreach (string marker in markers) registry.DeleteSubKey(marker);
        Console.WriteLine("Session-only startup markers, denied writes and idempotent application OK");
        // 临时登录值只写入同一个随机测试子键，不触及真实 Environment 或 Run。
        var agent = new AgentStartup(key, key, root);
        try { agent.Register(observeEntry: true); throw new UnreachableException("Observed a non-test launch"); }
        catch (InvalidOperationException) { Check(!agent.Pending && registry.ValueCount == 0); }
        Common.Testing = true;
        try
        {
            agent.Register(observeEntry: true);
            var script = (string)registry.GetValue(Common.LogonScriptValue)!;
            var runEntry = (string)registry.GetValue(Common.AutostartValue)!;
            Check(script.EndsWith(" --test-script", StringComparison.Ordinal) && runEntry.EndsWith(" --test-run", StringComparison.Ordinal));
            registry.SetValue(Common.AutostartValue, script);
            Check(!agent.TryRemove() && (string?)registry.GetValue(Common.AutostartValue) == script && agent.Pending);
            registry.SetValue(Common.AutostartValue, runEntry);
            Check(agent.TryRemove() && !agent.Pending && registry.ValueCount == 0);
        }
        finally { Common.Testing = false; }
        AgentStartup? cancelling = null;
        cancelling = new AgentStartup(key, key, root, n => Check(n == 1 && !cancelling!.TryRemove()));
        try { cancelling.Register(); throw new UnreachableException("Cancel did not stop the second entry"); }
        catch (OperationCanceledException) { }
        Check(!cancelling.Pending && registry.ValueCount == 0);
        foreach (var stop in new[] { 1, 2 })
        {
            var interrupted = new AgentStartup(key, key, root, n => { if (n == stop) throw new OperationCanceledException(); });
            try { interrupted.Register(); throw new UnreachableException("Fault not injected"); }
            catch (OperationCanceledException) { }
            Check(interrupted.Pending && registry.GetValue(Common.LogonScriptValue) != null &&
                (registry.GetValue(Common.AutostartValue) != null) == (stop == 2));
            Check(!new AgentStartup(key, key, root).Recover()); // 原宿主仍在运行。
            Check(interrupted.TryRemove() && !interrupted.Pending && registry.GetValue(Common.LogonScriptValue) == null &&
                registry.GetValue(Common.AutostartValue) == null);
        }
        if (!Common.NoChild() || Common.SeatReserved()) throw new InvalidOperationException("Test requires idle child session");
        foreach (var stop in new[] { 1, 2 })
        {
            using var writer = Process.Start(new ProcessStartInfo(Application.ExecutablePath)
            {
                UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
                ArgumentList = { "--crash", root, token, stop.ToString(CultureInfo.InvariantCulture) }
            })!;
            Check(writer.WaitForExit(8000) && writer.ExitCode == 100 + stop);
            Check(agent.Pending && registry.ValueCount == stop);
            try { agent.Register(); throw new UnreachableException("Pending journal allowed another writer"); }
            catch (InvalidOperationException) { }
            if (stop == 2)
            {
                var saved = registry.GetValue(Common.AutostartValue)!;
                registry.SetValue(Common.AutostartValue, "external");
                Check(!new AgentStartup(key, key, root).Recover() && agent.Pending &&
                    (string?)registry.GetValue(Common.AutostartValue) == "external" && registry.ValueCount == 1);
                registry.SetValue(Common.AutostartValue, saved);
            }
            Check(new AgentStartup(key, key, root).Recover() && !agent.Pending && registry.ValueCount == 0);
        }
        Console.WriteLine("Two interrupted writer processes, preserved conflict, restart denial and recovery OK");
        registry.SetValue(Common.AutostartValue, 7, RegistryValueKind.DWord);
        try { agent.Register(); throw new UnreachableException("Existing entry overwritten"); }
        catch (InvalidOperationException) { }
        Check((int?)registry.GetValue(Common.AutostartValue) == 7 && registry.GetValue(Common.LogonScriptValue) == null);
        registry.DeleteValue(Common.AutostartValue);
        agent.Register();
        var command = (string)registry.GetValue(Common.AutostartValue)!;
        Check(command == (string?)registry.GetValue(Common.LogonScriptValue));
        registry.SetValue(Common.AutostartValue, command, RegistryValueKind.ExpandString);
        Check(!agent.TryRemove() && agent.Pending && registry.GetValue(Common.LogonScriptValue) == null &&
            registry.GetValueKind(Common.AutostartValue) == RegistryValueKind.ExpandString);
        registry.DeleteValue(Common.AutostartValue);
        Check(agent.TryRemove() && !agent.Pending);
        agent.Register();
        registry.SetValue(Common.LogonScriptValue, "external");
        Check(!agent.TryRemove() && agent.Pending && registry.GetValue(Common.AutostartValue) == null &&
            (string?)registry.GetValue(Common.LogonScriptValue) == "external");
        registry.DeleteValue(Common.LogonScriptValue);
        Check(agent.TryRemove() && !agent.Pending);
        const string raw = @"%TEMP%\测试 目录\fixture.exe";
        registry.SetValue("expand", raw, RegistryValueKind.ExpandString);
        registry.SetValue("plain", "original", RegistryValueKind.String);
        registry.SetValue("untouched", 7, RegistryValueKind.DWord);
        registry.SetValue("changed", "old", RegistryValueKind.String);
        registry.SetValue("removed", "old", RegistryValueKind.String);
        var store = new StartupSelection(new RunEntries(key), links, root);
        var selected = store.Entries().ToArray();
        Check(selected.Length == 5 && selected.Any(i => i.Value == raw && i.Kind == RegistryValueKind.ExpandString));
        store.Hold(selected);
        Check(store.Pending && !File.Exists(file) && (string?)registry.GetValue("plain") == "" &&
            registry.GetValueKind("expand") == RegistryValueKind.ExpandString && (int)registry.GetValue("untouched")! == 7);
        registry.SetValue("changed", "external", RegistryValueKind.String);
        registry.DeleteValue("removed");
        File.WriteAllText(file, "new shortcut");
        var recovered = new StartupSelection(new RunEntries(key), links, root);
        Check(!recovered.Restore() && recovered.Pending && File.ReadAllText(file) == "new shortcut");
        Check((string?)registry.GetValue("expand", null, RegistryValueOptions.DoNotExpandEnvironmentNames) == raw &&
            registry.GetValueKind("expand") == RegistryValueKind.ExpandString && (string?)registry.GetValue("plain") == "original" &&
            registry.GetValueKind("plain") == RegistryValueKind.String && (string?)registry.GetValue("changed") == "external" &&
            registry.GetValue("removed") == null);
        File.Move(file, file + ".conflict");
        registry.SetValue("plain", "");
        Check(recovered.Restore() && !store.Pending && File.ReadAllText(file) == "fixture" &&
            (string?)registry.GetValue("plain") == "");
    }
    finally { tests.DeleteSubKey(id, false); }
    Check(tests.OpenSubKey(id) == null);
    Console.WriteLine($"Isolated HKCU agent conflicts, recovery and cleanup OK {id}");
}

static void Check(bool ok)
{
    if (!ok) throw new UnreachableException("Startup regression");
}

sealed class MemoryEntries : IRunEntries
{
    public List<Item> Items = [];
    public Action<string>? BeforeReplace;
    public IEnumerable<Item> List() => Items;
    public bool Replace(string name, RegistryValueKind kind, string expected, string replacement)
    {
        BeforeReplace?.Invoke(name);
        var index = Items.FindIndex(i => i.Name == name && i.Kind == kind && i.Value == expected);
        if (index < 0) return false;
        Items[index] = Items[index] with { Value = replacement };
        return true;
    }
}
