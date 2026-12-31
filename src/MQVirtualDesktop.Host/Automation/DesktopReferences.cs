using System.Drawing;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MQVirtualDesktop;

// 句柄和 PID 都会复用，必须同时核对启动时间与窗口实例。
sealed record WindowTarget(long Handle, int Pid, long Started, Rectangle Tile, string Key, Guid Instance, OwnerIdentity[] Owners)
{
    // 普通窗口始终使用自身身份，复制并更新窗口时不能沿用旧 PID。
    public ProviderIdentity? ConsoleHost { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public int ProviderPid => ConsoleHost?.Pid ?? Pid;
    [System.Text.Json.Serialization.JsonIgnore] public long ProviderStarted => ConsoleHost?.Started ?? Started;
}
sealed record ProviderIdentity(int Pid, long Started);
sealed record OwnerIdentity(long Handle, int Pid, long Started, Guid Instance);

// 只保留提交动作需要的身份和能力，不缓存正文、选区、截图或其余观察结果。
sealed record ElementTarget(string Id, string Name, string AutomationId, string Role, int ProcessId,
    int[] RuntimeId, int[] Path, string[] Actions);

/// <summary>一个任务持有当前页的窗口和最近一次观察。引用只在这一页的 90 秒内有效。</summary>
sealed class DesktopReferences(Func<long>? clock = null)
{
    readonly Func<long> now = clock ?? (() => Environment.TickCount64);
    readonly Dictionary<string, WindowTarget> windows = [];
    long expires;
    (string Id, WindowTarget Window, ElementTarget[] Elements)? snapshot;

    // 先取满一页再生成引用。多读一个窗口判断是否可翻页，不能淘汰已经返回的标识。
    public JsonObject List(IEnumerable<(WindowTarget Target, JsonObject Description)> source, int offset,
        int? pid = null, string? query = null)
    {
        Clear();
        if (offset < 0 || offset > int.MaxValue - ToolLimits.WindowPageSize) throw new ArgumentOutOfRangeException(nameof(offset));
        // 先限定为已复核的任务窗口，再执行查询和分页，偏移量按匹配项计算。
        if (pid != null) source = source.Where(row => row.Target.Pid == pid || row.Target.ProviderPid == pid);
        if (query != null) source = source.Where(row =>
            ((string?)row.Description["title"])?.Contains(query, StringComparison.OrdinalIgnoreCase) == true ||
            ((string?)row.Description["process"])?.Contains(query, StringComparison.OrdinalIgnoreCase) == true);
        var items = new JsonArray();
        bool more = false;
        foreach (var (target, item) in source.Skip(offset))
        {
            if (items.Count == ToolLimits.WindowPageSize) { more = true; break; }
            string id = "w_" + Guid.NewGuid().ToString("N");
            windows.Add(id, target);
            item["window"] = id;
            items.Add(item);
        }
        expires = now() + 90_000;
        var result = new JsonObject { ["windows"] = items, ["truncated"] = more, ["expiresInMs"] = RemainingMs };
        if (more) result["nextOffset"] = offset + ToolLimits.WindowPageSize;
        return result;
    }

    public long RemainingMs => Math.Max(0, expires - now());
    public bool Expired => RemainingMs == 0;

    public WindowTarget Window(string id) => !Expired && windows.TryGetValue(id, out var target)
        ? target : throw new InvalidOperationException(L.Get("UnknownWindow"));

    public string RememberObservation(WindowTarget target, JsonArray elements)
    {
        if (Expired) throw new InvalidOperationException(L.Get("Relist"));
        var id = "s_" + Guid.NewGuid().ToString("N");
        snapshot = (id, target, elements.Deserialize<ElementTarget[]>(JsonSerializerOptions.Web)!);
        return id;
    }

    public (WindowTarget Window, ElementTarget Element) TakeElement(string snapshotId, string elementId)
    {
        if (snapshot is not { } current || current.Id != snapshotId || Expired)
            throw new InvalidOperationException(L.Get("UnknownSnapshot"));
        snapshot = null;
        var element = current.Elements.FirstOrDefault(item => item.Id == elementId)
            ?? throw new ArgumentException(L.Get("UnknownElement"));
        return (current.Window, element);
    }

    public void InvalidateObservations() => snapshot = null;

    public void Clear()
    {
        snapshot = null;
        expires = 0;
        windows.Clear();
    }
}
