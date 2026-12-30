using System.Drawing;

namespace MQVirtualDesktop;

// 仅由模拟宿主提供。不能将工具参数直接反序列化为身份或窗口归属。
public sealed record SessionEvidence(int Main, int Child, int Parent, int AgentSession,
    bool CreatedHere, bool AgentPathVerified, bool AgentResponding)
{
    public bool Valid => Main > 0 && Child > 0 && Child != Main && Parent == Main
        && AgentSession == Child && CreatedHere && AgentPathVerified && AgentResponding;
}

public readonly record struct WindowIdentity(int Session, long Handle, int Pid, long Started, long Instance);
public sealed record WindowInfo(WindowIdentity Identity, Rectangle Bounds, string Title, bool Password = false);
public enum Outcome { NotExecuted, Confirmed, Unknown }
public enum NextStep { TryAlternative, Complete, Observe }

public static class InputPolicy
{
    public static NextStep Decide(Outcome result) => result switch
    {
        Outcome.NotExecuted => NextStep.TryAlternative,
        Outcome.Confirmed => NextStep.Complete,
        _ => NextStep.Observe
    };
}

// 连接对象由宿主按独立传输通道创建，同一进程可以持有多个通道。
public sealed class Connection(bool dedicated)
{
    internal bool Dedicated { get; } = dedicated;
}

public sealed class Client
{
    internal Client(Connection channel, Rectangle tile, long generation)
        => (Channel, Tile, Generation) = (channel, tile, generation);
    internal Connection Channel { get; }
    public Rectangle Tile { get; }
    public long Generation { get; }
}

public sealed class OfflineDesktop
{
    private sealed class Window(Client owner, WindowInfo info)
    {
        public Client Owner { get; } = owner;
        public WindowInfo Info { get; set; } = info;
        public Guid Reference { get; } = Guid.NewGuid();
        public string Text { get; set; } = "";
    }

    private readonly Lock gate = new();
    private readonly Dictionary<Connection, Client> clients = [];
    private readonly Dictionary<long, Window> windows = [];
    private readonly Dictionary<Client, string> clipboards = [];
    private readonly HashSet<Client> paused = [];
    private readonly List<Client> queue = [];
    private readonly SessionEvidence session;
    private readonly TimeProvider clock;
    private long generation;
    private bool exclusive;
    private bool stopped;
    private InputLease? active;

    public OfflineDesktop(SessionEvidence evidence, TimeProvider? time = null)
    {
        Require(evidence.Valid, "无法核实子会话");
        session = evidence;
        clock = time ?? TimeProvider.System;
    }

    private static void Require(bool condition, string reason)
    {
        if (!condition) throw new InvalidOperationException(reason);
    }

    private void Check(Client client)
    {
        Require(clients.GetValueOrDefault(client.Channel) == client, "任务已失效");
        Require(!stopped && !paused.Contains(client), "任务已暂停");
    }

    public void VerifySession(SessionEvidence current)
    {
        lock (gate)
        {
            if (current != session) stopped = true;
            Require(!stopped, "会话验证中断，需重新建立宿主");
        }
    }

    public void SetExclusive(bool value)
    {
        lock (gate)
        {
            Require(!stopped && clients.Count == 0, "仅空闲时允许切换");
            exclusive = value;
        }
    }

    public Client Connect(Connection channel)
    {
        lock (gate)
        {
            Require(!stopped && channel.Dedicated && !clients.ContainsKey(channel), "需要独立连接");
            Require(clients.Count < (exclusive ? 1 : 4), "区域已满");
            // 模拟 3240 × 2208 屏幕，底部预留 48 像素任务栏。
            var tile = exclusive ? new Rectangle(0, 0, 3240, 2160) :
                Enumerable.Range(0, 4).Select(i =>
                    new Rectangle(120 + i % 2 * 1560, 120 + i / 2 * 1020, 1440, 900))
                    .First(r => clients.Values.All(c => c.Tile != r));
            var client = new Client(channel, tile, ++generation);
            clients.Add(channel, client);
            return client;
        }
    }

    public void Pause(Client client)
    {
        lock (gate)
        {
            Require(clients.GetValueOrDefault(client.Channel) == client, "任务已失效");
            paused.Add(client);
            queue.Remove(client);
            // 正在执行的输入仍需释放，避免清理完成前交给下一任务。
        }
    }

