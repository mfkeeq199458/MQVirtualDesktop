using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace MQVirtualDesktop;

/// <summary>按任务保存独立副本。非活动任务不申请输入权，只有激活和当前任务同步访问子会话剪贴板。</summary>
static class LayerClipboard
{
    static readonly Lock Gate = new();
    internal static volatile bool CleanupConflict;
    static readonly string[] Formats = [DataFormats.UnicodeText, DataFormats.Rtf, DataFormats.Html, DataFormats.FileDrop, DataFormats.Bitmap];

    static void Replace(Layer layer, IDataObject data, bool dirty, uint? sequence)
    {
        if (layer.Clipboard.GetData(DataFormats.Bitmap, false) is Bitmap image) image.Dispose();
        layer.Clipboard = data;
        layer.ClipboardDirty = dirty;
        layer.ClipboardSequence = sequence;
        layer.ClipboardVersion++;
        layer.ClipboardConflict = false;
    }

    public static void Forget(Layer layer)
    {
        lock (Gate) Replace(layer, new DataObject(), false, null);
    }

    // 只在同次打开中，已核实原版本、作业和终止结果后使用。终止是异步的，必须最后读所有者。
    // 若先读句柄，窗口恰好在两次读取之间退出，旧句柄与新序号会被误判为相邻任务抢写。
    internal static bool MayClearEnded(nint owner, uint sequence, Func<uint> readSequence, Func<nint> readOwner)
    {
        uint after = readSequence();
        nint remaining = readOwner();
        return owner != 0 && sequence != 0 && (remaining == 0 || remaining == owner && after == sequence);
    }

    // 持有输入权时调用。延迟提供数据的进程一旦退出，Windows 会撤销其所有者身份并改变序号。
    // 在同一次 OpenClipboard 内先核实原版本和作业，结束成功后才清空。其他写入者无法在中间取得剪贴板。
    public static bool EndOwner(Layer layer, int generation, Func<bool> terminate, bool immediate = false)
    {
        // 强制结束不排队等待剪贴板，但能核实归属时仍在同一次打开内清理。
        if (!Gate.TryEnter(immediate ? 0 : Timeout.Infinite)) return terminate();
        try
        {
            if (layer.ClipboardSequence is not uint sequence || sequence == 0 || !OpenClipboard(0))
                return terminate();
            try
            {
                var owner = GetClipboardOwner();
                bool owned = owner != 0 && GetClipboardSequenceNumber() == sequence && Layers.StartedByLayer(layer, owner);
                if (!terminate()) return false;
                if (owned && MayClearEnded(owner, sequence, GetClipboardSequenceNumber, GetClipboardOwner) &&
                    SessionLink.Connection == generation && SessionLink.Available && !EmptyClipboard())
                    layer.ClipboardConflict = true;
                return true;
            }
            finally { CloseClipboard(); }
        }
        finally { Gate.Exit(); }
    }

    // 只在释放最后一次输入权的任务时清除其已核实的版本，外部改写、占用或失联时不强制清空。
    public static void Release(ref Layer? active, Layer layer, int generation)
    {
        lock (Gate)
        {
            if (active != layer) return;
            try
            {
                for (int attempt = 0; ; attempt++)
                {
                    SessionLink.Require(generation);
                    if (IsEmpty()) break;
                    try
                    {
                        if (layer.ClipboardSequence is not uint sequence || sequence == 0 || sequence != GetClipboardSequenceNumber())
                            throw new IOException(L.Get("ClipboardBusy"));
                        Publish(new DataObject(), sequence);
                        break;
                    }
                    catch (IOException) when (attempt < 3) { Thread.Sleep(25); }
                }
                CleanupConflict = false;
            }
            catch (Exception) { CleanupConflict = layer.ClipboardConflict = true; }
            finally { active = null; }
        }
    }

    public static void VerifyPaste(ref Layer? active, Layer layer, Action guard)
    {
        lock (Gate)
        {
            guard();
            if (active != layer || layer.ClipboardDirty) throw new IOException(L.Get("ClipboardBusy"));
            Refresh(layer);
            guard();
        }
    }

    public static void Shield(Layer layer)
    {
        lock (Gate) Replace(layer, new DataObject(), false, layer.ClipboardSequence);
    }

