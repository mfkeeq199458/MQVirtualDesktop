using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Text.Json.Nodes;
using static MQVirtualDesktop.DesktopWindows;

namespace MQVirtualDesktop;

sealed partial class FolderWindow
{
    internal const int SelectionObject = 0x4D515644;
    static readonly Guid StreamId = typeof(IStream).GUID;

    [DllImport("ole32.dll", PreserveSig = false)]
    static extern void CreateStreamOnHGlobal(nint memory, bool delete, out IStream stream);
    [DllImport("oleacc.dll")] static extern nint LresultFromObject(in Guid id, nint param, IStream stream);
    [DllImport("oleacc.dll")] static extern int AccessibleObjectFromWindow(nint window, uint item, in Guid id, out IStream stream);

    // 只在显式摘取时提供一份独立的内存快照。外部得不到可改选区或导航的外壳对象。
    protected override void WndProc(ref Message m)
    {
        if (m.Msg != 0x003D || m.LParam != SelectionObject) // WM_GETOBJECT
        {
            base.WndProc(ref m);
            return;
        }
        m.Result = 0;
        try
        {
            if (navigating || browser == null || !Visible || !Enabled) return;
            int before = revision;
            browser.GetCurrentView(typeof(IFolderView).GUID, out var folderView);
            var view = (IFolderView)folderView;
            browser.GetCurrentView(typeof(IShellView).GUID, out var shell);
            nint child = ((IShellView)shell).GetWindow();
            bool Owned() => child != 0 && IsWindowVisible(child) && RequirePid(child) == Environment.ProcessId &&
                GetAncestor(child, 2) == Handle;
            if (!Owned()) return;
            string path = LocationOf(view);
            int selected = view.ItemCount(1); // SVGIO_SELECTION
            browser.GetCurrentView(typeof(IFolderView).GUID, out var current);
            browser.GetCurrentView(typeof(IShellView).GUID, out var actual);
            if (selected < 0 || !ReferenceEquals(view, current) || ((IShellView)actual).GetWindow() != child ||
                LocationOf(view) != path || view.ItemCount(1) != selected ||
                !Owned() || navigating || revision != before) return;
            m.Result = Snapshot(m.WParam, path, selected);
        }
        catch { m.Result = 0; }
    }

    string LocationOf(IFolderView view)
    {
        view.GetFolder(typeof(IPersistFolder2).GUID, out var folder);
        folder.GetCurFolder(out nint pidl);
        try { return DirectoryOf(pidl); }
        finally { Marshal.FreeCoTaskMem(pidl); }
    }

    internal static nint Snapshot(nint param, string path, int selected)
    {
        var bytes = new byte[4 + Encoding.Unicode.GetByteCount(path)];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, selected);
        Encoding.Unicode.GetBytes(path, bytes.AsSpan(4));
        CreateStreamOnHGlobal(0, true, out var stream);
        try
        {
            stream.Write(bytes, bytes.Length, 0);
            stream.Seek(0, 0, 0);
            return LresultFromObject(StreamId, param, stream);
        }
        finally { Marshal.ReleaseComObject(stream); }
    }

    // 与 Office 一样，跨进程调用在限时只读工作进程内完成，前后核对窗口与任务。
    internal static JsonObject Read(WindowTarget target)
    {
        var (path, count) = ReadSnapshot(WindowAccess.Verify(target));
        using var process = Process.GetProcessById(target.Pid);
        if (!Matches(WindowAccess.Verify(target), process, target.Key)) return new() { ["reason"] = "window_changed" };
        return DocumentExcerpt.Location(Local(path), count);
    }

    internal static unsafe (string Path, int Selected) ReadSnapshot(nint h)
    {
        int hr = AccessibleObjectFromWindow(h, SelectionObject, StreamId, out var stream);
        try
        {
            Marshal.ThrowExceptionForHR(hr);
            if (hr != 0 || stream == null) throw new InvalidDataException();
            stream.Stat(out var details, 1);
            if (details.cbSize is < 10 or > 4 + 2 * ToolLimits.FolderCharacters || details.cbSize % 2 != 0)
                throw new InvalidDataException();
            var bytes = new byte[details.cbSize];
            int length;
            stream.Read(bytes, bytes.Length, (nint)(&length));
            int count = BinaryPrimitives.ReadInt32LittleEndian(bytes);
            if (length != bytes.Length || count < 0) throw new InvalidDataException();
            return (Encoding.Unicode.GetString(bytes, 4, length - 4), count);
        }
        finally { if (stream != null) Marshal.ReleaseComObject(stream); }
    }

    [ComImport, Guid("cde725b0-ccc9-4519-917e-325d72fab4ce"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IFolderView
    {
        void GetCurrentViewMode();
        void SetCurrentViewMode();
        void GetFolder(in Guid id, out IPersistFolder2 folder);
        void Item();
        int ItemCount(uint flags);
    }

    [ComImport, Guid("1AC3D9F0-175C-11d1-95BE-00609797EA4F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPersistFolder2
    {
        void GetClassID();
        void Initialize();
        void GetCurFolder(out nint pidl);
    }

    [ComImport, Guid("000214E3-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellView
    {
        nint GetWindow();
        void ContextSensitiveHelp(bool enter);
        [PreserveSig] int TranslateAccelerator(ref NativeMessage message);
    }
}
