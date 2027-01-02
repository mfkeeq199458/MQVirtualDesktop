using System.Text.Json.Nodes;
using System.Windows.Media.Imaging;
using MQVirtualDesktop;

static class Frames
{
    static byte[] Pixels(BitmapSource source)
    {
        int stride = 4 * source.PixelWidth;
        var bytes = new byte[stride * source.PixelHeight];
        source.CopyPixels(bytes, stride, 0);
        return bytes;
    }

    public static void Run()
    {
        var gate = new Router.PreviewGate();
        if (!gate.TryEnter() || !gate.TryEnter()) throw new TestFailureException("共享帧未登记");
        var priority = Task.Run(() => gate.Prioritize(() => !gate.Active && !gate.TryEnter()));
        if (!SpinWait.SpinUntil(() =>
        {
            if (!gate.TryEnter()) return true;
            gate.Leave();
            return false;
        }, 2000)) throw new TestFailureException("管理操作未阻止新预览");
        gate.Leave();
        if (!gate.Active || priority.IsCompleted) throw new TestFailureException("共享预览尚未退出");
        gate.Leave();
        if (!priority.Wait(3000) || !priority.Result || !gate.TryEnter()) throw new TestFailureException("管理操作等待失败");
        try { gate.Prioritize(() => true, 0); throw new TestFailureException("未等待预览"); }
        catch (TimeoutException) { }
        gate.Leave();
        if (!gate.TryEnter()) throw new TestFailureException("超时后没有恢复预览");
        gate.Leave();

        using (var taskReader = new ReadWorker())
        using (var preview = new ReadWorker(previewOnly: true))
        {
            var target = new WindowTarget(0, 0, 0, Rectangle.Empty, "preview", Guid.Empty, []);
            int pid = (int)taskReader.Read(target, new(), () => { })["pid"]!;
            for (int i = 0; i <= 200; i++)
                if ((int)preview.Read(target, new() { ["_safety"] = true }, () => { })["pid"]! == pid)
                    throw new TestFailureException("预览和任务共用了读取进程");
            if (preview.Starts != 1) throw new TestFailureException("预览读取进程频繁重启");
            preview.Reset();
            if ((int)taskReader.Read(target, new(), () => { })["pid"]! != pid)
                throw new TestFailureException("重置预览影响了任务读取进程");
        }

        var rate = new PreviewRate();
        if (!rate.Accept("retry") || !rate.Accept("retry") || !rate.Accept("retry") || rate.Accept("retry") ||
            !rate.Accept("unchanged") || !rate.Accept("retry")) throw new TestFailureException("暂时失败保留帧次数错误");
        for (int i = 0; i < 12; i++) rate.Next(false);
        if (rate.Next(false).TotalMilliseconds != 500 || rate.Next(true).TotalMilliseconds != 67 ||
            new PreviewRate(33).Next(true, 100).TotalMilliseconds != 10)
            throw new TestFailureException("静止降频或活动恢复异常");
        using (var pixel = new Bitmap(1, 1))
        using (var png = new MemoryStream())
        {
            pixel.SetPixel(0, 0, Color.FromArgb(19, 123, 244));
            pixel.Save(png, System.Drawing.Imaging.ImageFormat.Png);
            var bytes = png.ToArray();
            if (VerificationImage.FirstPixel(bytes) != (19, 123, 244))
                throw new TestFailureException("单像素读回颜色不符");
            var negative = bytes.ToArray();
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(negative.AsSpan(33), -12);
            var oversized = bytes.ToArray();
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(oversized.AsSpan(33), int.MaxValue);
            foreach (var broken in new[] { bytes[..16], bytes[..^1], negative, oversized })
            {
                try { VerificationImage.FirstPixel(broken); }
                catch (InvalidDataException) { continue; }
                throw new TestFailureException("接受损坏的单像素样本");
            }
        }
        var task = new JsonObject { ["key"] = "original", ["private"] = false, ["manual"] = false, ["version"] = 4 };
        var status = new JsonObject { ["ok"] = true, ["available"] = true, ["launchId"] = "host", ["connection"] = 8,
            ["tasks"] = new JsonArray(task) };
        bool Displayable() => PreviewImage.PublicVersion(status, "original", "host", 8) == 4;
        if (!Displayable()) throw new TestFailureException("有效预览被拒绝");
        int? Ready() => Picture.ReadyVersion(status, "original", "host", 8);
        foreach (string phase in new[] { "scaling", "resizing" })
        {
            status[phase] = true;
            if (Ready() != null) throw new TestFailureException("调整布局期间继续取图");
            task["private"] = true;
            try { Ready(); throw new TestFailureException("调整期间忽略旧版 private 标志"); }
            catch (IOException) { }
            task["private"] = false;
            status.Remove(phase);
        }
        task["version"] = 5;
        if (Ready() != 5) throw new TestFailureException("调整后未取得新版本");
        task["version"] = 4;
        foreach (var (field, value) in new (string, JsonNode)[] { ("manual", true), ("private", true), ("cleanupPending", true), ("cleanupError", "failed"), ("version", 5), ("key", "next") })
        {
            var previous = task[field]?.DeepClone();
            task[field] = value;
            if (Displayable()) throw new TestFailureException("先返回的预览绕过了接管、隐私或任务复用检查");
            task[field] = previous;
        }
        if (PreviewImage.PublicVersion(status, "original", "host", 7) != null ||
            PreviewImage.PublicVersion(status, "original", "other", 8) != null) throw new TestFailureException("旧连接预览仍可用");
        status["available"] = false;
        if (Displayable()) throw new TestFailureException("断线后仍可显示迟到预览");
        using (var composite = new Bitmap(40, 40))
        {
            static Task<Bitmap?> Image(Size size, Color color)
            {
                var picture = new Bitmap(size.Width, size.Height);
                using (var g = Graphics.FromImage(picture)) g.Clear(color);
                return Task.FromResult<Bitmap?>(picture);
            }
            var main = new Rectangle(Point.Empty, composite.Size);
            var popup = new Rectangle(8, 12, 10, 10);
            var late = new TaskCompletionSource<Bitmap?>();
            if (DesktopProbe.Composite(composite, main, Color.Green, Image(main.Size, Color.Green)) != "marker" ||
                DesktopProbe.Composite(composite, popup, Color.Orange, Image(popup.Size, Color.Black)) != "blank" ||
                DesktopProbe.Composite(composite, popup, Color.Orange, Task.FromResult<Bitmap?>(null)) != "missing" ||
                DesktopProbe.Composite(composite, popup, Color.Orange, Task.FromException<Bitmap?>(new IOException())) != "missing" ||
                DesktopProbe.Composite(composite, popup, Color.Orange, late.Task, 0) != "timeout" ||
                DesktopProbe.Composite(composite, popup, Color.Orange, Image(popup.Size, Color.Orange)) != "marker")
                throw new TestFailureException("Win32 隐藏窗口采集状态错误");
            late.SetResult(new Bitmap(popup.Width, popup.Height));
            if (DesktopProbe.Compare(composite, new(10, 13), Color.Orange) != "marker" ||
                DesktopProbe.Compare(composite, new(25, 25), Color.Green) != "marker")
                throw new TestFailureException("隐藏桌面窗口未按层叠顺序合成");
        }
        using (var screen = new Bitmap(960, 540))
        {
            using var draw = Graphics.FromImage(screen);
            draw.Clear(Color.FromArgb(38, 153, 119));
            if (DesktopProbe.CompareRdp(screen, 1920, 1080) != "partial") throw new TestFailureException("单色不能证明 RDP 跟随");
            using var brush = new SolidBrush(Color.FromArgb(209, 121, 65));
            draw.FillRectangle(brush, 30, 40, 120, 70);
            if (DesktopProbe.CompareRdp(screen, 1920, 1080) != "marker") throw new TestFailureException("缩放后的主窗与弹窗标记未命中");
        }
        var tile = new Rectangle(-2560, -450, 2000, 1200);
        var crop = new Rectangle(-2200, -410, 300, 140);
        // 主机屏幕物理坐标先换成 WPF 局部单位。后台画面固定为 1440 × 900，分别验证上下和左右黑边。
        foreach (var (origin, scale) in new[] { (Point.Empty, 1d), (new Point(-2560, -450), 1.5) })
            foreach (var (dx, dy) in new[] { (0, 90), (105, 0) })
            {
                var view = new System.Windows.Size((1440 + dx * 2) / scale, (900 + dy * 2) / scale);
                Point? At(double x, double y) => Takeover.ToPixel(view, new(1440, 900),
                    new((x - origin.X) / scale, (y - origin.Y) / scale));
                int left = origin.X + dx, top = origin.Y + dy;
                foreach (int x in new[] { 0, 1439 })
                    foreach (int y in new[] { 0, 899 })
                        if (At(left + x + .5, top + y + .5) != new Point(x, y))
                            throw new TestFailureException("跨屏缩放后角点发生偏移");
                if (At(left - .5, top + 100) != null || At(left + 1440.5, top + 100) != null ||
                    At(left + 100, top - .5) != null || At(left + 100, top + 900.5) != null)
                    throw new TestFailureException("黑边映射到后台画面");
            }
        foreach (int zoom in new[] { 1, 2, 3, 4 })
        {
            if (PointerObservations.ToScreen(tile, crop, zoom, true, 0, 0) != crop.Location ||
                PointerObservations.ToScreen(tile, crop, zoom, true, 300 * zoom - 1, 140 * zoom - 1) != new Point(-1901, -271) ||
                PointerObservations.ToScreen(tile, crop, zoom, false, 360, 40) != crop.Location)
                throw new TestFailureException("裁剪坐标换算错误");
            try { PointerObservations.ToScreen(tile, crop, zoom, true, 300 * zoom, 139); throw new TestFailureException("黑边越界"); }
            catch (ArgumentException) { }
        }
        var instance = Guid.NewGuid();
        var taskWindow = new WindowTarget(1, 34, 400, tile, "task", instance, []);
        var surface = new FrameScene.Surface(1, instance, tile, 96, 0);
        var hit = new FrameScene.Surface(2, Guid.NewGuid(), crop, 96, 1);
        var scene = new FrameScene.Root(taskWindow, surface, [hit]);
        if (FrameScene.Same(scene, scene with { Window = surface with { Dpi = 144 } }, crop.Location) ||
            FrameScene.Same(scene, scene with { Children = [hit with { Instance = Guid.NewGuid() }] }, crop.Location) ||
            !FrameScene.Same(scene, scene with { Children = [hit with { Instance = Guid.NewGuid() }] }, tile.Location))
            throw new TestFailureException("窗口、DPI 或非目标动画复核错误");
        using var cache = new FrameCache();
        using var input = new Bitmap(960, 600);
        using (var g = Graphics.FromImage(input)) g.Clear(Color.White);
        var region = new Rectangle(-1850, -20, input.Width, input.Height);
        var geometry = new FrameCache.Geometry("task", 3, 5, 144, region, FrameCache.SizeFor(input.Size, "thumb"), [1, 2]);
        JsonObject Sample(string? since, FrameCache.Geometry? geometryOverride = null)
        {
            var reply = cache.Publish("thumb", cache.Revision, geometryOverride ?? geometry, input, since, new Point(37, 51));
            reply["key"] = geometry.Key;
            reply["version"] = 4;
            return reply;
        }
        var first = Sample(null);
        var initial = PreviewImage.Restore(first, null);
        var unchanged = Sample(initial.Id);
        if (cache.Encodes != 1 || unchanged.ContainsKey("png") || (int)unchanged["imageBytes"]! != 0 ||
            PreviewImage.Restore(unchanged, initial).Pixels != initial.Pixels)
            throw new TestFailureException("静止底图重复编码或传输");
        using (var g = Graphics.FromImage(input)) g.FillRectangle(Brushes.SteelBlue, 200, 50, 80, 250);
        var patch = Sample(initial.Id);
        var updated = PreviewImage.Restore(patch, initial);
        long number = (long)patch["capture"]!;
        var copy = cache.Share("thumb", number, initial.Id)!;
        if ((long?)copy["captured"] != updated.Captured || (string?)copy["png"] != (string?)patch["png"] ||
            (string?)copy["kind"] != "delta" || cache.Share("thumb", number, updated.Id)!.ContainsKey("png") ||
            cache.Share("control", number, null) != null || cache.Share("detail", number, null) != null ||
            cache.Share("thumb", number - 1, initial.Id) != null || cache.Encodes != 2)
            throw new TestFailureException("同一采集轮次的观察者没有按各自基线复用");
        if ((string?)patch["kind"] != "delta" || (int?)patch["left"] <= 0 ||
            (string?)Sample(initial.Id)["png"] != (string?)patch["png"] || cache.Encodes != 2)
            throw new TestFailureException("局部变化或跨观察者复用错误");
        if (cache.Share("thumb", number, initial.Id) != null) throw new TestFailureException("静止底图使用了旧采集时间");
        var recovered = PreviewImage.Restore(Sample("missing"), null);
        if (!Pixels(recovered.Pixels).SequenceEqual(Pixels(updated.Pixels))) throw new TestFailureException("增量还原与同帧底图不符");
        try { PreviewImage.Restore(first, recovered); throw new TestFailureException("旧完整图覆盖新图"); }
        catch (InvalidDataException) { }
        try { PreviewImage.Restore(patch, recovered); throw new TestFailureException("旧块覆盖当前图像"); }
        catch (InvalidDataException) { }
        var prior = updated.Id;
        foreach (var changed in new[] { geometry with { Mask = [1, 3] }, geometry with { Region = region with { X = -1800 } },
            geometry with { Dpi = 96 }, geometry with { Connection = 7 }, geometry with { Layout = 12 } })
        {
            var data = Sample(prior, changed);
            if ((string?)data["kind"] != "full") throw new TestFailureException("使用了过期底图");
            prior = (string)data["frameId"]!;
        }
        var old = cache.Revision;
        cache.Clear();
        var fresh = Sample(null);
        try { cache.Publish("thumb", old, geometry, input, null, null); throw new TestFailureException("旧捕获版本进入缓存"); }
        catch (InvalidOperationException e) when (e.Message == L.Get("TaskStopped")) { }
        if ((string?)Sample((string?)fresh["frameId"])["kind"] != "unchanged")
            throw new TestFailureException("迟到的旧捕获清空了新基线");
        Console.WriteLine("静止免编码、遮罩与 DPI 重置、变化块逐像素还原、乱序及迟到图像检查通过。");
    }
}
