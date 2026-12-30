using Microsoft.Win32;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace MQVirtualDesktop;

/// <summary>先落盘本轮意图，再创建临时入口。仅移除同一轮、原类型、原内容的对象。</summary>
sealed class AgentStartup(string scriptPath = Common.LogonScriptKey, string runPath = Common.AutostartKey,
    string? directory = null, Action<int>? afterWrite = null, AgentStartup.SchedulerContext? context = null)
{
    // 调度器及会话查询始终成对提供。离线试验不会把模拟会话号交给系统调度器。
    internal sealed record SchedulerContext(object Service, Func<uint?> Child);
    sealed record Intent(string Id, string Exe, int Pid, long Started, int Session, bool Targeted, string? TaskHash, bool Testing = false, bool ObserveEntry = false)
    {
        public string TaskName => "MQVirtualDesktop-" + Id;
        public string Arguments => "agent " + Id;
        public string Command(string name) => $"\"{Exe}\" {Arguments}" +
            (!ObserveEntry ? "" : name == Common.AutostartValue ? " --test-run" : " --test-script");
    }

    static readonly JsonSerializerOptions JournalOptions = new() { AllowDuplicateProperties = false };
    string Journal => Path.Combine(directory ?? Common.DataDir, "agent.pending");
    Intent? own;
    // 注册成功但更新日志失败时，当前进程仍有经核实的原始定义。崩溃恢复不得凭名称认领。
    Intent? registeredTask;
    public bool Pending => File.Exists(Journal) || Directory.Exists(Journal);
    public bool Submitted { get; private set; }
    static InvalidOperationException Conflict() => new(L.Get("AgentPending"));

    void Save(Intent item, bool update)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Journal)!);
        var bytes = ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(item, JournalOptions), null, DataProtectionScope.CurrentUser);
        var temp = Journal + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(true);
            }
            if (update && Load() != own) throw Conflict();
            File.Move(temp, Journal, update);
            own = item;
        }
        finally { File.Delete(temp); }
    }

    Intent Load()
    {
        if ((File.GetAttributes(Journal) & FileAttributes.ReparsePoint) != 0) throw Conflict();
        using var file = new FileStream(Journal, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length is <= 0 or > 1048576) throw Conflict();
        var bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        var item = JsonSerializer.Deserialize<Intent>(ProtectedData.Unprotect(bytes, null, DataProtectionScope.CurrentUser), JournalOptions);
        if (item == null || !Guid.TryParseExact(item.Id, "N", out _) || item.Pid <= 0 ||
            item.Started <= 0 || item.Session <= 0 || !string.Equals(item.Exe, Application.ExecutablePath,
                StringComparison.OrdinalIgnoreCase)) throw Conflict();
        return item;
    }

    static bool Exists(RegistryKey? key, string name) =>
        key?.GetValueNames().Contains(name, StringComparer.OrdinalIgnoreCase) == true;

    static void RequireAbsent(RegistryKey key, string name)
    {
        if (Exists(key, name)) throw new InvalidOperationException(L.Get("ExistingLogin") + name);
    }

    // 宿主在 STA 上调用调度器。COM 返回前可能重入取消、断线或退出处理。
    // 等当前写入拿到定义、保存归属后再撤回，不能让“尚不可见”被当作“已经撤回”。
    bool creating, removing, removeRequested;
    internal bool CanProbe(bool targeted) => !creating && !removing && (!targeted || Submitted);

    void Create(Action write)
    {
        if (creating || removing) throw Conflict();
        creating = true;
        try
        {
            write();
            RequireActive();
        }
        finally
        {
            creating = false;
            if (removeRequested)
            {
                removeRequested = false;
                TryRemove();
            }
        }
    }

    void RequireActive()
    {
        if (removeRequested) throw new OperationCanceledException(L.Get("LoginCancelling"));
    }

    public void Register(bool targeted = false, bool observeEntry = false) =>
        Create(() => RegisterCore(targeted, observeEntry));

    void RegisterCore(bool targeted, bool observeEntry)
    {
        if (observeEntry && (!Common.Testing || targeted)) throw Conflict();
        if (Pending || own != null) throw Conflict();
        Submitted = false;
        using var self = Process.GetCurrentProcess();
        var item = new Intent(Common.State.LaunchId, Application.ExecutablePath, self.Id,
            self.StartTime.ToUniversalTime().Ticks, self.SessionId, targeted, null, Common.Testing, observeEntry);
        using var script = Registry.CurrentUser.OpenSubKey(scriptPath);
        using var run = Registry.CurrentUser.OpenSubKey(runPath);
        if (script != null) RequireAbsent(script, Common.LogonScriptValue);
        if (run != null) RequireAbsent(run, Common.AutostartValue);
        if (targeted)
        {
            dynamic service = Scheduler();
            dynamic root = service.GetFolder("\\");
            if (GetTask(root, item.TaskName) != null) throw Conflict();
            RequireActive();
            Save(item, false);
            return;
        }
        Save(item, false);
        int index = 0;
        foreach (var (path, name) in new[] { (scriptPath, Common.LogonScriptValue), (runPath, Common.AutostartValue) })
        {
            RequireActive();
            using var key = Registry.CurrentUser.CreateSubKey(path);
            RequireAbsent(key, name);
            key.SetValue(name, item.Command(name), RegistryValueKind.String);
            afterWrite?.Invoke(++index);
        }
    }

    dynamic Scheduler()
    {
        if (context != null) return context.Service;
        dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true)!)!;
        service.Connect();
        return service;
    }

    static object? GetTask(dynamic root, string name)
    {
        try { return root.GetTask(name); }
        catch (Exception e) when (e.HResult == unchecked((int)0x80070002)) { return null; }
    }

    static string Hash(string xml) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(xml)));

    void RequireChild(uint child, int parent)
    {
        uint? actual = context != null ? context.Child() : Common.WTSGetChildSessionId(out var id) ? id : null;
        if (child is 0 or uint.MaxValue || child == parent || child != actual)
            throw new InvalidOperationException(L.Get("SessionUnknown"));
    }

    public void Launch(uint child, Action? check = null) => Create(() => LaunchCore(child, check));

    void LaunchCore(uint child, Action? check)
    {
        if (own is not { Targeted: true, TaskHash: null } item || Submitted || Load() != item) throw Conflict();
        check?.Invoke();
        RequireChild(child, item.Session);
        using var user = WindowsIdentity.GetCurrent();
        dynamic service = Scheduler();
        dynamic root = service.GetFolder("\\");
        dynamic definition = service.NewTask(0);
        definition.Principal.UserId = user.Name;
        definition.Principal.LogonType = 3; // TASK_LOGON_INTERACTIVE_TOKEN
        definition.Principal.RunLevel = 0;
        definition.Settings.AllowDemandStart = true;
        definition.Settings.ExecutionTimeLimit = "PT0S";
        definition.Settings.DisallowStartIfOnBatteries = false;
        definition.Settings.StopIfGoingOnBatteries = false;
        definition.RegistrationInfo.Description = item.Id;
        dynamic exec = definition.Actions.Create(0);
        exec.Path = item.Exe;
        exec.Arguments = item.Arguments;
        exec.WorkingDirectory = AppContext.BaseDirectory;
        // TASK_CREATE 拒绝覆盖同名任务。先保存调度器规范化后的定义，再发出唯一一次 RunEx。
        check?.Invoke();
        RequireChild(child, item.Session);
        RequireActive();
        dynamic registered = root.RegisterTaskDefinition(item.TaskName, definition, 2, user.Name, null, 3, null);
        var saved = item with { TaskHash = Hash((string)registered.Xml) };
        VerifyTask(registered, saved);
        registeredTask = saved;
        Save(saved, true);
        if (Load() != saved) throw Conflict();
        VerifyTask(root.GetTask(saved.TaskName), saved);
        RequireChild(child, item.Session);
        check?.Invoke();
        RequireActive();
        int session = checked((int)child);
        Submitted = true;
        if (registered.RunEx(null, 4, session, null) == null) throw Conflict();
        afterWrite?.Invoke(3);
    }

    static bool CurrentUser(string principal)
    {
        using var user = WindowsIdentity.GetCurrent();
        return string.Equals(principal, user.Name, StringComparison.OrdinalIgnoreCase) ||
            user.User != null && (principal == user.User.Value ||
                string.Equals(principal, Environment.UserName, StringComparison.OrdinalIgnoreCase) &&
                user.User.Equals(new NTAccount(principal).Translate(typeof(SecurityIdentifier))));
    }

    static void VerifyTask(dynamic task, Intent item)
    {
        dynamic definition = task.Definition;
        if (item.TaskHash == null || Hash((string)task.Xml) != item.TaskHash ||
            !CurrentUser((string)definition.Principal.UserId) ||
            (string)task.Name != item.TaskName || (string)definition.RegistrationInfo.Description != item.Id ||
            (int)definition.Triggers.Count != 0 || (int)definition.Actions.Count != 1 ||
            (int)definition.Principal.RunLevel != 0 || (int)definition.Principal.LogonType != 3 ||
            !string.Equals(Path.TrimEndingDirectorySeparator((string)definition.Actions[1].WorkingDirectory),
                Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory), StringComparison.OrdinalIgnoreCase) ||
            (string)definition.Actions[1].Path != item.Exe || (string)definition.Actions[1].Arguments != item.Arguments)
            throw Conflict();
    }

    // 调用方已经取得宿主互斥锁并得到用户确认。进程状态不明时拒绝恢复。
    public bool Recover() => Recover(null);

    // 测试回收只有在最后一轮已结束、验证启动号和进程实例全相同且日志属于测试时可用。
    internal static bool RecoverTest(string launch)
    {
        if (!Guid.TryParseExact(launch, "N", out var id) || id == Guid.Empty) return false;
        using var gate = new Mutex(true, Common.HostMutex, out bool acquired);
        if (!acquired) return false;
        try
        {
            var state = Common.State.Read();
            if ((bool?)state?["testing"] != true || (string?)state["launchId"] != launch ||
                (string?)state["state"] != "ended" || (int?)state["childSession"] != -1 || HostState.IsAlive(state))
                return false;
            var startup = new AgentStartup();
            return startup.Pending && startup.Recover(launch, (int)state["pid"]!, (long)state["started"]!);
        }
        catch { return false; }
        finally { gate.ReleaseMutex(); }
    }

    bool Recover(string? testLaunch, int pid = 0, long started = 0)
    {
        if (!Pending) return true;
        try
        {
            var item = Load();
            if (testLaunch != null && (!item.Testing || item.Id != testLaunch || item.Pid != pid || item.Started != started))
                return false;
            using var self = Process.GetCurrentProcess();
            if (own != null || item.Session != self.SessionId || !Common.NoChild() || Common.SeatReserved()) return false;
            try
            {
                using var old = Process.GetProcessById(item.Pid);
                if (!old.HasExited && old.StartTime.ToUniversalTime().Ticks == item.Started) return false;
            }
            catch (ArgumentException) { /* 原 PID 已经不存在。 */ }
            own = item;
            return TryRemove();
        }
        catch { return false; }
    }

    public bool TryRemove()
    {
        if (creating) { removeRequested = true; return false; }
        if (removing) return false;
        if (own is not { } item) return true;
        removing = true;
        try
        {
            if (Load() != item) return false;
            if (item.Targeted)
            {
                dynamic root = Scheduler().GetFolder("\\");
                dynamic? task = GetTask(root, item.TaskName);
                if (task != null)
                {
                    var expected = item.TaskHash == null && registeredTask != null &&
                        (registeredTask with { TaskHash = null }) == item ? registeredTask : item;
                    VerifyTask(task, expected);
                    root.DeleteTask(item.TaskName, 0);
                    if (GetTask(root, item.TaskName) != null) return false;
                }
            }
            else
            {
                bool clean = true;
                foreach (var (path, name) in new[] { (runPath, Common.AutostartValue), (scriptPath, Common.LogonScriptValue) })
                {
                    try
                    {
                        using var key = Registry.CurrentUser.OpenSubKey(path, true);
                        if (!Exists(key, name)) continue;
                        if (key!.GetValueKind(name) != RegistryValueKind.String ||
                            !item.Command(name).Equals(key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames)))
                        { clean = false; continue; }
                        key.DeleteValue(name);
                        if (Exists(key, name)) clean = false;
                    }
                    catch { clean = false; }
                }
                if (!clean) return false;
            }
            if (Load() != item) return false;
            File.Delete(Journal);
            registeredTask = null;
            own = null;
            return true;
        }
        catch { return false; }
        finally { removing = false; }
    }

    // 未指定启动策略时只设置本轮子会话的 Explorer 标记。选择性暂存始终需要显式请求。
    internal enum StartupMode { Skip, Windows, Select }

    internal static StartupMode? Mode(string[] arguments, bool testing)
    {
        var flags = arguments.Where(a => a is "--skip-startup" or "--windows-startup" or "--select-startup").ToArray();
        if (flags.Length > 1) return null;
        return flags.FirstOrDefault() switch
        {
            "--windows-startup" => testing ? null : StartupMode.Windows,
            "--select-startup" => testing ? null : StartupMode.Select,
            _ => StartupMode.Skip
        };
    }

    internal static string MarkerStatus(bool verified, bool early) =>
        !verified ? "markers_unverified" : early ? "markers_present" : "markers_late";

    // 仅作用于已确认的本轮子会话，不触碰主会话、原有 Run 项或快捷方式。
    public static bool MarkChildSession(uint id, bool verifyOnly = false)
    {
        using var self = Process.GetCurrentProcess();
        if (id is 0 or uint.MaxValue || id == self.SessionId || id != Common.State.BoundChild ||
            !Common.WTSGetChildSessionId(out var child) || child != id) return false;
        try
        {
            string path = $@"{Common.SessionInfoKey}\{id}";
            using var root = verifyOnly ? Registry.CurrentUser.OpenSubKey(path) :
                Registry.CurrentUser.CreateSubKey(path, RegistryKeyPermissionCheck.Default, RegistryOptions.Volatile);
            return root != null && EnsureMarkers(root, verifyOnly);
        }
        catch { return false; }
    }

    internal static bool EnsureMarkers(RegistryKey session, bool verifyOnly = false)
    {
        bool complete = true;
        foreach (var name in new[] { "StartupHasBeenRun", "RunStuffHasBeenRun" })
        {
            try
            {
                using var existing = session.OpenSubKey(name);
                if (existing != null) continue;
                if (verifyOnly) { complete = false; continue; }
                using var marker = session.CreateSubKey(name, RegistryKeyPermissionCheck.Default, RegistryOptions.Volatile);
                using var verified = session.OpenSubKey(name);
                complete &= marker != null && verified != null;
            }
            catch { complete = false; }
        }
        return complete;
    }
}
