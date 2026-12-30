namespace MQVirtualDesktop;

/// <summary>一个任务同时至多有一条求助。任务表锁内调用，完成后立即放弃正文。</summary>
sealed class Assistance(Func<long>? clock = null)
{
    readonly Func<long> now = clock ?? (() => Environment.TickCount64);
    string? id, state, message;
    long deadline;

    public string? State
    {
        get
        {
            if (Open && now() >= deadline) Finish("timed_out");
            return state;
        }
    }
    bool Open => state is "pending" or "taking";
    public string? ActiveId => State is "pending" or "taking" ? id : null;
    public string? Message => ActiveId == null ? null : message;

    public string Ask(string content, int milliseconds)
    {
        if (ActiveId != null) throw new InvalidOperationException(L.Get("Busy"));
        message = content;
        deadline = now() + milliseconds;
        state = "pending";
        return id = Guid.NewGuid().ToString("N");
    }

    public void Require(string? receipt)
    {
        if (receipt != ActiveId) throw new InvalidOperationException(L.Get("OldRequest"));
    }

    public void Take() { if (State == "pending") state = "taking"; }
    public void Release() { if (State == "taking") state = "pending"; }
    public void Handle() { if (ActiveId != null) Finish("handled"); }
    public void Reject()
    {
        if (State != "pending") throw new InvalidOperationException(L.Get("OldRequest"));
        Finish("rejected");
    }
    public void End() { if (ActiveId != null) Finish("ended"); }

    void Finish(string outcome)
    {
        message = id = null;
        state = outcome;
    }
}
