using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using static MQVirtualDesktop.DesktopWindows;

namespace MQVirtualDesktop;

/// <summary>结束确认仅在同一管理连接内使用。只保留进程实例和窗口关系，不保存窗口标题及文档内容。</summary>
sealed class CloseReview
{
    internal sealed record Member(int Pid, long Started, string Name);
    internal sealed record Top(long Handle, int Pid, Guid Instance, long Owner, Guid OwnerInstance);
    internal sealed record Snapshot(Member[] Processes, Top[] Windows)
    {
        public bool Matches(Snapshot now) => Processes.SequenceEqual(now.Processes) && Windows.SequenceEqual(now.Windows);
    }

    readonly string ticket = Guid.NewGuid().ToString("N");
    readonly long expires;
    readonly int connection, version;
    readonly bool detached;
    readonly Layer layer;
    readonly Snapshot shown;

    public CloseReview(Layer area, int version, bool detached)
    {
        layer = area;
        connection = SessionLink.Connection;
        this.version = version;
        this.detached = detached;
        shown = Capture(layer);
        expires = Environment.TickCount64 + 60000;
    }

    public JsonObject Summary() => new()
    {
        ["ticket"] = ticket, ["processCount"] = shown.Processes.Length, ["windowCount"] = shown.Windows.Length,
        ["processes"] = new JsonArray(shown.Processes.Select(p => (JsonNode)new JsonObject
        {
            ["name"] = p.Name, ["pid"] = p.Pid, ["windows"] = shown.Windows.Count(w => w.Pid == p.Pid)
        }).ToArray())
    };

    public void Validate(Layer area, string? id, int revision, bool disconnected)
    {
        if (area != layer || ticket != id || connection != SessionLink.Connection ||
            detached != disconnected || version != revision || Environment.TickCount64 >= expires)
            throw Changed();
    }

    public void Recheck()
    {
        if (!shown.Matches(Capture(layer)) || Environment.TickCount64 >= expires) throw Changed();
    }

    static InvalidOperationException Changed() => new(L.Get("CloseChanged"));

    [DllImport("kernel32.dll")] static extern bool QueryInformationJobObject(nint job, int info, nint data, int size, out uint written);
    [DllImport("kernel32.dll")] static extern nint OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll")] static extern bool IsProcessInJob(nint process, nint job, out bool member);

    static Member[] Members(Layer area)
    {
        // JobObjectBasicProcessIdList。只有整份清单完整且与作业计数一致才接受。
        var count = area.ActiveProcesses;
        if (count is null or > 4096) throw Changed();
        int size = checked(8 + Math.Max(1, (int)count) * IntPtr.Size);
        nint data = Marshal.AllocHGlobal(size);
        try
        {
            if (!QueryInformationJobObject(area.Job, 3, data, size, out _) ||
                Marshal.ReadInt32(data, 0) != count || Marshal.ReadInt32(data, 4) != count) throw Changed();
            var result = new List<Member>();
            for (int i = 0; i < count; i++)
            {
                int pid = checked((int)Marshal.ReadIntPtr(data, 8 + i * IntPtr.Size));
                using var process = Process.GetProcessById(pid);
                long start = process.StartTime.ToUniversalTime().Ticks;
                var handle = OpenProcess(0x1000, false, pid);
                if (handle == 0) throw Changed();
                try
                {
                    if (process.SessionId != SessionLink.Session || !IsProcessInJob(handle, area.Job, out bool member) ||
                        !member || process.HasExited) throw Changed();
                    result.Add(new(pid, start, process.ProcessName));
                }
                finally { CloseHandle(handle); }
            }
            return result.OrderBy(p => p.Pid).ToArray();
        }
        finally { Marshal.FreeHGlobal(data); }
    }

    internal static Snapshot Capture(Layer area, bool checkForeign = false)
    {
        try
        {
            var members = Members(area);
            var ids = members.Select(m => m.Pid).ToHashSet();
            var windows = new List<Top>();
            bool success = EnumWindows((h, _) =>
            {
                try
                {
                    if (!IsWindowVisible(h)) return true;
                    if (GetWindowThreadProcessId(h, out int pid) == 0) return false;
                    if (!ids.Contains(pid))
                    {
                        // 其他任务的窗口可共存；作业外的应用或归属不明的弹窗不能视作已安全关闭。
                        return !checkForeign || Containment.InAnyJob(h, out var other) && other != area.Key ||
                            SessionShutdown.SignOutBlocker(h) == null;
                    }
                    if (!Layers.StartedByLayer(area, h)) return false;
                    var owner = GetWindow(h, 4);
                    windows.Add(new(h, pid, Containment.Instance(h), owner, owner == 0 ? Guid.Empty : Containment.Instance(owner)));
                    return true;
                }
                catch { return false; }
            }, 0);
            if (!success || !members.SequenceEqual(Members(area))) throw Changed();
            return new(members, windows.OrderBy(w => w.Handle).ToArray());
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        { throw Changed(); }
    }
}
