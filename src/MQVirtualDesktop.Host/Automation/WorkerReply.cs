using System.Buffers;
using System.Diagnostics;
using System.Text;

namespace MQVirtualDesktop;

/// <summary>按管道可用字节读取，直接识别换行。完整行再解码，不等待下一次写入填满字符缓冲区。</summary>
sealed class WorkerReply(Stream input)
{
    public const int Limit = 4_000_000;
    public const int RequestLimit = 131072;
    static readonly UTF8Encoding Utf8 = new(false, true);
    readonly byte[] buffer = new byte[4096];
    int offset, length;

    internal string? Read(int maximum, CancellationToken cancel, Action? waiting = null)
    {
        // 一个 UTF-16 代码单元至多占 3 个 UTF-8 字节，另允许末尾一个 CR。
        int bound = checked(maximum * 3 + 1);
        var line = new ArrayBufferWriter<byte>(Math.Min(bound, 4096));
        while (true)
        {
            cancel.ThrowIfCancellationRequested();
            if (offset == length)
            {
                var pending = input.ReadAsync(buffer.AsMemory(), cancel);
                if (pending.IsCompletedSuccessfully) length = pending.Result;
                else
                {
                    var task = pending.AsTask();
                    while (!task.IsCompleted)
                        if (Task.WaitAny([task], 60, cancel) < 0) waiting?.Invoke();
                    length = task.GetAwaiter().GetResult();
                }
                offset = 0;
                if (length == 0)
                {
                    if (line.WrittenCount == 0) return null;
                    throw new IOException(L.Get("WorkerSilent"));
                }
            }
            var remaining = buffer.AsSpan(offset, length - offset);
            int end = remaining.IndexOf((byte)'\n');
            int take = end < 0 ? remaining.Length : end;
            if (take > bound - line.WrittenCount) throw new IOException(L.Get("WorkerSilent"));
            if (take != 0) line.Write(remaining[..take]);
            offset += take;
            if (end < 0) continue;
            offset++;
            var bytes = line.WrittenSpan;
            if (bytes.Length > 0 && bytes[^1] == '\r') bytes = bytes[..^1];
            try
            {
                if (Utf8.GetCharCount(bytes) > maximum) throw new IOException(L.Get("WorkerSilent"));
                return Utf8.GetString(bytes);
            }
            catch (DecoderFallbackException ex) { throw new IOException(L.Get("WorkerSilent"), ex); }
        }
    }

    // 进程可能在检查和终止之间自行退出。回收异常不能导致计时器线程或相邻任务退出。
    internal static void Stop(Process worker, int grace = 0)
    {
        static void Close(Action action)
        {
            try { action(); }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
        Close(() =>
        {
            if (!worker.HasExited && (grace == 0 || !worker.WaitForExit(grace))) worker.Kill();
        });
        // 先关闭底层流，避免释放写入器时把已取消的缓冲内容送入管道。
        Close(() => worker.StandardInput.BaseStream.Dispose());
        Close(() => worker.StandardInput.Dispose());
        Close(() => worker.StandardOutput.Dispose());
    }
}
