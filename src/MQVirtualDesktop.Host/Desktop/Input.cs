using System.Globalization;
using System.Text;
using System.Runtime.InteropServices;
using static MQVirtualDesktop.DesktopWindows;

namespace MQVirtualDesktop;

/// <summary>仅在子会话内持有输入权时调用。按键和拖动失败时释放已按下的键钮。</summary>
static class Input
{
    const uint MOVE = 0x1, ABSOLUTE = 0x8000, VIRTUALDESK = 0x4000, WHEEL = 0x800, HWHEEL = 0x1000;
    const uint KEYUP = 0x2, EXTENDED = 0x1, UNICODE = 0x4;

    static readonly Dictionary<string, (uint down, uint up)> Buttons = new()
    {
        ["left"] = (0x2, 0x4), ["right"] = (0x8, 0x10), ["middle"] = (0x20, 0x40),
    };

    static readonly Dictionary<string, ushort> Vk = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ctrl"] = 0x11, ["control"] = 0x11, ["alt"] = 0x12, ["shift"] = 0x10, ["win"] = 0x5B, ["cmd"] = 0x5B, ["super"] = 0x5B,
        ["enter"] = 0x0D, ["return"] = 0x0D, ["tab"] = 0x09, ["esc"] = 0x1B, ["escape"] = 0x1B, ["space"] = 0x20,
        ["backspace"] = 0x08, ["delete"] = 0x2E, ["del"] = 0x2E, ["insert"] = 0x2D, ["home"] = 0x24, ["end"] = 0x23,
        ["pageup"] = 0x21, ["pagedown"] = 0x22, ["left"] = 0x25, ["up"] = 0x26, ["right"] = 0x27, ["down"] = 0x28,
        ["capslock"] = 0x14, ["printscreen"] = 0x2C, ["menu"] = 0x5D, ["plus"] = 0xBB, ["minus"] = 0xBD,
    };

    // 每次按下前复查焦点，释放按键不受暂停限制。
    [ThreadStatic] public static Action? KeyGuard;
    [ThreadStatic] public static Action? Submitting;

    static readonly HashSet<ushort> ExtendedKeys = [0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28, 0x2D, 0x2E, 0x5B, 0x5C, 0x5D, 0x2C];

    public static void Move(int x, int y)
    {
        var vs = SystemInformation.VirtualScreen;
        var nx = (int)Math.Round((x - vs.Left) * 65535.0 / Math.Max(1, vs.Width - 1));
        var ny = (int)Math.Round((y - vs.Top) * 65535.0 / Math.Max(1, vs.Height - 1));
        Mouse(nx, ny, 0, MOVE | ABSOLUTE | VIRTUALDESK);
    }

    static void CheckCursor(Point expected, Action<Point> check)
    {
        if (!GetCursorPos(out var actual) || actual != expected) throw new InvalidOperationException(L.Get("OutsideTask"));
        check(actual);
    }

    public static void Click(int x, int y, string button, int count, string? modifiers, Action<Point> check)
    {
        var b = Buttons[button];
        Move(x, y);
        Thread.Sleep(30);
        WithModifiers(modifiers, () =>
        {
            for (var i = 0; i < count; i++)
            {
                CheckCursor(new(x, y), check);
                Hold(1, _ => Mouse(0, 0, 0, b.down), () => Thread.Sleep(25), _ => Mouse(0, 0, 0, b.up));
                if (i + 1 < count) Thread.Sleep(60);
            }
        });
    }

    // 拖动中即使暂停、断线或越界也要抬起鼠标。
    public static void Drag(List<Point> path, string button, string? modifiers, Action<Point> check)
    {
        var b = Buttons[button];
        Move(path[0].X, path[0].Y);
        Thread.Sleep(60);
        WithModifiers(modifiers, () =>
        {
            CheckCursor(path[0], check);
            Hold(1, _ => Mouse(0, 0, 0, b.down), () =>
            {
                Thread.Sleep(120);
                for (var i = 1; i < path.Count; i++)
                {
                    Point from = path[i - 1], to = path[i];
                    var steps = Math.Clamp((int)(Math.Sqrt(Math.Pow(to.X - from.X, 2) + Math.Pow(to.Y - from.Y, 2)) / 12), 8, 80);
                    for (var s = 1; s <= steps; s++)
                    {
                        var next = new Point(from.X + (to.X - from.X) * s / steps, from.Y + (to.Y - from.Y) * s / steps);
                        check(next);
                        Move(next.X, next.Y);
                        Thread.Sleep(10);
                    }
                }
                // 留出目标窗口识别悬停的时间。
                Thread.Sleep(250);
                CheckCursor(path[^1], check);
            }, _ => Mouse(0, 0, 0, b.up));
        });
    }

    public static void Scroll(int x, int y, string direction, int amount, Action<Point> check)
    {
        Move(x, y);
        Thread.Sleep(30);
        for (var i = 0; i < amount; i++)
        {
            CheckCursor(new(x, y), check);
            switch (direction)
            {
                case "up": Mouse(0, 0, 120, WHEEL); break;
                case "down": Mouse(0, 0, -120, WHEEL); break;
                case "left": Mouse(0, 0, -120, HWHEEL); break;
                case "right": Mouse(0, 0, 120, HWHEEL); break;
                default: throw new ArgumentException(L.Get("InvalidDirection"));
            }
            Thread.Sleep(15);
        }
    }

    // 先解析整段组合键，避免前半段已经提交才发现后面有非法按键。
    public static List<ushort[]> ParseKeys(string keys)
    {
        var chords = keys.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (chords.Length == 0 || keys.Any(char.IsControl)) throw new ArgumentException(L.Get("InvalidToolArgs"));
        var result = new List<ushort[]>(chords.Length);
        int presses = 0;
        foreach (var chord in chords)
        {
            var vks = chord.Split('+').Select(Resolve).ToArray();
            presses += vks.Length;
            if (presses > 256) throw new ArgumentException(L.Get("TooManyKeys"));
            if (vks.Distinct().Count() != vks.Length) throw new ArgumentException(L.Get("InvalidToolArgs"));
            bool alt = vks.Contains((ushort)0x12), ctrl = vks.Contains((ushort)0x11);
            if (vks.Any(k => k is 0x5B or 0x5C or 0x2C) || alt && vks.Contains((ushort)0x09) ||
                (alt || ctrl) && vks.Contains((ushort)0x1B) || ctrl && alt && vks.Any(k => k is 0x2E or 0x23))
                throw new ArgumentException(L.Format("GlobalShortcut", chord));
            result.Add(vks);
        }
        return result;
    }

    internal static bool Paste(ReadOnlySpan<ushort> down, ushort key) =>
        key == 'V' && down.Contains((ushort)0x11) || key == 0x2D && down.Contains((ushort)0x10);

    public static void Keys(List<ushort[]> chords, Action verifyPaste)
    {
        foreach (var vks in chords)
        {
            WithKeys(vks, () => Thread.Sleep(25), verifyPaste);
            Thread.Sleep(30);
        }
    }

    [DllImport("imm32.dll")] static extern nint ImmGetContext(nint window);
    [DllImport("imm32.dll")] static extern bool ImmReleaseContext(nint window, nint context);
    [DllImport("imm32.dll")] static extern int ImmGetCompositionStringW(nint context, int what, nint buffer, int size);
    [DllImport("imm32.dll")] static extern uint ImmGetCandidateListCountW(nint context, out uint lists);
    [DllImport("user32.dll")] static extern nint GetKeyboardLayout(uint thread);

    public static nint CheckIme(nint focus, uint? consoleThread = null)
    {
        uint thread = consoleThread ?? GetWindowThreadProcessId(focus, out _);
        var layout = thread == 0 ? 0 : GetKeyboardLayout(thread);
        if (layout == 0) throw new InvalidOperationException(L.Get("ImeBusy"));
        var context = ImmGetContext(focus);
        if (context == 0) return layout;
        try
        {
            int composing = ImmGetCompositionStringW(context, 8, 0, 0);
            uint bytes = ImmGetCandidateListCountW(context, out uint count);
            if (ImeBusy(composing, bytes, count))
                throw new InvalidOperationException(L.Get("ImeBusy"));
        }
        finally { ImmReleaseContext(focus, context); }
        return layout;
    }

    // IMM_ERROR_NODATA (-1) 表示没有组合串。未知错误、正在组合或候选列表均停写。
    internal static bool ImeBusy(int composing, uint bytes, uint count) =>
        composing is not (0 or -1) || bytes != 0 || count != 0;

    internal static int[] CheckBudget(string text, int interval, long remaining)
    {
        var starts = StringInfo.ParseCombiningCharacters(text.ReplaceLineEndings("\n"));
        if (interval is < 0 or > ToolLimits.CharacterDelayMs || remaining <= (long)(starts.Length - 1) * interval + 120)
            throw new InvalidOperationException(L.Get("TypingBudget"));
        return starts;
    }

    public static int Type(string text, int interval, long deadline, Action<int>? progress, Action pending)
    {
        var events = new INPUT[4];
        return TypeScalars(text, interval, deadline, progress, rune =>
        {
            // 换行和制表符也按一次按下、一次松开打包。代理对的两组事件不分开排队。
            bool special = rune.Value is '\n' or '\t';
            int length = special ? 1 : rune.Utf16SequenceLength;
            Span<char> units = stackalloc char[2];
            if (!special) rune.EncodeToUtf16(units);
            for (int i = 0; i < length; i++)
            {
                ushort vk = special ? rune.Value == '\n' ? (ushort)0x0D : (ushort)0x09 : (ushort)0;
                events[2 * i] = new INPUT { type = 1, ki = new KEYBDINPUT
                {
                    wVk = vk, wScan = special ? (ushort)MapVirtualKey(vk, 0) : units[i], dwFlags = special ? 0 : UNICODE
                } };
                events[2 * i + 1] = events[2 * i];
                events[2 * i + 1].ki.dwFlags |= KEYUP;
            }
            Submitting?.Invoke();
            uint sent = SendInput((uint)(2 * length), events, Marshal.SizeOf<INPUT>());
            if (sent != 2 * length)
            {
                int code = Marshal.GetLastWin32Error();
                var blocked = new InvalidOperationException(L.Format("InputBlocked", code));
                if ((sent & 1) != 0) Release(1, _ => Send(events[sent]), blocked);
                throw blocked;
            }
        }, pending);
    }

    internal static int TypeScalars(string text, int interval, long deadline, Action<int>? progress, Action<Rune> submit, Action? pending = null)
    {
        text = text.ReplaceLineEndings("\n");
        var groups = CheckBudget(text, interval, deadline - Environment.TickCount64);
        int submitted = 0, index = 0, offset = 0;
        long next = 0;
        try
        {
            foreach (var rune in text.EnumerateRunes())
            {
                if (index < groups.Length && groups[index] == offset)
                {
                    while (Environment.TickCount64 < next)
                    {
                        // 字间等待只核实是否取消。每次发送前再检查实际焦点与输入法。
                        pending?.Invoke();
                        Thread.Sleep((int)Math.Clamp(next - Environment.TickCount64, 1, 20));
                    }
                    index++;
                }
                KeyGuard?.Invoke();
                // 窗口与输入法复核本身也可能耗时，最后一次核验后再计算剩余预算。
                if (deadline - Environment.TickCount64 <= (long)(groups.Length - index) * interval)
                    throw new TimeoutException(L.Get("TypingBudget"));
                submit(rune);
                offset += rune.Utf16SequenceLength;
                submitted++;
                progress?.Invoke(submitted);
                next = Environment.TickCount64 + interval;
            }
            return submitted;
        }
        catch (Exception ex) when (submitted > 0)
        {
            throw new InvalidOperationException(L.Format("TypePartial", submitted) + " " + ex.Message, ex);
        }
    }

    // 用未分配的虚拟键取得切换焦点所需的最后输入。
    public static void Nudge()
    {
        Key(0xE8, false);
        Key(0xE8, true);
    }

    static void WithModifiers(string? modifiers, Action action)
    {
        var vks = (modifiers ?? "").Split('+', StringSplitOptions.RemoveEmptyEntries).Select(Resolve).ToArray();
        if (vks.Any(v => v is not (0x10 or 0x11 or 0x12)) || vks.Distinct().Count() != vks.Length)
            throw new ArgumentException(L.Get("InvalidToolArgs"));
        WithKeys(vks, action);
    }

    static void WithKeys(ushort[] keys, Action action, Action? verifyPaste = null)
    {
        Hold(keys.Length, i =>
        {
            if (i > 0) Thread.Sleep(8);
            Key(keys[i], false, Paste(keys.AsSpan(0, i), keys[i]) ? verifyPaste : null);
        }, () =>
        {
            if (keys.Length > 0) Thread.Sleep(8);
            action();
        }, i => Key(keys[i], true));
    }

    // 仅对已确认按下的键钮逆序释放。保留原异常类型，让窗口越界和桌面变化仍能触发暂停。
    internal static void Hold(int count, Action<int> press, Action action, Action<int> release)
    {
        int down = 0;
        try
        {
            for (; down < count; down++) press(down);
            action();
        }
        catch (Exception e)
        {
            Release(down, release, e);
            throw;
        }
        Release(down, release);
    }

    static void Release(int down, Action<int> release, Exception? original = null)
    {
        List<Exception>? failures = null;
        while (down > 0)
            try { release(--down); }
            catch (Exception e) { (failures ??= []).Add(e); }
        if (failures == null) return;
        if (original == null)
            throw new InvalidOperationException(L.Format("ReleaseFailed", failures.Count), new AggregateException(failures));
        // 拖动失败可能先释放按钮，再在外层释放修饰键。
        if (original.Data["inputRelease"] is AggregateException prior) failures.InsertRange(0, prior.InnerExceptions);
        original.Data["inputRelease"] = new AggregateException(failures);
    }

    public static string FailureDetail(Exception error)
    {
        for (Exception? cause = error; cause != null; cause = cause.InnerException)
            if (cause.Data["inputRelease"] is AggregateException releases)
                return error.Message + " " + L.Format("ReleaseFailed", releases.InnerExceptions.Count);
        return error.Message;
    }

    static ushort Resolve(string name)
    {
        if (Vk.TryGetValue(name, out var vk)) return vk;
        if (name.Length > 1 && (name[0] == 'f' || name[0] == 'F') && int.TryParse(name[1..], out var n) && n is >= 1 and <= 24)
            return (ushort)(0x70 + n - 1);
        if (name.Length == 1)
        {
            char key = name[0];
            if (char.IsAsciiLetterOrDigit(key)) return char.ToUpperInvariant(key);
            short scan = VkKeyScan(char.ToLowerInvariant(key));
            // 高字节是键盘布局所需的修饰键。丢弃它会把 Ctrl+! 误发成 Ctrl+1。
            if (scan is >= 0 and <= 255) return (ushort)scan;
            if (scan != -1) throw new ArgumentException(L.Get("ExplicitModifiers"));
        }
        throw new ArgumentException(L.Get("UnknownKey") + name);
    }

    static void Key(ushort vk, bool up, Action? beforeSend = null)
    {
        if (!up && vk != 0xE8) KeyGuard?.Invoke();
        beforeSend?.Invoke();
        var flags = (up ? KEYUP : 0) | (ExtendedKeys.Contains(vk) ? EXTENDED : 0);
        Send(new INPUT { type = 1, ki = new KEYBDINPUT { wVk = vk, wScan = (ushort)MapVirtualKey(vk, 0), dwFlags = flags } });
    }

    static void Mouse(int dx, int dy, int data, uint flags) =>
        Send(new INPUT { type = 0, mi = new MOUSEINPUT { dx = dx, dy = dy, mouseData = data, dwFlags = flags } });

    static void Send(INPUT input)
    {
        // 松开是原操作的收尾。即使暂停已经生效，也必须成对释放键鼠。
        const uint buttonUp = 0x4 | 0x10 | 0x40;
        if (input.type == 1 ? input.ki.wVk != 0xE8 && (input.ki.dwFlags & KEYUP) == 0 :
            (input.mi.dwFlags & buttonUp) == 0) Submitting?.Invoke();
        if (SendInput(1, [input], Marshal.SizeOf<INPUT>()) != 1)
            throw new InvalidOperationException(L.Format("InputBlocked", Marshal.GetLastWin32Error()));
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MOUSEINPUT { public int dx, dy, mouseData; public uint dwFlags, time; public IntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Explicit)]
    struct INPUT
    {
        [FieldOffset(0)] public int type;
        [FieldOffset(8)] public MOUSEINPUT mi;
        [FieldOffset(8)] public KEYBDINPUT ki;
    }

    [DllImport("user32.dll", SetLastError = true)] static extern uint SendInput(uint count, INPUT[] inputs, int size);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern short VkKeyScan(char ch);
    [DllImport("user32.dll")] static extern uint MapVirtualKey(uint code, uint mapType);
}
