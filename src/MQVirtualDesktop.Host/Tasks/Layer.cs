using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace MQVirtualDesktop;

/// <summary>一个区域持有独立作业、剪贴板和串行工作队列。</summary>
sealed class Layer : IDisposable
{
    public PointerObservations Observations { get; } = new();
    public FrameCache Frames { get; } = new();
    public ReadWorker Reader { get; } = new();
    public ReadWorker PreviewReader { get; } = new(previewOnly: true);
    public void ResetReaders()
    {
        Reader.Reset();
        PreviewReader.Reset();
    }
    public ActionJournal Actions { get; } = new();
    public string Key { get; } = Guid.NewGuid().ToString("N");
    public int Slot { get; }
    public Guid DesktopId { get; set; }
    public long SwitchFrameMs, SwitchReadyMs;
    public Rectangle Tile { get; }
    public nint Job { get; }
    public (nint Handle, Guid Instance) PendingFocus;
    public nint LastForeground;
    public Rectangle? LostMenu;
    // 预览线程与输入线程共享最后一次指针位置，Nullable<Point> 不能原子读写。
    readonly Lock pointerGate = new();
    Point? pointer;
    public Point? Pointer
    {
        get { lock (pointerGate) return pointer; }
        set { lock (pointerGate) pointer = value; }
    }
    public IDataObject Clipboard = new DataObject();
    public uint? ClipboardSequence;
    public long ClipboardVersion;
    public bool ClipboardDirty, ClipboardConflict;
    public volatile bool ManualClipboard;
    public long MaxWaitMs;
    public string? LastWaitFailure;

    // 进程已恢复执行，或无法确认挂起进程已终止。未见窗口不能证明进程未启动。
    public bool ProcessCreated;
    readonly BlockingCollection<Action> work = [];

    // 区域线程同时处理剪贴板，无需为每次读写再创建 STA 线程。
    public Layer(int slot, Rectangle tile)
    {
        Slot = slot;
        Tile = tile;
        Job = CreateJobObject(0, null);
        try
        {
            if (Job == 0) throw new InvalidOperationException(L.Get("CreateFailed"));
            var thread = new Thread(() =>
            {
                using (work)
                    foreach (var action in work.GetConsumingEnumerable()) action();
            }) { IsBackground = true, Name = "area " + slot };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }
        catch
        {
            work.Dispose();
            if (Job != 0) DesktopWindows.CloseHandle(Job);
            throw;
        }
    }

    public void Dispose()
    {
        Reader.Dispose();
        PreviewReader.Dispose();
        Frames.Dispose();
        Observations.Clear();
        LayerClipboard.Forget(this);
        work.CompleteAdding();
        DesktopWindows.CloseHandle(Job);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern nint CreateJobObject(nint security, string? name);

    // 作业查询失败时保留未知状态，不能仅凭“窗口列表为空”允许重新启动。
    public uint? ActiveProcesses => QueryInformationJobObject(Job, 1, out var counts, Marshal.SizeOf<JobCounts>(), 0)
        ? counts.ActiveProcesses : null;

    [StructLayout(LayoutKind.Sequential)]
    struct JobCounts
    {
        public long UserTime, KernelTime, IntervalUserTime, IntervalKernelTime;
        public uint PageFaults, TotalProcesses, ActiveProcesses, TerminatedProcesses;
    }

    [DllImport("kernel32.dll")]
    static extern bool QueryInformationJobObject(nint job, int info, out JobCounts counts, int size, nint returned);

    public T Run<T>(Func<T> operation)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        work.Add(() =>
        {
            try { done.SetResult(operation()); }
            catch (Exception ex) { done.SetException(ex); }
        });
        return done.Task.GetAwaiter().GetResult();
    }
}