    public static void Return(ref Layer? active, Layer layer, Action guard)
    {
        lock (Gate)
        {
            guard();
            uint? sequence = null;
            if (active == layer)
            {
                Refresh(layer);
                guard();
                sequence = Publish(new DataObject(), layer.ClipboardSequence!.Value);
            }
            Replace(layer, new DataObject(), false, sequence);
        }
    }

    internal static IDataObject Copy(IDataObject? source)
    {
        var copy = new DataObject();
        if (source == null) throw new IOException(L.Get("ClipboardBusy"));
        try
        {
            foreach (string format in Formats)
            {
                if (!source.GetDataPresent(format)) continue;
                var data = source.GetData(format) ?? throw new IOException(L.Get("ClipboardBusy"));
                // WinForms 经 OLE 发布位图时需要同时提供可转换的本机图像格式。
                copy.SetData(format, format == DataFormats.Bitmap, data switch
                {
                    Image image => new Bitmap(image), string[] paths => paths.ToArray(), string text => text,
                    _ => throw new IOException(L.Get("ClipboardBusy"))
                });
            }
            if (copy.GetFormats(false).Length == 0 && source.GetFormats(false).Length > 0)
                throw new IOException(L.Get("ClipboardBusy"));
            return copy;
        }
        catch
        {
            if (copy.TryGetData<Bitmap>(DataFormats.Bitmap, false, out var image)) image.Dispose();
            throw;
        }
    }

    // 只等待短暂的读取占用。序号变化立即停止，绝不重试写入。
    internal static bool OpenStable(uint expected, Func<uint> sequence, Func<bool> open)
    {
        for (int i = 0; i < 6; i++)
        {
            if (i > 0) Thread.Sleep(10);
            if (sequence() != expected) return false;
            if (open()) return true;
        }
        return false;
    }

    // 复制期间若发生写入，绝不把另一任务的数据记到当前任务。仅识别当前作业内的应用写入。
    static void Refresh(Layer layer)
    {
        var sequence = GetClipboardSequenceNumber();
        try
        {
            if (layer.ClipboardSequence == sequence)
            {
                // 剪贴板可能已打开但尚未写入。即使序号未变也不能把缓存当成可粘贴内容。
                if (!OpenStable(sequence, GetClipboardSequenceNumber, () => OpenClipboard(0))) throw new IOException("open");
                try
                {
                    if (sequence != GetClipboardSequenceNumber() ||
                        sequence == 0 && (CountClipboardFormats() != 0 || Marshal.GetLastWin32Error() != 0))
                        throw new IOException();
                }
                finally { CloseClipboard(); }
                layer.ClipboardConflict = false;
                return;
            }
            if (sequence == 0 || layer.ClipboardDirty) throw new IOException();
            var owner = GetClipboardOwner();
            if (owner == 0 || !Layers.StartedByLayer(layer, owner)) throw new IOException("owner");
            if (layer.ManualClipboard)
            {
                // 接管期间即便本人复制过内容也不生成任务副本。
                layer.ClipboardSequence = sequence;
                return;
            }
            var data = Copy(Clipboard.GetDataObject());
            if (GetClipboardSequenceNumber() != sequence || GetClipboardOwner() != owner)
            {
                if (data.GetData(DataFormats.Bitmap, false) is Bitmap image) image.Dispose();
                throw new IOException();
            }
            Replace(layer, data, false, sequence);
        }
        catch (Exception error)
        {
            layer.ClipboardConflict = true;
            throw new IOException(L.Get("ClipboardBusy") + (Common.Testing ? $" [refresh:{(error.Message is "open" or "owner" ? error.Message : error.GetType().Name)}]" : ""), error);
        }
    }

