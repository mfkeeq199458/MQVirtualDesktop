using System.Text.Json.Nodes;

namespace MQVirtualDesktop;

/// <summary>仅保留操作编号、种类和送达状态。实际内容只在当前调用栈上使用。</summary>
sealed class ActionJournal
{
    internal sealed class Record(string op)
    {
        public readonly string Id = Guid.NewGuid().ToString("N");
        public volatile string State = "not_submitted";
        public int Submitted;
        public bool Interrupted;
        public JsonObject Summary()
        {
            var result = new JsonObject { ["operationId"] = Id, ["operation"] = op, ["delivery"] = State };
            if (Submitted > 0) result["submitted"] = Submitted;
            return result;
        }
    }
    readonly Lock gate = new();
    readonly Queue<Record> recent = new();
    Record? active;
    Record? unresolved;
    public bool NeedsReview { get { lock (gate) return unresolved != null; } }
    public void Observed() { lock (gate) unresolved = null; }
    JsonObject? lastBatch;
    int? lastNoEffect;
    int repeats;

    public JsonArray Recent()
    {
        lock (gate) return new JsonArray(recent.Select(r => (JsonNode)r.Summary()).ToArray());
    }
    public JsonObject? Receipt { get { lock (gate) return (unresolved ?? recent.LastOrDefault())?.Summary(); } }
    public JsonObject? Last { get { lock (gate) return recent.LastOrDefault()?.Summary(); } }
    public JsonObject? Current { get { lock (gate) return active?.Summary(); } }

    public JsonObject? LastBatch { get { lock (gate) return lastBatch?.DeepClone().AsObject(); } }

    public void BeginBatch() { lock (gate) lastBatch = null; }

    // 断管或暂停可能使整组应答丢失。仅存计数和本任务签发的回执，不复制请求、树及错误正文。
    public JsonObject FinishBatch(int step, int submitted, int verified, string? reason, JsonArray results)
    {
        var summary = new JsonObject
        {
            ["complete"] = reason == null, ["abortedAt"] = reason == null ? null : step,
            ["submitted"] = submitted, ["verified"] = verified,
            ["unknown"] = results.Count(r => (string?)r?["delivery"] == "unknown"),
            ["reason"] = reason, ["next"] = reason == null ? null : "list_windows_then_inspect"
        };
        if (results.LastOrDefault() is JsonObject last && (int?)last["step"] == step && last["operationId"] != null)
        {
            summary["operationId"] = (string?)last["operationId"];
            summary["delivery"] = (string?)last["delivery"];
        }
        lock (gate) lastBatch = summary.DeepClone().AsObject();
        summary["results"] = results;
        return summary;
    }

    public JsonObject? Interrupt()
    {
        lock (gate)
        {
            if (active == null) return null;
            active.Interrupted = true;
            return active.Summary();
        }
    }

    // 与暂停取回执共用锁。若先收到暂停，后续按下、移动或工作进程许可不得再提交。
    public void Sending()
    {
        lock (gate)
        {
            if (active == null) return;
            if (active.Interrupted) throw new InvalidOperationException(L.Get("TaskStopped"));
            active.State = "unknown";
        }
    }

    public void Typed(int count)
    {
        lock (gate)
        {
            if (active == null) return;
            active.Submitted = count;
            active.State = "pending";
        }
    }

    public void Acknowledged()
    {
        lock (gate) if (active != null) active.State = "pending";
    }

    // 相同控件的反向滚动或不同目标值不是重试。只在进程内比较散列，不写入回执。
    internal static int Signature(Guid instance, int[] runtimeId, JsonObject request) =>
        HashCode.Combine(instance, string.Join(".", runtimeId), (string?)request["action"],
            (string?)request["direction"], (string?)request["amount"] ?? "small",
            (string?)request["value"], (double?)request["number"]);

    public void CheckEffect(int signature)
    {
        lock (gate)
            if (lastNoEffect == signature && repeats >= 2) throw new InvalidOperationException(L.Get("NoEffect"));
    }

    public void Effect(int signature, bool unchanged)
    {
        lock (gate)
        {
            repeats = unchanged ? lastNoEffect == signature ? repeats + 1 : 1 : 0;
            lastNoEffect = unchanged ? signature : null;
        }
    }

    public JsonObject Track(string op, Func<JsonObject> execute)
    {
        var record = new Record(op);
        lock (gate)
        {
            if (active != null) throw new InvalidOperationException(L.Get("Busy"));
            active = record;
            if (recent.Count == 8) recent.Dequeue();
            recent.Enqueue(record);
        }
        try
        {
            var result = execute();
            if ((bool?)result["verified"] == true || op is "clipboard_write" or "window" ||
                op == "launch" && (string?)result["windowState"] is "appeared" or "responsive")
                record.State = "verified";
            else if (record.State == "unknown") record.State = "pending";
            result["operationId"] = record.Id;
            result["delivery"] = record.State;
            return result;
        }
        catch (Exception e)
        {
            // 后续成功操作不能替代对失败写入的核验。保留到下一次成功检查。
            lock (gate)
                if (record.State is "unknown" or "pending") unresolved ??= record;
            e.Data["operationId"] = record.Id;
            e.Data["delivery"] = record.State;
            throw;
        }
        finally { lock (gate) active = null; }
    }
}
