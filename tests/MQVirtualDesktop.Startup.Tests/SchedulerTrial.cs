using MQVirtualDesktop;
using System.Diagnostics;
using System.Dynamic;

// 只模拟定向启动用到的接口。不会连接系统调度器、启动任务或写入真实登录项。
internal sealed class SchedulerTrial
{
    internal sealed class Actions
    {
        readonly dynamic action = new ExpandoObject();
        public int Count { get; private set; }
        public object Create(int type)
        {
            Require(type == 0 && Count++ == 0);
            return action;
        }
        public object this[int index] => index == 1 ? action : throw new ArgumentOutOfRangeException(nameof(index));
    }

    internal sealed class Registered(string name, object definition)
    {
        public string Name { get; } = name;
        public dynamic Definition { get; } = definition;
        public string Xml { get; set; } = "<Task>" + name + "</Task>";
        public int Runs;
        public object RunEx(object? args, int flags, int session, object? user)
        {
            Require(args == null && flags == 4 && session == Child && user == null && ++Runs == 1);
            return new object();
        }
    }

    static void Require(bool valid)
    {
        if (!valid) throw new UnreachableException("定向启动模拟结果不符合预期");
    }
    static void Reject(Action work)
    {
        try { work(); }
        catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException or IOException or TimeoutException or OperationCanceledException) { return; }
        throw new UnreachableException("未拦截定向启动异常");
    }

    static int Child
    {
        get { using var self = Process.GetCurrentProcess(); return self.SessionId + 10; }
    }
    uint? actualChild = (uint)Child;
    bool denyCreate, denyDelete;
    object? draft;
    Registered? task;
    Action? beforeRegister, afterRegister;

    public object GetFolder(string path) => path == @"\" ? this : throw new UnreachableException("创建了意外的任务目录");
    public dynamic NewTask(int flags)
    {
        Require(flags == 0);
        dynamic definition = new ExpandoObject();
        definition.Principal = new ExpandoObject();
        definition.Settings = new ExpandoObject();
        definition.RegistrationInfo = new ExpandoObject();
        definition.Actions = new Actions();
        definition.Triggers = new List<object>();
        draft = definition;
        return definition;
    }
    public object GetTask(string name) => task != null && task.Name == name ? task : throw new FileNotFoundException();
    public object RegisterTaskDefinition(string name, dynamic definition, int flags, string user, object? password, int type, object? security)
    {
        if (denyCreate) throw new UnauthorizedAccessException();
        Require(ReferenceEquals(draft, (object)definition) && task == null &&
            name == "MQVirtualDesktop-" + Common.State.LaunchId && flags == 2 && password == null &&
            security == null && type == 3 && user == definition.Principal.UserId && definition.Principal.RunLevel == 0 &&
            definition.Settings.AllowDemandStart && !definition.Settings.StopIfGoingOnBatteries &&
            !definition.Settings.DisallowStartIfOnBatteries && definition.Settings.ExecutionTimeLimit == "PT0S");
        draft = null;
        beforeRegister?.Invoke();
        task = new Registered(name, definition);
        afterRegister?.Invoke();
        return task;
    }
    public void DeleteTask(string name, int flags)
    {
        Require(task?.Name == name && flags == 0);
        if (denyDelete) throw new UnauthorizedAccessException();
        task = null;
    }

    public static void Check(string directory)
    {
        using var self = Process.GetCurrentProcess();
        uint child = (uint)Child;
        var scheduler = new SchedulerTrial();
        string key = @"Software\MQVirtualDesktop.Test-" + Guid.NewGuid().ToString("N");
        AgentStartup Create(Action<int>? callback = null) =>
            new(key, key, directory, callback, new(scheduler, () => scheduler.actualChild));
        var startup = Create();
        void Clean() => Require(startup.TryRemove() && !startup.Pending && scheduler.task == null);
        startup.Register(targeted: true);
        Reject(() => startup.Launch((uint)self.SessionId));
        scheduler.denyCreate = true;
        Reject(() => startup.Launch(child));
        Require(!startup.Submitted && scheduler.task == null);
        Clean();

        scheduler.denyCreate = false;
        // 调度器尚未发布新任务时，宿主在消息循环中处理了取消请求。
        startup.Register(true);
        bool? removed = null;
        scheduler.beforeRegister = () => removed = startup.TryRemove();
        Reject(() => startup.Launch(child));
        scheduler.beforeRegister = null;
        if (removed != false || startup.Submitted || startup.Pending || scheduler.task != null)
            throw new UnreachableException($"注册中取消丢失归属，removed={removed} pending={startup.Pending} task={scheduler.task != null}");
        Clean();

        startup.Register(true);
        scheduler.afterRegister = () =>
        {
            Require(!startup.TryRemove());
            scheduler.denyDelete = true;
        };
        Reject(() => startup.Launch(child));
        Require(!startup.Submitted && startup.Pending && scheduler.task?.Runs == 0);
        scheduler.denyDelete = false;
        Clean();

        startup.Register(true);
        scheduler.afterRegister = () => scheduler.actualChild = child + 1;
        Reject(() => startup.Launch(child));
        Require(!startup.Submitted && scheduler.task?.Runs == 0);
        Clean();

        scheduler.actualChild = child;
        scheduler.afterRegister = null;
        startup.Register(true);
        Reject(() => startup.Launch(child, () => { if (scheduler.task != null) throw new TimeoutException(); }));
        Require(!startup.Submitted && scheduler.task?.Runs == 0);
        Clean();

        FileStream? blocker = null;
        startup.Register(true);
        scheduler.afterRegister = () => blocker = File.Open(Path.Combine(directory, "agent.pending"),
            FileMode.Open, FileAccess.Read, FileShare.Read);
        try { Reject(() => startup.Launch(child)); }
        finally { blocker?.Dispose(); }
        Require(blocker != null && !startup.Submitted && scheduler.task?.Runs == 0);
        Clean();

        scheduler.afterRegister = null;
        startup = Create(index =>
        {
            Require(index == 3 && startup.Submitted && !startup.CanProbe(true));
            throw new TimeoutException();
        });
        startup.Register(true);
        Require(!startup.CanProbe(true));
        Reject(() => startup.Launch(child));
        Require(startup.Submitted && startup.CanProbe(true) && scheduler.task?.Runs == 1);
        Reject(() => startup.Launch(child));
        var task = scheduler.task!;
        string original = task.Xml;
        task.Xml += "external";
        Require(!startup.TryRemove() && startup.Pending && scheduler.task == task);
        Reject(() => Create().Register(true));
        task.Xml = original;
        task.Definition.Principal.RunLevel = 1;
        Require(!startup.TryRemove() && scheduler.task == task);
        task.Definition.Principal.RunLevel = 0;
        string user = task.Definition.Principal.UserId;
        task.Definition.Principal.UserId = "MQ-fictitious-" + Guid.NewGuid().ToString("N");
        Require(!startup.TryRemove() && scheduler.task == task);
        task.Definition.Principal.UserId = user;
        task.Definition.Actions[1].WorkingDirectory = directory;
        Require(!startup.TryRemove() && scheduler.task == task);
        task.Definition.Actions[1].WorkingDirectory = AppContext.BaseDirectory;
        scheduler.denyDelete = true;
        Require(!startup.TryRemove() && startup.Pending && scheduler.task?.Runs == 1);
        scheduler.denyDelete = false;
        Clean();

        scheduler.task = task;
        Reject(() => Create().Register(true));
        Require(!startup.Pending && scheduler.task == task && task.Runs == 1);
        Console.WriteLine("定向调度替身通过，覆盖注册中取消、注册被拒、同名占用、迟到、会话变化、快照占用、受理后中断、外部改写和删除失败。");
    }
}