    static uint Publish(IDataObject data, uint expected)
    {
        if (expected != GetClipboardSequenceNumber()) throw new IOException(L.Get("ClipboardBusy"));
        if (data.GetFormats(false).Length == 0)
        {
            // 新会话初始为空时，Clear 可能不推进序号。必须成功打开并核对格式数，不能把读取失败当空。
            if (!OpenClipboard(0)) throw new IOException(L.Get("ClipboardBusy"));
            try
            {
                if (GetClipboardSequenceNumber() != expected || !EmptyClipboard() || CountClipboardFormats() != 0)
                    throw new IOException(L.Get("ClipboardWriteFailed"));
            }
            finally { CloseClipboard(); }
            var cleared = GetClipboardSequenceNumber();
            if (!IsEmpty() || GetClipboardSequenceNumber() != cleared) throw new IOException(L.Get("ClipboardBusy"));
            return cleared;
        }
        // 禁止库在另一个应用释放剪贴板后用旧许可自动重试。
        Clipboard.SetDataObject(data, true, 0, 0);
        uint result = GetClipboardSequenceNumber();
        if (result == 0 || result == expected) throw new IOException(L.Get("ClipboardWriteFailed"));
        var text = data.GetData(DataFormats.UnicodeText, false) as string;
        if (text != null && Clipboard.GetText() != text || GetClipboardSequenceNumber() != result)
            throw new IOException(L.Get("ClipboardWriteFailed"));
        return result;
    }

    public static void Switch(ref Layer? active, Layer next, Action guard)
    {
        lock (Gate)
        {
            if (active == next && !next.ClipboardDirty) return;
            uint before = GetClipboardSequenceNumber();
            if (active is { } previous)
            {
                Refresh(previous);
                if (previous.ClipboardSequence != before) throw new IOException(L.Get("ClipboardBusy"));
            }
            // 读取上一任务的延迟格式可能耗时。取消后不得发布下一任务的内容。
            guard();
            try
            {
                if (active == null && !IsEmpty()) throw new IOException(L.Get("ClipboardBusy"));
                next.ClipboardSequence = Publish(next.Clipboard, before);
                next.ClipboardDirty = next.ClipboardConflict = false;
                CleanupConflict = false;
                active = next;
            }
            catch (Exception ex)
            {
                // 保留上一个已确认的归属。写入未决时不能在下一次激活中覆盖陌生版本。
                next.ClipboardConflict = true;
                throw new IOException(L.Get("ClipboardSwitchFailed"), ex);
            }
        }
    }

    public static void CheckRelease(Layer layer)
    {
        lock (Gate)
        {
            if (layer.ManualClipboard || layer.ClipboardSequence == GetClipboardSequenceNumber()) return;
            try { Refresh(layer); }
            catch (IOException) { layer.ClipboardConflict = true; }
        }
    }

    public static JsonObject Access(ref Layer? active, Layer layer, string? text, Action guard)
    {
        lock (Gate)
        {
            guard();
            bool current = active == layer;
            if (current && Layers.Rotation && VirtualWorkspace.Active != layer.Key)
                throw new IOException(L.Get("ClipboardBusy"));
            if (current) Refresh(layer);
            if (text != null)
            {
                var copy = new DataObject();
                if (text.Length != 0) copy.SetData(DataFormats.UnicodeText, false, text);
                uint? written = null;
                guard();
                // 非活动任务的内存写入同样要取得许可，避免暂停回执显示未提交但副本已变化。
                layer.Actions.Sending();
                if (current)
                {
                    try { written = Publish(copy, layer.ClipboardSequence!.Value); }
                    catch (Exception error)
                    {
                        layer.ClipboardConflict = true;
                        throw new IOException(L.Get("ClipboardWriteFailed"), error);
                    }
                }
                Replace(layer, copy, !current, written);
            }
            var reply = new JsonObject { ["version"] = layer.ClipboardVersion, ["pending"] = layer.ClipboardDirty,
                ["route"] = current ? "clipboard" : "memory" };
            if (text == null) reply["text"] = layer.Clipboard.GetData(DataFormats.UnicodeText, false) as string ?? "";
            return reply;
        }
    }

    static bool IsEmpty()
    {
        if (!OpenClipboard(0)) return false;
        try { return CountClipboardFormats() == 0 && Marshal.GetLastWin32Error() == 0; }
        finally { CloseClipboard(); }
    }

    [DllImport("user32.dll")] static extern bool OpenClipboard(nint window);
    [DllImport("user32.dll")] static extern bool CloseClipboard();
    [DllImport("user32.dll")] static extern bool EmptyClipboard();
    [DllImport("user32.dll", SetLastError = true)] static extern int CountClipboardFormats();
    [DllImport("user32.dll")] static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")] static extern nint GetClipboardOwner();
}
