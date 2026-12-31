using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Point = System.Windows.Point;
using Pen = System.Windows.Media.Pen;
using Brushes = System.Windows.Media.Brushes;

namespace MQVirtualDesktop;

// 每个窗口只保留一个在途请求。连续静止后降低采样率，指针移动也恢复快速刷新。
sealed class PreviewRate(int activeMs = 67)
{
    // 状态轮询与取图共用判定，未激活的桌面不会发起被动取图。
    internal static string Hint(bool rotation, bool active, bool switching, bool busy) =>
        switching ? busy ? "WaitingForIdle" : "Switching" :
        rotation && !active ? "InactiveFrame" : "WaitingPreview";

    public const int MaxRetries = 3;
    int still, failures;
    public bool Accept(string kind)
    {
        if (kind == "retry") return ++failures <= MaxRetries;
        if (kind != "busy") failures = 0;
        return true;
    }
    public void Reset() => still = failures = 0;
    public TimeSpan Next(bool changed, long elapsedMs = 0)
    {
        still = changed ? 0 : Math.Min(12, still + 1);
        int period = still < 6 ? activeMs : still < 12 ? 200 : 500;
        return TimeSpan.FromMilliseconds(Math.Max(10, period - elapsedMs));
    }
}

/// <summary>一张不可变的已还原底图。指针只在显示层叠加，不会污染下一次增量合成。</summary>
sealed record PreviewImage(string Key, string Format, int Connection, int Version, string Id, long Number, long Captured,
    BitmapSource Pixels, Point? Cursor, string? Observation)
{
    public ImageSource WithPointer()
    {
        if (Cursor is not Point p) return Pixels;
        var rect = new Rect(0, 0, Pixels.PixelWidth, Pixels.PixelHeight);
        var scene = new DrawingGroup { ClipGeometry = new RectangleGeometry(rect) };
        using (var g = scene.Open())
        {
            g.DrawImage(Pixels, rect);
            var scale = Format == "thumb" ? .6 : 1.1;
            g.PushTransform(new TranslateTransform(p.X, p.Y));
            g.PushTransform(new ScaleTransform(scale, scale));
            g.DrawGeometry(Brushes.White, new Pen(Brushes.Black, 1.25),
                Geometry.Parse("M0,0 L0,17 L4,13 L7,20 L10,19 L7,12 L14,12 Z"));
            g.Pop();
            g.Pop();
        }
        var image = new DrawingImage(scene);
        image.Freeze();
        return image;
    }

    internal static PreviewImage Restore(JsonObject data, PreviewImage? prior)
    {
        var id = (string)data["frameId"]!;
        var key = (string)data["key"]!;
        int connection = (int)data["connection"]!, version = (int)data["version"]!;
        string format = (string)data["format"]!;
        int width = (int)data["width"]!, height = (int)data["height"]!;
        if (width < 1 || height < 1 || (long)width * height > 16777216 || !Guid.TryParseExact(id, "N", out _))
            throw new InvalidDataException(L.Get("CaptureFailed"));
        long number = (long?)data["capture"] ?? 0;
        bool sameView = prior != null && prior.Key == key && prior.Format == format && prior.Version == version &&
            prior.Connection == connection;
        if (number <= 0 || sameView && prior!.Number >= number) throw new InvalidDataException(L.Get("CaptureFailed"));
        bool matches = sameView && prior!.Pixels.PixelWidth == width && prior.Pixels.PixelHeight == height;
        BitmapSource bitmap;
        if ((string?)data["kind"] == "unchanged")
        {
            if (!matches || prior!.Id != id) throw new InvalidDataException(L.Get("CaptureFailed"));
            bitmap = prior.Pixels;
        }
        else
        {
            bool delta = (string?)data["kind"] == "delta";
            if (delta ? !matches || (string?)data["baseId"] != prior!.Id : (string?)data["kind"] != "full")
                throw new InvalidDataException(L.Get("CaptureFailed"));
            var decoded = DeskWindow.DecodeFrame((string)data["png"]!);
            var pixels = new FormatConvertedBitmap(decoded, PixelFormats.Bgr32, null, 0);
            pixels.Freeze();
            if (!delta)
            {
                if (pixels.PixelWidth != width || pixels.PixelHeight != height)
                    throw new InvalidDataException(L.Get("CaptureFailed"));
                bitmap = pixels;
            }
            else
            {
                int x = (int)data["left"]!, y = (int)data["top"]!;
                int w = pixels.PixelWidth, h = pixels.PixelHeight;
                if (x < 0 || y < 0 || x > width - w || y > height - h)
                    throw new InvalidDataException(L.Get("CaptureFailed"));
                var restored = new WriteableBitmap(prior!.Pixels);
                var bytes = new byte[checked(4 * w * h)];
                pixels.CopyPixels(bytes, 4 * w, 0);
                restored.WritePixels(new Int32Rect(x, y, w, h), bytes, 4 * w, 0);
                restored.Freeze();
                bitmap = restored;
            }
        }
        Point? cursor = data["cursor"] is JsonArray { Count: 2 } p ? new((int)p[0]!, (int)p[1]!) : null;
        return new(key, format, connection, version, id, number, (long)data["captured"]!, bitmap, cursor, (string?)data["observation"]);
    }

    // 多路缩略图完成时间不同。解码完毕后按同一份最新代理状态决定哪些帧还能显示。
    internal static int? PublicVersion(JsonObject status, string key, string launch, int connection)
    {
        if ((bool?)status["ok"] != true || (bool?)status["available"] != true ||
            (string?)status["launchId"] != launch || (int?)status["connection"] != connection ||
            status["tasks"] is not JsonArray tasks) return null;
        var row = tasks.SingleOrDefault(t => (string?)t?["key"] == key);
        return (bool?)row?["private"] == false && (bool?)row["manual"] == false &&
            (bool?)row["cleanupPending"] != true && row["cleanupError"] == null ? (int?)row["version"] : null;
    }

    public static (PreviewImage? Frame, string Kind) Read(AgentClient client, string key, string format,
        PreviewImage? previous, bool activate = false)
    {
        for (int attempt = 0; ; attempt++)
        {
            var data = client.Call(new() { ["op"] = "preview", ["key"] = key, ["format"] = format,
                ["since"] = previous?.Id, ["activate"] = activate }, responseTimeoutMs: activate || format == "control" ? 30000 : 9000);
            if ((bool?)data["ok"] != true) throw new IOException((string?)data["error"]);
            string kind = (string)data["kind"]!;
            if (kind is "busy" or "inactive" or "retry") return (null, kind);
            if ((string?)data["key"] != key || (string?)data["format"] != format) throw new IOException(L.Get("AgentInvalid"));
            try { return (Restore(data, previous), kind); }
            catch (InvalidDataException) when (attempt == 0 && previous != null)
            {
                // 只重新读取一次完整图。不会再次请求切换桌面或重新发送输入。
                previous = null;
                activate = false;
            }
        }
    }
}
