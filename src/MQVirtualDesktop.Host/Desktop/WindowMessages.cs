using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using static MQVirtualDesktop.DesktopWindows;

namespace MQVirtualDesktop;

/// <summary>仅对已复核的标准按钮和 Chromium 客户区使用同步限时消息，任何一次提交后均不回落。</summary>
static class WindowMessages
{
    internal static bool Supports(string op, string root, string hit, bool simple) =>
        op == "click" && simple && (hit.Equals("Button", StringComparison.OrdinalIgnoreCase) ||
            hit.StartsWith("WindowsForms10.BUTTON.", StringComparison.OrdinalIgnoreCase)) ||
        root is "Chrome_WidgetWin_1" or "Chrome_WidgetWin_0" &&
        hit is "Chrome_RenderWidgetHostHWND" or "Chrome_WidgetWin_1" or "Chrome_WidgetWin_0" &&
        (op is "mouse_move" or "scroll" || op == "click" && simple);

    public static bool TrySend(Layer layer, Point point, JsonObject q, Action guard, Action verifyObservation)
    {
        bool simple = (string?)q["button"] is null or "left" && (int?)q["count"] is null or 1 &&
            string.IsNullOrEmpty((string?)q["modifiers"]);
        var op = (string)q["op"]!;
        var hit = WindowFromPoint(point);
        var root = GetAncestor(hit, 2);
        if (hit == 0 || root == 0 || !IsWindowEnabled(hit) || !IsWindowEnabled(root) ||
            !Layers.StartedByLayer(layer, root) || !Layers.StartedByLayer(layer, hit) ||
            !VisibleIn(root, layer.Tile) || !VisibleIn(hit, layer.Tile))
            throw new InvalidOperationException(L.Get("OutsideTask"));
        var name = ClassOf(hit);
        if (!Supports(op, ClassOf(root), name, simple)) return false;
        SensitivePolicy.Check(layer, guard, point);
        var target = WindowAccess.Identify(root, layer).Target;
        var child = Containment.Instance(hit);
        Point client = point;
        if (!ScreenToClient(hit, ref client) || !GetClientRect(hit, out var rect) ||
            client.X < 0 || client.Y < 0 || client.X >= rect.Right || client.Y >= rect.Bottom) return false;
        nint Pack(Point p) => (nint)((p.X & 65535) | (p.Y << 16));
        void Check()
        {
            guard();
            if (WindowAccess.Verify(target, true) != root || WindowFromPoint(point) != hit ||
                !IsWindowEnabled(root) || !IsWindowEnabled(hit) || Containment.Instance(hit) != child ||
                !Layers.StartedByLayer(layer, hit) || Layers.Captured())
                throw new InvalidOperationException(L.Get("WindowChanged"));
        }
        void Send(uint message, nint param, nint location)
        {
            if (SendMessageTimeoutW(hit, message, param, location, 2 | 32, 1500, out _) == 0)
                throw new InvalidOperationException(L.Get("MessageUnknown"));
        }

        verifyObservation();
        Check();
        bool button = name.StartsWith("Button", StringComparison.OrdinalIgnoreCase) ||
            name.StartsWith("WindowsForms10.BUTTON.", StringComparison.OrdinalIgnoreCase);
        if (button && root == hit) return false;
        // 成对消息共用一次许可。撤销未提交的按下不能额外发出松开。
        layer.Actions.Sending();
        if (button)
        {
            Send(0xF5, 0, 0);
        }
        else if (op == "scroll")
        {
            string direction = (string?)q["direction"] ?? "down";
            int delta = (direction is "up" or "right" ? 120 : -120) * ((int?)q["amount"] ?? 3);
            // 滚轮使用屏幕坐标，悬停和按钮消息使用命中窗口的客户区坐标。
            Send(direction is "left" or "right" ? 0x020Eu : 0x020Au, delta << 16, Pack(point));
        }
        else if (op == "mouse_move") Send(0x0200, 0, Pack(client));
        else
        {
            SendPair(() => Send(0x0201, 1, Pack(client)),
                () => GetAncestor(hit, 2) == root && Containment.Instance(root) == target.Instance &&
                    Containment.Instance(hit) == child && Layers.StartedByLayer(layer, hit),
                () => Send(0x0202, 0, Pack(client)));
        }
        return true;
    }

    // 按下超时也可能已送达。只对原实例尝试一次配对松开，保留未知回执，绝不补发按下。
    internal static void SendPair(Action down, Func<bool> same, Action up)
    {
        try { down(); }
        catch
        {
            // 失败后的清理不能掩盖原提交结果。松开也不允许重试。
            try { if (same()) up(); } catch { }
            throw;
        }
        if (!same()) throw new InvalidOperationException(L.Get("MessageUnknown"));
        up();
    }

    [DllImport("user32.dll")] static extern bool ScreenToClient(nint window, ref Point point);
    [DllImport("user32.dll")] static extern bool GetClientRect(nint window, out RECT rect);
    [DllImport("user32.dll")] static extern nint SendMessageTimeoutW(nint window, uint message, nint w, nint l,
        uint flags, uint timeout, out nuint result);
}
