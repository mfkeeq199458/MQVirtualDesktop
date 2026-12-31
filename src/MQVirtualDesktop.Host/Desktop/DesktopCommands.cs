using System.Text.Json.Nodes;
using static MQVirtualDesktop.DesktopWindows;

namespace MQVirtualDesktop;

/// <summary>在绑定区域内执行。坐标只转换一次，真实输入前重新核对窗口归属。</summary>
static class DesktopCommands
{
    public static JsonObject Handle(Layer layer, JsonObject q, Action guard, bool manual = false, Action<int>? launched = null)
    {
        var op = (string)q["op"]!;
        if (op is "clipboard_read" or "clipboard_write")
            SensitivePolicy.Check(layer, guard);
        switch (op)
        {
            case "launch":
                return layer.Run(() =>
                {
                    guard();
                    var (pid, note, state, active) = (string?)q["folder"] is string path
                        ? LayerLauncher.Launch(layer, Application.ExecutablePath, FolderWindow.Arguments(path, layer.Key), guard, launched)
                        : LayerLauncher.Launch(layer, (string)q["command"]!, (string?)q["args"] ?? "", guard, launched);
                    return new JsonObject { ["pid"] = pid, ["note"] = note, ["route"] = "in-place",
                        ["windowState"] = state, ["activeProcesses"] = active };
                });
            case "clipboard_read": return Layers.Clipboard(layer, null, guard);
            case "clipboard_write": return Layers.Clipboard(layer, (string)q["text"]!, guard);
        }

        long deadline = Environment.TickCount64 + 39000;
        int interval = (int?)q["intervalMs"] ?? 8;
        if (op == "type") Input.CheckBudget((string)q["text"]!, interval, deadline - Environment.TickCount64);
        var tile = layer.Tile;
        var goal = op is "click" or "mouse_move" or "drag" or "scroll" ? layer.Observations.Resolve(layer, q, manual) : null;
        var at = op is "click" or "mouse_move" or "scroll" ? goal!.Translate((int?)q["x"] ?? 0, (int?)q["y"] ?? 0) : default;
        var path = op == "drag" ? q["path"]!.AsArray().Select(p => goal!.Translate((int)p![0]!, (int)p[1]!)).ToList() : null;
        var keys = op == "key" ? Input.ParseKeys((string)q["keys"]!) : null;

        // 等待输入权时也可能丢失菜单，必须在真正发送前再检查一次。
        Rectangle? lost = null;
        void CheckMenu()
        {
            lost ??= Layers.TakeLostMenu(layer.Key);
            if (lost is not { } area) return;
            bool menuKey = keys?.Any(chord => chord.Any(vk => vk is 0x09 or 0x0D or >= 0x20 and <= 0x28)) == true;
            if (menuKey || op == "click" && (area.IsEmpty || area.Contains(at)))
                throw new InvalidOperationException(L.Format("MenuRefused", L.Get("MenuClosed")));
        }

        Bitmap Sample(Action pending) => Layers.Visit(layer, pending, () => layer.Run(() =>
            ScreenCapture.TileBitmap(layer, layer.Tile, out _, pointer: false, guard: pending)));
        byte[]? baseline = null;
        if (op == "scroll" && (bool?)q["waitStable"] == true)
        {
            using var before = Sample(guard);
            baseline = ScreenSettle.Fingerprint(before);
        }
        bool sent = false;
        int? submitted = null;
        if (!manual && op is "click" or "mouse_move" or "scroll" && (string?)q["input"] != "real")
        {
            if ((string?)q["input"] is not (null or "auto" or "message")) throw new ArgumentException(L.Get("ClickMode"));
            sent = Layers.Message(layer, guard, () =>
            {
                guard();
                CheckMenu();
                return WindowMessages.TrySend(layer, at, q, guard, () => goal!.Check(at, guard));
            });
            if (!sent && (string?)q["input"] == "message") throw new InvalidOperationException(L.Get("MessageUnsupported"));
        }

        // 仅在尚未发出消息时申请输入权。超时和结果不明的消息都不会进入这里。
        if (!sent) Layers.Run(layer, guard, () =>
        {
            CheckMenu();
            bool startChecked = false;
            List<Rectangle>? protectedAreas = null;
            void CheckPointer(Point point)
            {
                guard();
                // 首击或滚动后即使原窗口和命中控件没变，也可能已经出现需要本人决定的界面。
                if (!manual && startChecked && op is "click" or "scroll")
                    SensitivePolicy.Check(layer, guard, point);
                if (path != null && protectedAreas is { Count: > 0 } && protectedAreas.Any(area => area.Contains(point)))
                    SensitivePolicy.Stop(layer);
                if (path == null || !startChecked) goal!.Check(point, guard);
                startChecked = true;
                var hit = WindowFromPoint(point);
                var root = GetAncestor(hit, 2);
                if (!tile.Contains(point) || hit == 0 || root == 0 || !Layers.StartedByLayer(layer, hit) ||
                    !Layers.StartedByLayer(layer, root) || !VisibleIn(root, tile))
                    throw new InvalidOperationException(L.Get("OutsideTask"));
            }
            if (!manual && (path != null || op is "click" or "mouse_move" or "scroll"))
                protectedAreas = SensitivePolicy.Check(layer, guard, path?[0] ?? at);
            if (path != null)
            {
                foreach (var point in path) CheckPointer(point);
                startChecked = false;
            }
            else if (op is "click" or "mouse_move" or "scroll") CheckPointer(at);

            switch (op)
            {
                case "mouse_move": Input.Move(at.X, at.Y); break;
                case "click":
                    Input.Click(at.X, at.Y, (string?)q["button"] ?? "left", (int?)q["count"] ?? 1, (string?)q["modifiers"], CheckPointer);
                    break;
                case "drag": Input.Drag(path!, (string?)q["button"] ?? "left", (string?)q["modifiers"], CheckPointer); break;
                case "scroll": Input.Scroll(at.X, at.Y, (string?)q["direction"] ?? "down", (int?)q["amount"] ?? 3, CheckPointer); break;
                case "key": Input.Keys(keys!, () => Layers.VerifyPaste(layer, guard)); break;
                case "type":
                    submitted = Input.Type((string)q["text"]!, interval, deadline, manual ? null : layer.Actions.Typed, guard);
                    break;
                default: throw new ArgumentException(L.Get("UnknownOperation") + op);
            }
            return true;
        }, typing: op == "type", manual: manual);
        var result = new JsonObject { ["route"] = sent ? "message" : "real" };
        if (submitted != null)
        {
            result["submitted"] = submitted;
            result["deliveryVerified"] = false;
        }
        if (lost != null) result["notice"] = L.Format("MenuNotice", L.Get("MenuClosed"));
        if (op == "scroll" && (bool?)q["waitStable"] == true)
        {
            // 滚动已经发出。即使观察失败也必须保留提交结果。
            try
            {
                result["settle"] = ScreenSettle.Wait(Sample, 1500, guard, baseline, waitForChange: true);
            }
            catch (Exception ex) when (ex is not (AreaConflictException or WorkspaceChangedException))
            {
                guard();
                result["settle"] = new JsonObject { ["stable"] = null, ["state"] = "capture_failed", ["notice"] = L.Get("StableUnavailable") };
            }
        }
        return result;
    }
}
