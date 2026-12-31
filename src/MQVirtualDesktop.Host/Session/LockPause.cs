namespace MQVirtualDesktop;

// 仅锁定事件可以签发，暂停或换版使其失效，断管后最多允许核验此前登记的完成请求。
internal sealed record LockPause(Guid Usage, int Version, bool CleanupOnly = false)
{
    internal static bool Eligible(bool paused, bool protectedTask, bool invalidChannel, string? delivery) =>
        !paused && !protectedTask && !invalidChannel && delivery is null or "not_submitted" or "verified";

    internal bool Matches(Guid? usage, int version, string? mode, bool detached, bool connected) =>
        usage == Usage && version == Version && (mode switch
        {
            "resume" => !CleanupOnly && !detached && connected,
            "detached" => detached && !connected,
            "finish" => true,
            _ => false
        });
}

// 一代连接只用一个实例。输入队列内不能反向获取 SessionLink 的锁。
// 代理先观察到锁屏时，即使很快又解锁，旧请求也不能继续写入。
internal sealed class SessionFence
{
    const int Locked = 1, Unverified = 2;
    int reasons;
    internal bool Open => Volatile.Read(ref reasons) == 0;
    internal bool LockOnly => Volatile.Read(ref reasons) == Locked;

    internal bool Observe(LocalSession.Phase phase)
    {
        if (phase != LocalSession.Phase.Unlocked)
            Interlocked.Or(ref reasons, phase == LocalSession.Phase.Locked ? Locked : Unverified);
        return Open;
    }
}
