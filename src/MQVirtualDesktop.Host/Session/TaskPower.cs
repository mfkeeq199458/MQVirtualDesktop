using System.Runtime.InteropServices;

namespace MQVirtualDesktop;

// 由宿主窗体线程独占。请求随线程退出失效，不改电源计划或显示器策略。
internal sealed class TaskPower(Func<bool, bool> request) : IDisposable
{
    [DllImport("kernel32.dll")]
    static extern uint SetThreadExecutionState(uint flags);
    internal TaskPower() : this(on => SetThreadExecutionState(on ? 0x80000001u : 0x80000000u) != 0) { }

    bool held;
    internal string Status { get; private set; } = "idle";
    internal void Update(bool needed)
    {
        if (held != needed && !request(needed)) { Status = "failed"; return; }
        held = needed;
        Status = held ? "active" : "idle";
    }

    public void Dispose() => Update(false);
}
