using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Text.Json.Nodes;

namespace MQVirtualDesktop;

/// <summary>每种预览规格只保存当前已遮罩的底图，以及从前一版到当前版的一个变化块。</summary>
sealed class FrameCache : IDisposable
{
    internal sealed record Geometry(string Key, int Connection, int Layout, uint Dpi, Rectangle Region, Size Output, byte[] Mask)
    {
        public bool Compatible(Geometry other) => Key == other.Key && Connection == other.Connection && Layout == other.Layout &&
            Dpi == other.Dpi && Region == other.Region && Output == other.Output && Mask.AsSpan().SequenceEqual(other.Mask);
    }

    sealed class Frame(Geometry geometry, Bitmap bitmap, string? previous, Rectangle delta)
    {
        public readonly Geometry Geometry = geometry;
        public readonly Bitmap Bitmap = bitmap;
        public readonly string Id = Guid.NewGuid().ToString("N");
        public readonly string? Previous = previous;
        public readonly Rectangle Delta = delta;
        public string? FullPng, DeltaPng;
        public int FullBytes, DeltaBytes;
        public long Captured, Number;
        public Point? Cursor;
    }

    readonly Lock gate = new();
    readonly Dictionary<string, Frame> frames = [];
    int revision, published;
    long images, transferred, captures;
    public int Revision => Volatile.Read(ref revision);
    public long Encodes => Interlocked.Read(ref images);
    public long Transferred => Interlocked.Read(ref transferred);

    public void Clear()
    {
        Interlocked.Increment(ref revision);
        if (!gate.TryEnter())
        {
            ThreadPool.QueueUserWorkItem(_ => { lock (gate) if (published != Revision) Drop(); });
            return;
        }
        try { if (published != Revision) Drop(); }
        finally { gate.Exit(); }
    }
    void Drop()
    {
        foreach (var frame in frames.Values) frame.Bitmap.Dispose();
        frames.Clear();
    }
    public void Dispose() { lock (gate) { Interlocked.Increment(ref revision); Drop(); } }

    internal static Size SizeFor(Size source, string format)
    {
        var maximum = format switch
        {
            "thumb" => new Size(384, 240), "detail" => new Size(1600, 1080),
            "control" => source, _ => throw new ArgumentException(L.Get("InvalidToolArgs"))
        };
        double scale = Math.Min(1, Math.Min((double)maximum.Width / source.Width, (double)maximum.Height / source.Height));
        return new(Math.Max(1, (int)Math.Round(source.Width * scale)), Math.Max(1, (int)Math.Round(source.Height * scale)));
    }

