using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

using static MQVirtualDesktop.DesktopWindows;

namespace MQVirtualDesktop;

/// <summary>截图前后核对可见区域，遮蔽任务外窗口和未分配的像素。</summary>
static class ScreenCapture
{
    internal static string EncodeDesktop(Bitmap frame)
    {
        double scale = Math.Min(1, Math.Min(1920d / frame.Width, 1080d / frame.Height));
        using var reduced = scale < 1 ? new Bitmap(frame, Math.Max(1, (int)(frame.Width * scale)),
            Math.Max(1, (int)(frame.Height * scale))) : null;
        using var stream = new MemoryStream();
        (reduced ?? frame).Save(stream, ImageFormat.Jpeg);
        return Convert.ToBase64String(stream.GetBuffer(), 0, (int)stream.Length);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct CURSORINFO { public int cbSize; public int flags; public IntPtr hCursor; public Point pt; }

    [StructLayout(LayoutKind.Sequential)]
    struct ICONINFO { public bool fIcon; public int xHotspot; public int yHotspot; public IntPtr hbmMask; public IntPtr hbmColor; }

    internal static JsonObject Frame(Layer layer, string format, string? since, bool privateView, Action guard, Action? beforePublish = null)
    {
        long start = Environment.TickCount64;
        guard();
        int revision = layer.Frames.Revision;
        var region = format == "control" ? layer.Tile : Crop(layer);
        var size = FrameCache.SizeFor(region.Size, format);
        int epoch = layer.Observations.Epoch;
        var scene = format == "control" ? FrameScene.Read(layer) : null;
        byte[]? mask = null;
        Point? cursor = null;
        long captured = 0;
        using var shot = TileBitmap(layer, region, out _, pointer: false, privateView: privateView, guard: guard, preview: true, masked: visible =>
        {
            captured = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (scene != null) scene = scene.WithMask(Included(visible, region));
            mask = visible.GetRegionData()?.Data ?? throw new InvalidOperationException(L.Get("CaptureFailed"));
            Point? at = GetCursorPos(out var physical) && region.Contains(physical) ? physical : layer.Pointer;
            if (at is Point p && region.Contains(p) && visible.IsVisible(p.X - region.Left, p.Y - region.Top))
                cursor = new((p.X - region.Left) * size.Width / region.Width, (p.Y - region.Top) * size.Height / region.Height);
        });
        guard();
        beforePublish?.Invoke();
        var geometry = new FrameCache.Geometry(layer.Key, SessionLink.Connection, Layers.LayoutVersion, Layers.Dpi, region, size, mask!);
        var result = layer.Frames.Publish(format, revision, geometry, shot, since, cursor, captured);
        guard();
        result["x"] = region.Left - layer.Tile.Left;
        result["y"] = region.Top - layer.Tile.Top;
        result["captureMs"] = Environment.TickCount64 - start;
        if (scene != null) layer.Observations.Bind(result, layer, epoch, scene, region, manual: true);
        SessionLink.SawFrame();
        return result;
    }

    // 只读预览按本任务全部可见窗口取景。实际截图仍在采集前后复核遮挡。
    public static JsonObject Preview(Layer layer) => Capture(layer, Crop(layer));

    static Rectangle Crop(Layer layer)
    {
        using var visible = VisibleArea(layer);
        using var screen = Graphics.FromHwnd(IntPtr.Zero);
        var bounds = Rectangle.Intersect(layer.Tile, Rectangle.Ceiling(visible.GetBounds(screen)));
        return bounds.Width > 0 && bounds.Height > 0 ? bounds : layer.Tile;
    }

    static Rectangle[] Included(Region local, Rectangle region)
    {
        using var matrix = new System.Drawing.Drawing2D.Matrix();
        matrix.Translate(region.X, region.Y);
        var scans = local.GetRegionScans(matrix);
        if (scans.Length > 8192) throw new InvalidOperationException(L.Get("CaptureFailed"));
        return scans.Select(Rectangle.Round).ToArray();
    }

    public static JsonObject Capture(Layer layer, Rectangle? region = null, bool privateView = false,
        bool observe = false, int zoom = 1, PointerObservations.Label[]? labels = null, bool manual = false)
    {
        var tile = region ?? layer.Tile;
        if (zoom is < 1 or > 4 || (long)tile.Width * tile.Height * zoom * zoom > 16777216)
            throw new ArgumentException(L.Get("ZoomLimit"));
        int epoch = layer.Observations.Epoch;
        var scene = observe || manual ? FrameScene.Read(layer) : null;
        byte[]? baseline = null;
        using var bmp = TileBitmap(layer, tile, out var at, privateView: privateView,
            sample: observe && !manual && !privateView ? image => baseline = ScreenSettle.Fingerprint(image) : null, masked: visible =>
        {
            if (scene != null) scene = scene.WithMask(Included(visible, tile));
        });
        using var scaled = zoom == 1 ? null : Amplify(bmp, zoom);
        var image = scaled ?? bmp;
        var reply = new JsonObject
        {
            ["route"] = "in-place", ["width"] = image.Width, ["height"] = image.Height,
            ["x"] = tile.Left - layer.Tile.Left, ["y"] = tile.Top - layer.Tile.Top,
            ["cursor"] = at.X < 0 ? null : new JsonArray(at.X * zoom, at.Y * zoom)
        };
        if (scene != null)
        {
            PointerObservations.Label[]? marked = null;
            if (labels != null)
            {
                marked = labels.Where(label => tile.Contains(label.Center) &&
                    scene.Covers(label.Center, label.Window.Instance)).Take(ToolLimits.Labels).ToArray();
                reply["labels"] = Mark(image, marked, tile, zoom);
            }
            layer.Observations.Bind(reply, layer, epoch, scene, tile, zoom, manual, marked, baseline);
        }
        using var ms = new MemoryStream();
        image.Save(ms, ImageFormat.Png);
        reply["png"] = Convert.ToBase64String(ms.GetBuffer(), 0, (int)ms.Length);
        SessionLink.SawFrame();
        return reply;
    }

    static Bitmap Amplify(Bitmap source, int zoom)
    {
        var result = new Bitmap(source.Width * zoom, source.Height * zoom, PixelFormat.Format24bppRgb);
        try
        {
            using var g = Graphics.FromImage(result);
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;
            g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
            g.DrawImage(source, new Rectangle(Point.Empty, result.Size));
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    static JsonArray Mark(Bitmap image, PointerObservations.Label[] labels, Rectangle region, int zoom)
    {
        using var g = Graphics.FromImage(image);
        using var font = new Font("Segoe UI", 13, FontStyle.Bold, GraphicsUnit.Pixel);
        using var fill = new SolidBrush(Color.FromArgb(12, 67, 185));
        using var border = new Pen(Color.White, 1);
        var items = new JsonArray();
        foreach (var item in labels)
        {
            int n = items.Count + 1;
            int cx = (item.Center.X - region.Left) * zoom, cy = (item.Center.Y - region.Top) * zoom;
            var tag = new Rectangle(Math.Clamp(cx - 12, 0, Math.Max(0, image.Width - 25)),
                Math.Clamp(cy - 9, 0, Math.Max(0, image.Height - 19)), 24, 18);
            g.FillRectangle(fill, tag);
            g.DrawRectangle(border, tag);
            g.DrawString(n.ToString(System.Globalization.CultureInfo.InvariantCulture), font, Brushes.White, tag.X + (n < 10 ? 6 : 2), tag.Y);
            items.Add(new JsonObject { ["label"] = n, ["x"] = cx, ["y"] = cy, ["role"] = item.Target.Role });
        }
        return items;
    }

    internal static Bitmap TileBitmap(Layer layer, Rectangle tile, out Point at, bool pointer = true, bool privateView = false,
        Action<Region>? masked = null, Action<Bitmap>? sample = null, Action? guard = null, bool preview = false)
    {
        if (tile.Width <= 0 || tile.Height <= 0 || !layer.Tile.Contains(tile)) throw new ArgumentException(L.Get("IncompleteRegion"));
        guard ??= () => { };
        guard();
        using var visible = VisibleArea(layer);
        void Redact()
        {
            if (privateView) return;
            foreach (var region in SensitivePolicy.Check(layer, guard, preview: preview)) visible.Exclude(region);
        }
        Redact();
        using var frame = new Bitmap(tile.Width, tile.Height, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(frame))
        {
            g.CopyFromScreen(tile.Location, Point.Empty, tile.Size);
            at = pointer && sample == null ? DrawPointer(g, layer, tile) : new Point(-1, -1);
        }
        Redact();
        using var after = VisibleArea(layer);
        visible.Intersect(after);
        visible.Translate(-tile.X, -tile.Y);
        masked?.Invoke(visible);
        var bmp = new Bitmap(tile.Width, tile.Height, PixelFormat.Format24bppRgb);
        try
        {
            void CopyMasked()
            {
                using var output = Graphics.FromImage(bmp);
                output.Clear(Color.FromArgb(25, 35, 52));
                output.SetClip(visible, System.Drawing.Drawing2D.CombineMode.Replace);
                output.DrawImageUnscaled(frame, 0, 0);
            }
            CopyMasked();
            if (sample != null)
            {
                sample(bmp);
                if (pointer)
                {
                    using (var g = Graphics.FromImage(frame)) at = DrawPointer(g, layer, tile);
                    CopyMasked();
                }
            }
            if (!visible.IsVisible(at)) at = new Point(-1, -1);
            guard();
            return bmp;
        }
        catch { bmp.Dispose(); throw; }
    }

    // 其他进程的嵌入式窗口不会出现在顶层 Z 序中。只允许原进程或同一作业的可见子窗参与取景。
    static bool MaskChildren(Layer layer, nint parent, Region area)
    {
        int pid = RequirePid(parent);
        bool ok = true;
        EnumChildWindows(parent, (child, _) =>
        {
            try
            {
                if (!IsWindowVisible(child) || RequirePid(child) == pid || Layers.StartedByLayer(layer, child)) return true;
                if (!GetWindowRect(child, out var bounds)) return ok = false;
                if (bounds.Right > bounds.Left && bounds.Bottom > bounds.Top)
                    area.Exclude(Rectangle.FromLTRB(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom));
                return true;
            }
            catch { return ok = false; }
        }, 0);
        return ok && RequirePid(parent) == pid;
    }

    // 按 Z 序扣除遮挡，未归属区域不返回给调用方。
    static Region VisibleArea(Layer layer)
    {
        using var remaining = new Region(layer.Tile);
        var visible = new Region();
        visible.MakeEmpty();
        bool ok = EnumWindows((h, state) =>
        {
            try
            {
                if (!IsWindowVisible(h) || IsIconic(h) ||
                    DwmGetWindowAttribute(h, 14, out int cloaked, sizeof(int)) == 0 && cloaked != 0) return true;
                var rect = FrameOf(h);
                // 无法确定仍可见窗口的边界时拒绝采集，避免漏掉遮挡层。
                if (rect.IsEmpty && !GetWindowRect(h, out _) && IsWindowVisible(h)) return false;
                if (!rect.IntersectsWith(layer.Tile)) return true;
                if (Containment.InAnyJob(h, out var key) && key == layer.Key)
                {
                    if (!layer.Tile.Contains(rect)) return false;
                    using var area = new Region(rect);
                    if (!MaskChildren(layer, h, area)) return false;
                    area.Intersect(remaining);
                    visible.Union(area);
                }
                remaining.Exclude(rect);
                return true;
            }
            catch { return false; }
        }, 0);
        if (ok) return visible;
        visible.Dispose();
        throw new InvalidOperationException(L.Get("CaptureFailed"));
    }

    // 当前区域没有真实指针时显示该任务上次停留的位置。
    static Point DrawPointer(Graphics g, Layer layer, Rectangle tile)
    {
        var cursor = new CURSORINFO { cbSize = Marshal.SizeOf<CURSORINFO>() };
        var at = new Point(-1, -1);
        if (GetCursorInfo(ref cursor) && (cursor.flags & 1) != 0 && tile.Contains(cursor.pt) && GetIconInfo(cursor.hCursor, out var info))
        {
            try
            {
                var hdc = g.GetHdc();
                try { DrawIconEx(hdc, cursor.pt.X - tile.X - info.xHotspot, cursor.pt.Y - tile.Y - info.yHotspot, cursor.hCursor, 0, 0, 0, 0, 3); }
                finally { g.ReleaseHdc(hdc); }
            }
            finally
            {
                if (info.hbmMask != 0) DeleteObject(info.hbmMask);
                if (info.hbmColor != 0) DeleteObject(info.hbmColor);
            }
            at = new Point(cursor.pt.X - tile.X, cursor.pt.Y - tile.Y);
        }
        else if (layer.Pointer is { } left && tile.Contains(left))
        {
            at = new Point(left.X - tile.X, left.Y - tile.Y);
            Cursors.Arrow.Draw(g, new Rectangle(at, Cursors.Arrow.Size));
        }
        return at;
    }

    [DllImport("user32.dll")] static extern bool GetCursorInfo(ref CURSORINFO info);
    [DllImport("user32.dll")] static extern bool GetIconInfo(IntPtr icon, out ICONINFO info);
    [DllImport("user32.dll")] static extern bool DrawIconEx(IntPtr hdc, int x, int y, IntPtr icon, int cx, int cy, int step, IntPtr brush, int flags);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
}
