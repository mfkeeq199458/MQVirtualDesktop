using System.Runtime.InteropServices;
using static MQVirtualDesktop.DesktopWindows;

namespace MQVirtualDesktop;

/// <summary>只记目标的几何和实例。外部窗口只参与遮挡计算，不读取名称、路径或正文。</summary>
sealed class FrameScene
{
    internal sealed record Surface(nint Handle, Guid Instance, Rectangle Bounds, uint Dpi, nint Parent);
    internal sealed record Root(WindowTarget? Target, Surface Window, Surface[] Children);

    [DllImport("user32.dll")] static extern uint GetDpiForWindow(nint h);
    readonly Root[] roots;
    readonly Rectangle[]? mask;
    FrameScene(Root[] roots, Rectangle[]? mask) { this.roots = roots; this.mask = mask; }

    internal static InvalidOperationException Stale() => new(L.Get("OldFrame"));

    public static FrameScene Read(Layer layer)
    {
        var top = new List<(nint H, Rectangle Rect, bool Own)>();
        if (!EnumWindows((h, ignored) =>
        {
            try
            {
                if (!IsWindowVisible(h) || IsIconic(h) ||
                    DwmGetWindowAttribute(h, 14, out int cloak, sizeof(int)) == 0 && cloak != 0) return true;
                var rect = FrameOf(h);
                if (rect.IsEmpty && !GetWindowRect(h, out _) && IsWindowVisible(h)) return false;
                if (rect.IntersectsWith(layer.Tile)) top.Add((h, rect, Layers.StartedByLayer(layer, h)));
                return top.Count <= 512;
            }
            catch { return false; }
        }, 0)) throw Stale();
        var own = new List<Root>();
        int remaining = 2048;
        foreach (var (h, bounds, belongs) in top)
        {
            if (!belongs)
            {
                own.Add(new(null, new(0, Guid.Empty, Rectangle.Intersect(layer.Tile, bounds), 0, 0), []));
                continue;
            }
            var target = WindowAccess.Identify(h, layer).Target;
            var children = new List<Surface>();
            bool ok = true;
            EnumChildWindows(h, (child, _) =>
            {
                try
                {
                    if (!IsWindowVisible(child)) return true;
                    var area = FrameOf(child);
                    if (area.IsEmpty || !area.IntersectsWith(bounds)) return true;
                    if (--remaining < 0) return ok = false;
                    children.Add(new(child, Containment.Instance(child), area, GetDpiForWindow(child), GetAncestor(child, 1)));
                    return true;
                }
                catch { return ok = false; }
            }, 0);
            uint dpi = GetDpiForWindow(h);
            if (!ok || dpi == 0 || FrameOf(h) != bounds || WindowAccess.Verify(target, true) != h) throw Stale();
            own.Add(new(target, new(h, target.Instance, bounds, dpi, GetWindow(h, 4)), children.ToArray()));
        }
        return new(own.ToArray(), null);
    }

    public FrameScene WithMask(Rectangle[] included) => new(roots, included);

    internal static bool Same(Root old, Root now, Point at)
    {
        if (old.Window != now.Window || old.Target is not { } first || now.Target is not { } second ||
            first.Started != second.Started || first.Pid != second.Pid || first.Key != second.Key ||
            !first.Owners.SequenceEqual(second.Owners)) return false;
        return old.Children.Where(c => c.Bounds.Contains(at)).SequenceEqual(now.Children.Where(c => c.Bounds.Contains(at)));
    }

    Root? Top(Point at) => roots.FirstOrDefault(r => r.Window.Bounds.Contains(at));
    public bool Covers(Point point, Guid instance) =>
        Top(point)?.Target?.Instance == instance && (mask == null || mask.Any(r => r.Contains(point)));

    public void Require(Layer layer, Point point)
    {
        var then = Top(point);
        if (then?.Target == null || !Covers(point, then.Target.Instance)) throw Stale();
        var now = Read(layer);
        var current = now.Top(point);
        if (current == null || !Same(then, current, point)) throw Stale();
        var hit = WindowFromPoint(point);
        var root = WindowAccess.Verify(then.Target, true);
        WindowAccess.Actionable(then.Target);
        if (hit == 0 || GetAncestor(hit, 2) != root || !Layers.StartedByLayer(layer, hit) ||
            !IsWindowEnabled(hit) || hit != root && !then.Children.Any(c => c.Handle == hit &&
                c.Instance == Containment.Instance(hit) && c.Bounds.Contains(point))) throw Stale();
    }
}
