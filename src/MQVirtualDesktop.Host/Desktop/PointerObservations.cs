using System.Text.Json.Nodes;

namespace MQVirtualDesktop;

/// <summary>只保存有限的目标和显示几何。模型与人工使用独立的帧编号。换连接、接管或遮蔽时全部撤销。</summary>
sealed class PointerObservations
{
    internal sealed record Label(WindowTarget Window, ElementTarget Target, Rectangle Bounds)
    {
        public Point Center => new(Bounds.Left + Bounds.Width / 2, Bounds.Top + Bounds.Height / 2);
    }
    internal sealed record Observation(string Id, int Epoch, int Connection, int Layout, uint Dpi, long Expires,
        bool Manual, bool Explicit, Rectangle Region, int Zoom, FrameScene Scene, Label[] Labels, byte[]? Baseline);

    readonly Lock gate = new();
    int epoch;
    readonly Queue<Observation> frames = new();
    public int Epoch => Volatile.Read(ref epoch);

    internal void Clear()
    {
        lock (gate)
        {
            Interlocked.Increment(ref epoch);
            frames.Clear();
        }
    }

    public void Bind(JsonObject result, Layer layer, int expected, FrameScene scene, Rectangle region,
        int zoom = 1, bool manual = false, Label[]? labels = null, byte[]? baseline = null)
    {
        lock (gate)
        {
            if (expected != epoch || layer.Shielded && !manual) throw FrameScene.Stale();
            int life = manual ? 15000 : 90000;
            var frame = new Observation(Guid.NewGuid().ToString("N"), epoch, SessionLink.Connection, Layers.LayoutVersion,
                Layers.Dpi, Environment.TickCount64 + life, manual, manual || zoom != 1 || region != layer.Tile,
                region, zoom, scene, labels ?? [], baseline);
            if (frames.Count == 8) frames.Dequeue();
            frames.Enqueue(frame);
            result["observation"] = frame.Id;
            result["observationMs"] = life;
            result["zoom"] = zoom;
            result["dpi"] = frame.Dpi;
            result["sampledAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }
    }

    // 基线只供等待同一任务同一区域的变化。窗口本身可以变化，不把比较结果当作点击许可。
    public (Rectangle Region, byte[]? Baseline) Comparison(Layer layer, JsonObject request)
    {
        if ((string?)request["observation"] is not string id)
            return (DesktopWindows.RegionOf(layer.Tile, request), null);
        lock (gate)
        {
            var frame = frames.FirstOrDefault(f => f.Id == id && !f.Manual);
            if (frame?.Baseline == null || layer.Shielded || frame.Epoch != epoch || frame.Connection != SessionLink.Connection ||
                frame.Layout != Layers.LayoutVersion || frame.Dpi != Layers.Dpi || frame.Expires <= Environment.TickCount64 ||
                !layer.Tile.Contains(frame.Region) || request.ContainsKey("x") && DesktopWindows.RegionOf(layer.Tile, request) != frame.Region)
                throw FrameScene.Stale();
            return (frame.Region, frame.Baseline);
        }
    }

    internal static Point ToScreen(Rectangle tile, Rectangle region, int zoom, bool image, int x, int y)
    {
        if (!tile.Contains(region) || zoom is < 1 or > 4) throw FrameScene.Stale();
        var basis = image ? region : tile;
        int factor = image ? zoom : 1;
        if (x < 0 || x >= (long)basis.Width * factor) throw new ArgumentException(L.Format("Bounds", "x", basis.Width * factor - 1));
        if (y < 0 || y >= (long)basis.Height * factor) throw new ArgumentException(L.Format("Bounds", "y", basis.Height * factor - 1));
        var result = new Point(basis.X + x / factor, basis.Y + y / factor);
        if (!region.Contains(result)) throw FrameScene.Stale();
        return result;
    }

    public sealed class Goal(PointerObservations store, Layer layer, Observation frame, Label? label, bool image)
    {
        public Point Translate(int x, int y) => label?.Center ?? ToScreen(layer.Tile, frame.Region, frame.Zoom, image, x, y);

        public void Check(Point at, Action guard)
        {
            guard();
            if (store.Epoch != frame.Epoch || Environment.TickCount64 >= frame.Expires ||
                SessionLink.Connection != frame.Connection || Layers.LayoutVersion != frame.Layout || Layers.Dpi != frame.Dpi)
                throw FrameScene.Stale();
            frame.Scene.Require(layer, at);
            if (label != null)
            {
                void CheckWindow() { guard(); WindowAccess.Actionable(label.Window); }
                var current = layer.Reader.Read(label.Window, new()
                {
                    ["maxElements"] = ToolLimits.Elements, ["maxDepth"] = ToolLimits.Depth, ["maxTextChars"] = 0
                }, CheckWindow);
                if (!current["elements"]!.AsArray().OfType<JsonObject>().Any(node =>
                    Inspector.SameElement(node, label.Target) && node["bounds"] is JsonObject bounds &&
                    DesktopWindows.RegionOf(layer.Tile, bounds) == label.Bounds && (bool?)node["enabled"] == true &&
                    (bool?)node["offscreen"] == false && (bool?)node["password"] == false)) throw FrameScene.Stale();
                frame.Scene.Require(layer, at);
            }
            guard();
            if (store.Epoch != frame.Epoch || Environment.TickCount64 >= frame.Expires) throw FrameScene.Stale();
        }
    }

    public Goal Resolve(Layer layer, JsonObject q, bool manual)
    {
        lock (gate)
        {
            string? id = (string?)q["observation"];
            var frame = frames.LastOrDefault(f => f.Manual == manual && (id == null || f.Id == id));
            if (frame == null || id == null && frame.Explicit || Environment.TickCount64 >= frame.Expires)
                throw FrameScene.Stale();
            Label? label = null;
            if ((int?)q["label"] is int number)
            {
                if (number < 1 || number > frame.Labels.Length) throw FrameScene.Stale();
                label = frame.Labels[number - 1];
            }
            return new(this, layer, frame, label, (string?)q["space"] == "image");
        }
    }
}
