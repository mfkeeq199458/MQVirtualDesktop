using System.Diagnostics;
using System.Runtime.InteropServices;
using static MQVirtualDesktop.DesktopWindows;

namespace MQVirtualDesktop;

/// <summary>仅在已核实的子会话内使用任务视图。管理接口是构建相关的，窗口归属由公开接口另行验证。</summary>
sealed class WorkspaceChangedException(string reason) : InvalidOperationException(L.Get("DesktopIdentity") + " [" + reason + "]")
{
    public string Reason => reason;
}

static partial class VirtualWorkspace
{
    [ComImport, Guid("6D5140C1-7436-11CE-8034-00AA006009FA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShell
    {
        [return: MarshalAs(UnmanagedType.IUnknown)] object QueryService(in Guid service, in Guid contract);
    }

    [ComImport, Guid("FF72FFDD-BE7E-43FC-9C03-AD81681E88E4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDesktop
    {
        void _VtblGap1_1();
        Guid GetId();
    }

    // Windows 10 19044 的槽位。不可把 Windows 11 上相似的方法按此布局调用。
    [ComImport, Guid("F31574D6-B682-4CDC-BD56-1827860ABEC6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ISpaces
    {
        int Count();
        void _VtblGap1_2();
        IDesktop Current();
        void _VtblGap2_2();
        void Switch(IDesktop desktop);
        IDesktop Create();
        void Remove(IDesktop desktop, IDesktop fallback);
        IDesktop Find(in Guid id);
    }

    [ComImport, Guid("A5CD92FF-29BE-454C-8D04-D82879FB3F1B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IWindows
    {
        [return: MarshalAs(UnmanagedType.Bool)] bool IsCurrent(nint h);
        Guid DesktopId(nint h);
    }

    [DllImport("user32.dll")] static extern nint GetShellWindow();
    [DllImport("dwmapi.dll")] static extern int DwmFlush();

    internal static bool Supported => Environment.OSVersion.Version.Build == 19044 && Environment.Is64BitProcess;
    internal static bool Unique(Guid id) => id != Guid.Empty &&
        id != new Guid("BB64D5B7-4DE3-4AB2-A87C-DB7601AEA7DC") && id != new Guid("C2DDEA68-66F2-4CF9-8264-1BFD00FBBBAC");
    static WorkspaceChangedException Failed([System.Runtime.CompilerServices.CallerMemberName] string reason = "") => new(reason);
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Guid> Created = new();
    static readonly Dictionary<string, Guid> Pending = [];
    static volatile int pendingCount;
    public static int PendingCount => pendingCount;
    static Guid original;
    static (int Pid, long Started) shell;
    static volatile string? active;
    static int switches;
    public static int Switches => Volatile.Read(ref switches);
    // 即使一帧内切走又切回，也不能把中间采到的图发布给原任务。
    static void LeaveDesktop()
    {
        active = null;
        Interlocked.Increment(ref switches);
    }
    static bool shadowReported;
    public static string? Active => active;
    static (int Pid, long Started) Explorer()
    {
        if (GetWindowThreadProcessId(GetShellWindow(), out var pid) == 0 || pid <= 0) throw Failed();
        using var process = Process.GetProcessById(pid);
        if (process.SessionId != SessionLink.Session || !string.Equals(process.MainModule?.FileName,
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"),
            StringComparison.OrdinalIgnoreCase)) throw Failed();
        return (pid, process.StartTime.ToUniversalTime().Ticks);
    }

    sealed class Services
    {
        internal readonly ISpaces Spaces;
        internal readonly IWindows Windows;
        internal Services()
        {
            static object Make(string guid) => Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid(guid), true)!)!;
            var service = (IShell)Make("C2F03A33-21F5-47FA-B4BB-156362A2F239");
            Spaces = (ISpaces)service.QueryService(new Guid("C5E0CDCA-7B6E-41B2-9FC4-D93975CC467B"), typeof(ISpaces).GUID);
            Windows = (IWindows)Make("AA509086-5CA9-4C25-8F95-589D3C07B48A");
        }
    }

    // 桌面增删由输入队列串行执行，预览只读已登记的桌面。只保存桌面 GUID，不跨线程持有 Explorer 的 COM 对象。
    static Services Open()
    {
        using var self = Process.GetCurrentProcess();
        if (!Supported || self.SessionId != SessionLink.Session || self.SessionId == SessionLink.Parent ||
            SessionLink.LaunchId.Length == 0 || Layers.InputDesktopName() != "Default") throw Failed();
        var identity = Explorer();
        if (Created.Count != 0 && shell != identity) throw Failed("shell_replaced");
        var services = new Services();
        if (Created.Count == 0)
        {
            original = services.Spaces.Current().GetId();
            if (!Unique(original)) throw Failed();
            shell = identity;
        }
        if (services.Spaces.Find(original).GetId() != original) throw Failed("original_desktop");
        return services;
    }

    // 缩略图提示的 Win32 阴影是透明工具窗，部分系统不会为它登记独立的桌面 ID。
    internal static bool PassiveShadow(string cls, long style, long extended, bool foreground, bool hasChild) =>
        cls == "SysShadow" && (style & 0xC0C00000L) == 0x80000000L &&
        (extended & 0x800A8) == 0x800A8 && !foreground && !hasChild;

    static bool VerifiedShadow(Layer layer, nint h, Services services, Guid id)
    {
        if (!PassiveShadow(ClassOf(h), GetWindowLongPtr(h, -16).ToInt64(), GetWindowLongPtr(h, -20).ToInt64(),
            h == GetForegroundWindow(), GetWindow(h, 5) != 0)) return false;
        int pid = RequirePid(h);
        return AppWindows(layer, true).Any(w => RequirePid(w) == pid &&
            services.Windows.DesktopId(w) == id && services.Windows.IsCurrent(w)) &&
            RequirePid(h) == pid && Layers.StartedByLayer(layer, h);
    }

    static void CheckGroup(Layer layer, Services services, bool current = true)
    {
        if (!Created.TryGetValue(layer.Key, out var id) || id != layer.DesktopId || !Unique(id)) throw Failed("binding");
        if ((services.Spaces.Current().GetId() == id) != current) throw Failed("current_desktop");
        if (shell != Explorer()) throw Failed("shell_replaced");
        string reason = "enumeration";
        bool complete = EnumWindows((h, _) =>
        {
            string kind = "window";
            try
            {
                if (!IsWindowVisible(h) || !Layers.StartedByLayer(layer, h)) return true;
                kind = ClassOf(h) switch
                {
                    "tooltips_class32" => "tooltip", "#32768" => "menu", "SysShadow" => "shadow",
                    "DirectUIHWND" => "directui", "IME" or "MSCTFIME UI" => "ime",
                    "TF_FloatingLangBar_WndTitle" => "language_bar", _ => "window"
                };
                // 非独立工具窗跟随顶层所有者，固定窗口和跨任务所有者不允许代替所属桌面。
                var owner = GetAncestor(h, 3);
                if (owner == 0 || !Layers.StartedByLayer(layer, owner)) { reason = kind + "_owner"; return false; }
                Guid windowId;
                try { windowId = services.Windows.DesktopId(owner); }
                catch (COMException e) when (e.HResult == unchecked((int)0x8002802B) && owner == h &&
                    kind == "shadow" && VerifiedShadow(layer, h, services, id))
                {
                    if (!shadowReported) SessionLog.Write("workspace-shadow-verified", SessionLink.Session);
                    shadowReported = true;
                    return true;
                }
                if (windowId != id) { reason = kind + "_desktop"; return false; }
                if (services.Windows.IsCurrent(owner) != current) { reason = kind + "_inactive"; return false; }
                if (h != owner)
                {
                    var other = services.Windows.DesktopId(h);
                    if (other != Guid.Empty && other != id) { reason = kind + "_owned_desktop"; return false; }
                }
                return true;
            }
            catch (Exception ex)
            {
                reason = $"{kind}_0x{ex.HResult:X8}";
                return false;
            }
        }, 0);
        if (!complete) throw Failed(reason);
        if (!Containment.WithinBounds(layer)) throw Failed("area_bounds");
    }

    static void Switch(ISpaces spaces, Guid id, Action guard)
    {
        if (spaces.Current().GetId() == id) return;
        var target = spaces.Find(id);
        if (target.GetId() != id) throw Failed();
        guard();
        spaces.Switch(target);
        long until = Environment.TickCount64 + 3500;
        while (spaces.Current().GetId() != id)
        {
            guard();
            if (Environment.TickCount64 >= until) throw Failed();
            Thread.Sleep(25);
        }
        if (DwmFlush() < 0) throw Failed();
    }

    public static bool Select(Layer layer, Action guard)
    {
        guard();
        var start = Stopwatch.StartNew();
        var services = Open();
        var spaces = services.Spaces;
        if (!Created.TryGetValue(layer.Key, out var id))
        {
            if (layer.ProcessCreated || layer.DesktopId != Guid.Empty) throw Failed();
            int count = spaces.Count();
            guard();
            id = spaces.Create().GetId();
            if (!Unique(id) || id == original || Created.Values.Contains(id)) throw Failed();
            if (!Created.TryAdd(layer.Key, id)) throw Failed();
            layer.DesktopId = id;
            if (spaces.Count() != count + 1) throw Failed();
        }
        bool changed = spaces.Current().GetId() != id;
        if (changed) LeaveDesktop();
        Switch(spaces, id, guard);
        guard();
        if (changed && layer.ProcessCreated)
        {
            long until = Environment.TickCount64 + 2000;
            while (AppWindows(layer, true).Count == 0 && Environment.TickCount64 < until && HasRestoredWindows(layer))
            {
                guard();
                Thread.Sleep(30);
            }
        }
        // 仅重查尚未投递输入时的窗口快照，绝不重放应用动作或切换桌面。
        for (int attempt = 0; ; attempt++)
        {
            guard();
            try { CheckGroup(layer, services); break; }
            catch (WorkspaceChangedException ex) when (attempt < 3 && ex.Reason is not ("binding" or "shell_replaced" or "current_desktop"))
            {
                if (attempt == 0) SessionLog.Write("workspace-recheck-" + ex.Reason, SessionLink.Session);
                Thread.Sleep(50 << attempt);
            }
        }
        var windows = AppWindows(layer, true);
        if (windows.Count != 0)
        {
            if (!Layers.StartedByLayer(layer, GetForegroundWindow()))
            {
                guard();
                var desired = windows.Contains(layer.LastForeground) ? layer.LastForeground : windows[0];
                if (!IsWindowEnabled(desired)) desired = GetLastActivePopup(desired);
                if (!windows.Contains(desired) || !Layers.StartedByLayer(layer, desired)) throw Failed("popup_owner");
                guard();
                Input.Nudge();
                guard();
                SetForegroundWindow(desired);
            }
            long until = Environment.TickCount64 + 1000;
            while (!Layers.StartedByLayer(layer, GetForegroundWindow()))
            {
                guard();
                if (Environment.TickCount64 >= until) throw Failed("foreground_timeout");
                Thread.Sleep(20);
            }
            if (changed)
            {
                if (DwmFlush() < 0) throw Failed();
                var frame = FrameOf(windows[0]);
                using var fresh = ScreenCapture.TileBitmap(layer, frame, out _, privateView: layer.Shielded);
                CheckGroup(layer, services);
                if (fresh.Size != frame.Size || !Layers.StartedByLayer(layer, GetForegroundWindow())) throw Failed();
                layer.SwitchFrameMs = start.ElapsedMilliseconds;
                if (spaces.Current().GetId() != id || !services.Windows.IsCurrent(GetForegroundWindow())) throw Failed();
            }
        }
        else if (HasRestoredWindows(layer)) throw Failed("no_activatable_window");
        guard();
        active = layer.Key;
        return changed;
    }

    static bool HasRestoredWindows(Layer layer) => !EnumWindows((h, _) =>
        !IsWindowVisible(h) || IsIconic(h) || !Layers.StartedByLayer(layer, h), 0);

    // 只用于解锁复核，不切换桌面。非当前桌面的窗口须由 Shell 隐藏，不能据此授权输入。
    internal static bool InactiveForReview(Layer layer)
    {
        if (!Layers.Rotation) return false;
        bool current = active == layer.Key;
        CheckGroup(layer, Open(), current);
        return !current;
    }

    public static void Require(Layer layer)
    {
        if (!Layers.Rotation) return;
        if (active != layer.Key) throw Failed("active_task");
        try { CheckGroup(layer, Open()); }
        catch (COMException ex) { throw new WorkspaceChangedException($"require_0x{ex.HResult:X8}"); }
    }

    // 作业已经确认清空。桌面身份无法证明时单独保留编号，不让空作业继续占据任务表。
    public static void Release(Layer layer, int generation)
    {
        if (layer.DesktopId == Guid.Empty) return;
        if (layer.ActiveProcesses != 0) throw Failed();
        if (active == layer.Key) LeaveDesktop();
        Pending[layer.Key] = layer.DesktopId;
        pendingCount = Pending.Count;
        TryRetire(layer.Key, layer.DesktopId, generation);
    }

    // 某些 Explorer 空壳没有桌面 ID。回收和空闲检查共用严格判定，不能把其他桌面的隐藏应用当成空壳。
    static bool HiddenShellFrame(int pid, int explorer, string cls, int cloak, int titleLength) =>
        pid > 0 && pid == explorer && cls == "ApplicationFrameWindow" && cloak == 2 && titleLength == 0;

    internal static bool EmptyShellFrame(int pid, int explorer, string cls, int cloak, bool hasChild, int titleLength) =>
        !hasChild && HiddenShellFrame(pid, explorer, cls, cloak, titleLength);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern int GetWindowTextLength(nint window);

    static int TitleLength(nint h)
    {
        int length = GetWindowTextLength(h);
        return length == 0 && Marshal.GetLastPInvokeError() != 0 ? -1 : length;
    }

    static bool EmptyShellFrame(nint window) => EmptyShellFrame(window, shell);

    // 分辨率回缩不关闭窗口。只跳过当前系统外壳自己的框架，资源管理器文件夹和应用窗口仍阻止回缩。
    internal static bool CurrentShellFrame(nint window)
    {
        var current = Explorer();
        return RequirePid(window) == current.Pid && ClassOf(window) == "ApplicationFrameWindow" &&
            RequirePid(window) == current.Pid && Explorer() == current;
    }

    internal static bool FrameControlsOnly(int explorer, IReadOnlyList<(int Pid, string Class, int Title)> items) =>
        explorer > 0 && items.Count == 3 && items.All(i => i.Pid == explorer && i.Title == 0) &&
        items.Count(i => i.Class == "ApplicationFrameTitleBarWindow") == 2 &&
        items.Count(i => i.Class == "ApplicationFrameInputSinkWindow") == 1;

    // 19044 解锁后 Explorer 可能保留隐藏的无标题框架，内部仅有两个标题栏和一个输入接收窗。
    // 两次枚举全部后代，出现应用内容、外部进程、未知控件或身份变化时仍阻止注销。
    internal static bool EmptyCurrentShellFrame(nint window)
    {
        var owner = Explorer();
        if (GetWindow(window, 5) == 0) return EmptyShellFrame(window, owner);
        if (!Supported) return false;
        bool Frame() => DwmGetWindowAttribute(window, 14, out int cloak, sizeof(int)) == 0 &&
            HiddenShellFrame(RequirePid(window), owner.Pid, ClassOf(window), cloak, TitleLength(window));
        nint[] Controls()
        {
            var items = new List<(int, string, int)>();
            var handles = new List<nint>();
            bool valid = true;
            EnumChildWindows(window, (child, _) =>
            {
                try
                {
                    if (items.Count < 3 && GetAncestor(child, 2) == window)
                    {
                        items.Add((RequirePid(child), ClassOf(child), TitleLength(child)));
                        handles.Add(child);
                        return true;
                    }
                }
                catch { }
                valid = false;
                return false;
            }, 0);
            if (!valid || !FrameControlsOnly(owner.Pid, items)) throw Failed("shell_frame");
            return handles.ToArray();
        }
        try { return Frame() && Controls().SequenceEqual(Controls()) && Frame() && Explorer() == owner; }
        catch (WorkspaceChangedException) { return false; }
    }

    static bool EmptyShellFrame(nint window, (int Pid, long Started) shell)
    {
        int pid = RequirePid(window);
        return pid == shell.Pid && DwmGetWindowAttribute(window, 14, out int cloak, sizeof(int)) == 0 &&
            EmptyShellFrame(pid, shell.Pid, ClassOf(window), cloak, GetWindow(window, 5) != 0, TitleLength(window)) &&
            RequirePid(window) == pid && Explorer() == shell;
    }

    // 仅在输入队列独占，或零任务且停止分配期间调用。保留失败项，禁止凭桌面序号重建或移走其他窗口。
    static void TryRetire(string key, Guid id, int generation)
    {
        try
        {
            SessionLink.Require(generation);
            if (!Created.TryGetValue(key, out var saved) || saved != id || !Unique(id) || id == original) return;
            var service = Open();
            var spaces = service.Spaces;
            void Guard()
            {
                SessionLink.Require(generation);
                if (shell != Explorer() || Layers.InputDesktopName() != "Default") throw Failed();
            }
            bool Empty() => EnumWindows((h, _) =>
            {
                try
                {
                    if (SessionShutdown.SignOutBlocker(h) == null) return true;
                    Guid other;
                    try { other = service.Windows.DesktopId(h); }
                    catch (COMException e) when (e.HResult == unchecked((int)0x8002802B)) { return EmptyShellFrame(h); }
                    if (other == Guid.Empty) return EmptyShellFrame(h);
                    return Unique(other) && other != id;
                }
                catch { return false; }
            }, 0);
            if (spaces.Current().GetId() == id || Created.Count == Pending.Count)
            {
                LeaveDesktop();
                Switch(spaces, original, Guard);
            }
            // 作业清空后，外壳可能仍在移除窗口。只重试只读核验，不重放删除请求。
            bool ConfirmEmpty()
            {
                for (int attempt = 0; ; attempt++)
                {
                    Guard();
                    if (Empty()) return true;
                    if (attempt == 4) return false;
                    Thread.Sleep(40 << attempt);
                }
            }
            if (!ConfirmEmpty()) return;
            var target = spaces.Find(id);
            var fallback = spaces.Find(original);
            if (target.GetId() != id || fallback.GetId() != original || !ConfirmEmpty()) return;
            Guard();
            if (spaces.Current().GetId() == id) return;
            int count = spaces.Count();
            spaces.Remove(target, fallback);
            if (spaces.Count() != count - 1) return;
            Created.TryRemove(key, out _);
            Pending.Remove(key);
            pendingCount = Pending.Count;
        }
        catch (Exception) { /* 会话、外壳或枚举变化时保留待复核记录。 */ }
        finally
        {
            if (SessionLink.Session > 0 && Pending.ContainsKey(key)) SessionLog.Write("desktop-pending", SessionLink.Session);
        }
    }

    public static void Recheck(int generation)
    {
        if (PendingCount == 0) return;
        var thread = new Thread(() =>
        {
            foreach (var (key, id) in Pending.ToArray()) TryRetire(key, id, generation);
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
    }
}
