namespace MQVirtualDesktop;

/// <summary>使用单调时钟计算登录期限。探针可能跨过截止点，收到响应后必须再核对。</summary>
internal static class AgentWait
{
    public const int TimeoutMs = 90000;
    public static bool Expired(long started, long now) => now - started >= TimeoutMs;

    public static void Start(long started, Func<bool> cancelled, Func<bool> probe, Action ready, Action timeout, Action<Exception>? rejected = null)
    {
        var poll = new System.Windows.Forms.Timer { Interval = 500 };
        poll.Tick += (_, _) =>
        {
            poll.Stop();
            if (cancelled()) { poll.Dispose(); return; }
            bool answered;
            try { answered = !Expired(started, Environment.TickCount64) && probe(); }
            catch (Exception ex) when (rejected != null)
            {
                poll.Dispose();
                // 连接探针和完成回调都可能重入消息循环，旧尝试的异常不能终止新连接。
                if (!cancelled()) rejected(ex);
                return;
            }
            if (cancelled()) { poll.Dispose(); return; }
            if (Expired(started, Environment.TickCount64)) { poll.Dispose(); timeout(); }
            else if (answered)
            {
                poll.Dispose();
                try { ready(); }
                catch (Exception ex) when (rejected != null) { if (!cancelled()) rejected(ex); }
            }
            else poll.Start();
        };
        poll.Start();
    }

    // 在真实消息循环中等待无应答探针，不连接 RDP、写登录项或操作用户凭据。
    internal static int CheckTimeout()
    {
        long start = Environment.TickCount64;
        int probes = 0, result = 1;
        using var watchdog = new System.Windows.Forms.Timer { Interval = TimeoutMs + 5000 };
        watchdog.Tick += (_, _) => Application.ExitThread();
        watchdog.Start();
        Start(start, () => false, () => { probes++; return false; }, Application.ExitThread, () =>
        {
            long elapsed = Environment.TickCount64 - start;
            if (probes > 0 && elapsed >= TimeoutMs && elapsed < TimeoutMs + 5000) result = 0;
            Application.ExitThread();
        });
        Application.Run();
        return result;
    }
}