    public void Release(Client client)
    {
        lock (gate)
        {
            Require(active?.Owner != client, "输入尚未释放");
            Pause(client);
            foreach (var key in windows.Where(p => p.Value.Owner == client).Select(p => p.Key).ToArray())
                windows.Remove(key);
            clients.Remove(client.Channel);
            clipboards.Remove(client);
            paused.Remove(client);
        }
    }

    public Point Translate(Client client, Point local)
    {
        lock (gate)
        {
            Check(client);
            var tile = client.Tile;
            Require((uint)local.X < tile.Width && (uint)local.Y < tile.Height, "坐标越界");
            return new(tile.X + local.X, tile.Y + local.Y);
        }
    }

    // 模拟代理报告窗口创建、移动或句柄复用。归属来自宿主，而非窗口标题。
    public void Observe(Client owner, WindowInfo info)
    {
        lock (gate)
        {
            Check(owner);
            var id = info.Identity;
            var prior = windows.GetValueOrDefault(id.Handle);
            if (id.Session != session.Child || id.Handle == 0 || id.Pid <= 0 ||
                id.Started <= 0 || id.Instance <= 0)
            {
                Pause(owner);
                if (prior != null) Pause(prior.Owner);
                throw new InvalidOperationException("窗口身份无效，相关区域已暂停");
            }
            if (prior?.Info.Identity == id)
                Require(prior.Owner == owner, "窗口已归属其他任务");
            var b = info.Bounds;
            var tile = owner.Tile;
            if (b.Width <= 0 || b.Height <= 0 || b.X < tile.X || b.Y < tile.Y ||
                (long)b.X + b.Width > tile.Right || (long)b.Y + b.Height > tile.Bottom)
            {
                windows.Remove(id.Handle);
                Pause(owner);
                throw new InvalidOperationException("窗口越界，区域已暂停");
            }
            if (prior?.Info.Identity == id) prior.Info = info;
            else windows[id.Handle] = new Window(owner, info);
        }
    }

    public void Destroy(WindowIdentity identity)
    {
        lock (gate)
            if (windows.GetValueOrDefault(identity.Handle)?.Info.Identity == identity)
                windows.Remove(identity.Handle);
    }

    public Guid Find(Client client, string title)
    {
        lock (gate)
        {
            Check(client);
            return windows.Values.Single(w => w.Owner == client && w.Info.Title == title).Reference;
        }
    }

    private Window Resolve(Client client, Guid reference)
    {
        Check(client);
        return windows.Values.SingleOrDefault(w => w.Owner == client && w.Reference == reference)
            ?? throw new InvalidOperationException("窗口引用无效");
    }

    public string Read(Client client, Guid reference)
    {
        lock (gate)
        {
            var window = Resolve(client, reference);
            Require(!window.Info.Password, "禁止读取密码");
            return window.Text;
        }
    }

    public string Clipboard(Client client)
    {
        lock (gate)
        {
            Check(client);
            return clipboards.GetValueOrDefault(client, "");
        }
    }

    public void SetClipboard(Client client, string text)
    {
        lock (gate)
        {
            Check(client);
            clipboards[client] = text;
        }
    }

    public sealed class InputLease : IDisposable
    {
        private readonly OfflineDesktop desktop;
        internal Client Owner { get; }
        internal long Start { get; }
        internal InputLease(OfflineDesktop desktop, Client owner)
            => (this.desktop, Owner, Start) = (desktop, owner, desktop.clock.GetTimestamp());
        public void Dispose()
        {
            lock (desktop.gate)
                if (desktop.active == this) desktop.active = null;
        }
    }

    public (long? Holder, TimeSpan Duration, long[] Waiting) Status()
    {
        lock (gate)
            return (active?.Owner.Generation, active == null ? TimeSpan.Zero : clock.GetElapsedTime(active.Start),
                queue.Select(c => c.Generation).ToArray());
    }

    public InputLease? RequestInput(Client client)
    {
        lock (gate)
        {
            Check(client);
            Require(active?.Owner != client, "不允许嵌套租约");
            if (!queue.Contains(client)) queue.Add(client);
            if (active != null || queue[0] != client) return null;
            queue.RemoveAt(0);
            return active = new InputLease(this, client);
        }
    }

    public void Append(Client client, InputLease lease, Guid reference, string text)
    {
        lock (gate)
        {
            Require(active != null && active == lease && active.Owner == client, "输入租约无效");
            Resolve(client, reference).Text += text;
        }
    }
}
