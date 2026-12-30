namespace MQVirtualDesktop;

/// <summary>测试宿主的临时事件。只辨别本轮两个入口是否执行，不枚举其他启动项，也不参与身份认证。</summary>
sealed class StartupWitness : IDisposable
{
    public const int ObservationMs = 25000;
    readonly EventWaitHandle script, run;

    public StartupWitness(string launch, bool create)
    {
        if (!Guid.TryParseExact(launch, "N", out var id) || id == Guid.Empty)
            throw new InvalidOperationException(L.Get("TestModeMismatch"));
        EventWaitHandle Open(string key)
        {
            var name = $@"Global\MQVirtualDesktop-TestEntry-{id:N}-{key}";
            if (!create) return EventWaitHandle.OpenExisting(name);
            var handle = new EventWaitHandle(false, EventResetMode.ManualReset, name, out var created);
            if (created) return handle;
            handle.Dispose();
            throw new InvalidOperationException(L.Get("Occupied"));
        }

        script = Open("Script");
        try { run = Open("Run"); }
        catch { script.Dispose(); throw; }
    }

    internal bool Script => script.WaitOne(0);
    internal bool Run => run.WaitOne(0);

    internal void Signal(string source)
    {
        if (!Common.Testing) throw new InvalidOperationException(L.Get("TestModeMismatch"));
        if (source == "--test-script") script.Set();
        else if (source == "--test-run") run.Set();
        else throw new InvalidOperationException(L.Get("TestModeMismatch"));
    }

    public void Dispose() { script.Dispose(); run.Dispose(); }
}
