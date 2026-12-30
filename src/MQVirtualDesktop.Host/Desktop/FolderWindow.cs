using System.Diagnostics;
using System.Runtime.InteropServices;
using static MQVirtualDesktop.DesktopWindows;

namespace MQVirtualDesktop;

/// <summary>宿主的独立 STA 子进程。只在启动它的代理已加入本任务作业后，才创建 Windows 资源管理器视图。</summary>
sealed partial class FolderWindow : Form, IMessageFilter
{
    const string Marker = "MQVirtualDesktop.Folder.";
    readonly string root, key;
    IExplorerBrowser? browser;
    int? cookie;
    bool navigating = true;
    int revision;

    FolderWindow(string root, string key)
    {
        this.root = root;
        this.key = key;
        Text = L.Get("FolderView");
        ClientSize = new(940, 620);
    }

    internal static string Local(string path, string? within = null) => LaunchTarget.Local(path, within);

    internal static string Arguments(string path, string task)
    {
        var full = Local(path);
        // Windows 解析带引号的命令行时，会把盘符根路径的末尾反斜杠当作转义符。
        return $"folder-view {SessionLink.LaunchId} {task} \"{full}{(full.EndsWith('\\') ? "\\" : "")}\"";
    }

    [DllImport("ntdll.dll")] static extern int NtQueryInformationProcess(nint process, int kind, [Out] nint[] info, int size, out int returned);
    [DllImport("kernel32.dll")] static extern bool IsProcessInJob(nint process, nint job, out bool member);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool SetProp(nint h, string name, nint data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern nint GetProp(nint h, string name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern nint RemoveProp(nint h, string name);

    internal static int Run(string launch, string key, string path)
    {
        try
        {
            if (!Guid.TryParseExact(key, "N", out var id) || id == Guid.Empty || !Agent.InAgentSession()) return 2;
            using var self = Process.GetCurrentProcess();
            var state = Common.State.Read();
            var info = new nint[6];
            if (!HostState.IsAlive(state) || (string?)state!["launchId"] != launch || (string?)state["state"] != "logged-in" ||
                (bool?)state["cleanupOnly"] != false || (int?)state["childSession"] != self.SessionId ||
                NtQueryInformationProcess(self.Handle, 0, info, info.Length * IntPtr.Size, out _) != 0 ||
                (int?)state["agentPid"] != info[5].ToInt32() || !IsProcessInJob(self.Handle, 0, out bool member) || !member) return 2;
            using var agent = Process.GetProcessById(info[5].ToInt32());
            if (agent.SessionId != self.SessionId || agent.StartTime > self.StartTime ||
                agent.StartTime.ToUniversalTime().Ticks != (long?)state["agentStarted"] ||
                !string.Equals(agent.MainModule?.FileName, Application.ExecutablePath, StringComparison.OrdinalIgnoreCase) ||
                agent.HasExited) return 2;
            Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
            using var window = new FolderWindow(Local(path), key);
            Application.Run(window);
            return 0;
        }
        catch { return 1; }
    }

    internal static bool Matches(nint h, Process process, string key) =>
        process.Id == GetProp(h, Marker + key) &&
        string.Equals(process.MainModule?.FileName, Application.ExecutablePath, StringComparison.OrdinalIgnoreCase);

    RECT Area => new() { Right = ClientSize.Width, Bottom = ClientSize.Height };

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        var clsid = new Guid("71f96385-ddd6-48d3-a0c1-ae06e8b055fb");
        var view = (IExplorerBrowser)Activator.CreateInstance(Type.GetTypeFromCLSID(clsid, true)!)!;
        view.Initialize(Handle, Area, 0);
        browser = view;
        view.SetOptions(0x80 | 0x8); // EBO_NOPERSISTVIEWSTATE | EBO_NOTRAVELLOG
        view.Advise(new Navigation(this), out int token);
        cookie = token;
        if (!SetProp(Handle, Marker + key, Environment.ProcessId)) throw new InvalidOperationException();
        Browse(view, root);
        Application.AddMessageFilter(this);
    }

    void Browse(IExplorerBrowser view, string path)
    {
        SHParseDisplayName(Local(path, root), 0, out var pidl, 0, out _);
        try { view.BrowseToIDList(pidl, 0); }
        finally { Marshal.FreeCoTaskMem(pidl); }
    }

    // WinForms 不会替嵌入的 Shell 视图翻译 Ctrl+A 等加速键。只处理本窗当前视图的键盘消息。
    bool IMessageFilter.PreFilterMessage(ref Message m)
    {
        if (m.Msg is < 0x0100 or > 0x0109 || browser == null || navigating ||
            GetForegroundWindow() != Handle || GetAncestor(m.HWnd, 2) != Handle) return false;
        try
        {
            if (m.Msg == 0x0104 && (int)m.WParam == (int)Keys.Up && ModifierKeys == Keys.Alt)
            {
                browser.GetCurrentView(typeof(IFolderView).GUID, out var view);
                string here = LocationOf((IFolderView)view);
                if (here != root && Path.GetDirectoryName(here) is string parent) Browse(browser, parent);
                return true;
            }
            browser.GetCurrentView(typeof(IShellView).GUID, out var shell);
            var message = new NativeMessage { Window = m.HWnd, Id = m.Msg, WParam = m.WParam, LParam = m.LParam };
            return ((IShellView)shell).TranslateAccelerator(ref message) == 0;
        }
        catch (Exception ex) when (ex is COMException or ArgumentException or InvalidCastException) { return true; }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct NativeMessage
    {
        public nint Window;
        public int Id;
        public nint WParam, LParam;
        public int Time;
        public Point Position;
        public uint Reserved;
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (WindowState != FormWindowState.Minimized && ClientSize.Width > 0 && ClientSize.Height > 0)
            browser?.SetRect(0, Area);
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        try
        {
            if (browser is not { } view) return;
            browser = null;
            Application.RemoveMessageFilter(this);
            RemoveProp(Handle, Marker + key);
            try { if (cookie is int token) view.Unadvise(token); }
            finally { view.Destroy(); }
        }
        finally { base.OnHandleDestroyed(e); }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    static extern void SHParseDisplayName(string name, nint context, out nint pidl, uint mask, out uint attributes);
    [DllImport("shell32.dll", PreserveSig = false)]
    static extern void SHGetNameFromIDList(nint pidl, uint format, [MarshalAs(UnmanagedType.LPWStr)] out string name);

    string DirectoryOf(nint pidl)
    {
        ArgumentOutOfRangeException.ThrowIfZero(pidl);
        SHGetNameFromIDList(pidl, 0x80058000, out string path); // SIGDN_FILESYSPATH
        return Local(path, root);
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    sealed class Navigation(FolderWindow window) : IExplorerBrowserEvents
    {
        public int OnNavigationPending(nint pidl)
        {
            try { window.DirectoryOf(pidl); }
            catch { return unchecked((int)0x80070005); }
            window.navigating = true;
            window.revision++;
            return 0;
        }
        public int OnViewCreated(nint view) => 0;
        public int OnNavigationComplete(nint pidl)
        {
            window.revision++;
            window.navigating = false;
            return 0;
        }
        public int OnNavigationFailed(nint pidl) => OnNavigationComplete(pidl);
    }

    [ComImport, Guid("dfd3b6b5-c10c-4be9-85f6-a66969f402f6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IExplorerBrowser
    {
        void Initialize(nint parent, in RECT rect, nint settings);
        void Destroy();
        void SetRect(nint positions, RECT rect);
        void SetPropertyBag();
        void SetEmptyText();
        void SetFolderSettings();
        void Advise(IExplorerBrowserEvents events, out int cookie);
        void Unadvise(int cookie);
        void SetOptions(uint options);
        void GetOptions();
        void BrowseToIDList(nint pidl, uint flags);
        void BrowseToObject();
        void FillFromObject();
        void RemoveAll();
        void GetCurrentView(in Guid id, [MarshalAs(UnmanagedType.IUnknown)] out object view);
    }
}

[ComVisible(true), Guid("361bbdc7-e6ee-4e13-be58-58e2240c810f"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
public interface IExplorerBrowserEvents
{
    [PreserveSig] int OnNavigationPending(nint pidl);
    [PreserveSig] int OnViewCreated(nint view);
    [PreserveSig] int OnNavigationComplete(nint pidl);
    [PreserveSig] int OnNavigationFailed(nint pidl);
}