    internal static Bitmap Resize(Bitmap masked, Size size)
    {
        var result = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppRgb);
        try
        {
            using var g = Graphics.FromImage(result);
            g.CompositingMode = CompositingMode.SourceCopy;
            if (size == masked.Size) g.DrawImageUnscaled(masked, 0, 0);
            else
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                using var config = new ImageAttributes();
                config.SetWrapMode(WrapMode.TileFlipXY);
                g.DrawImage(masked, new(Point.Empty, size), 0, 0, masked.Width, masked.Height, GraphicsUnit.Pixel, config);
            }
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    internal static unsafe Rectangle Difference(Bitmap before, Bitmap after)
    {
        var bounds = new Rectangle(Point.Empty, after.Size);
        if (before.Size != after.Size) return bounds;
        var a = before.LockBits(bounds, ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
        try
        {
            var b = after.LockBits(bounds, ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
            try
            {
                int left = bounds.Width, top = bounds.Height, right = -1, bottom = -1;
                for (int y = 0; y < bounds.Height; y++)
                {
                    var first = new ReadOnlySpan<int>((byte*)a.Scan0 + y * a.Stride, bounds.Width);
                    var second = new ReadOnlySpan<int>((byte*)b.Scan0 + y * b.Stride, bounds.Width);
                    if (first.SequenceEqual(second)) continue;
                    top = Math.Min(top, y);
                    bottom = y;
                    for (int x = 0; x < left; x++) if (first[x] != second[x]) { left = x; break; }
                    for (int x = bounds.Width - 1; x > right; x--) if (first[x] != second[x]) { right = x; break; }
                }
                return right < left ? Rectangle.Empty : Rectangle.FromLTRB(left, top, right + 1, bottom + 1);
            }
            finally { after.UnlockBits(b); }
        }
        finally { before.UnlockBits(a); }
    }

    string Encode(Frame frame, bool delta, out int count)
    {
        if ((delta ? frame.DeltaPng : frame.FullPng) is { } png)
        {
            count = delta ? frame.DeltaBytes : frame.FullBytes;
            return png;
        }
        using var part = delta ? frame.Bitmap.Clone(frame.Delta, PixelFormat.Format32bppRgb) : null;
        using var stream = new MemoryStream();
        (part ?? frame.Bitmap).Save(stream, ImageFormat.Png);
        count = checked((int)stream.Length);
        var encoded = Convert.ToBase64String(stream.GetBuffer(), 0, count);
        // 高噪声图仍可传输，不长期持有大字符串。
        if (count <= 4 * 1024 * 1024)
        {
            if (delta) { frame.DeltaBytes = count; frame.DeltaPng = encoded; }
            else { frame.FullBytes = count; frame.FullPng = encoded; }
        }
        Interlocked.Increment(ref images);
        return encoded;
    }

    JsonObject Reply(string format, Frame current, string? since)
    {
        var reply = new JsonObject
        {
            ["kind"] = "unchanged", ["frameId"] = current.Id, ["format"] = format,
            ["width"] = current.Bitmap.Width, ["height"] = current.Bitmap.Height,
            ["cursor"] = current.Cursor is Point pt ? new JsonArray(pt.X, pt.Y) : null,
            ["captured"] = current.Captured, ["capture"] = current.Number, ["connection"] = current.Geometry.Connection
        };
        int bytes = 0;
        if (current.Id != since)
        {
            bool delta = since != null && since == current.Previous;
            reply["kind"] = delta ? "delta" : "full";
            if (delta)
            {
                reply["baseId"] = since;
                reply["left"] = current.Delta.Left;
                reply["top"] = current.Delta.Top;
            }
            reply["png"] = Encode(current, delta, out bytes);
        }
        reply["encodes"] = Encodes;
        reply["imageBytes"] = bytes;
        reply["totalBytes"] = Interlocked.Add(ref transferred, bytes);
        return reply;
    }

    // 只允许同一轮已经排队的只读观察者共享。各自按基线选取完整图、变化块或无图响应。
    public JsonObject? Share(string format, long number, string? since)
    {
        if (format is not ("thumb" or "detail")) return null;
        lock (gate)
        {
            if (published != Revision || !frames.TryGetValue(format, out var frame) || frame.Number != number) return null;
            var reply = Reply(format, frame, since);
            return published == Revision ? reply : null;
        }
    }

    public JsonObject Publish(string format, int expected, Geometry geometry, Bitmap masked, string? since, Point? cursor,
        long? captured = null)
    {
        lock (gate)
        {
            Bitmap? next = null;
            try
            {
                if (Revision != expected || SizeFor(masked.Size, format) != geometry.Output || masked.Size != geometry.Region.Size)
                    throw new InvalidOperationException(L.Get("TaskStopped"));
                if (published != expected) { Drop(); published = expected; }
                next = Resize(masked, geometry.Output);
                frames.TryGetValue(format, out var last);
                var full = new Rectangle(Point.Empty, next.Size);
                var changed = last != null && geometry.Compatible(last.Geometry) ? Difference(last.Bitmap, next) : full;
                var current = changed.IsEmpty ? last! : new Frame(geometry, next, changed == full ? null : last?.Id, changed);
                current.Captured = captured ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                current.Number = ++captures;
                current.Cursor = cursor;
                var reply = Reply(format, current, since);
                if (Revision != expected) throw new InvalidOperationException(L.Get("TaskStopped"));
                if (current != last)
                {
                    frames[format] = current;
                    next = null;
                    last?.Bitmap.Dispose();
                }
                return reply;
            }
            finally
            {
                next?.Dispose();
                // 旧采集可能在新代次已经发布后才拿到锁。只丢弃缓存中实际过期的代次。
                if (published != Revision) Drop();
            }
        }
    }
}
