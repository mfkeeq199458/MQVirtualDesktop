using System.Drawing.Imaging;
using System.Text.Json.Nodes;
using System.Security.Cryptography;

namespace MQVirtualDesktop;

/// <summary>比较三帧完整的遮罩像素。稳定仅供辅助判断，不能证明操作成功。</summary>
static class ScreenSettle
{
    // 只保存已遮罩、未绘制指针和编号的原始像素摘要。与逐像素检查一样忽略行尾填充。
    internal static unsafe byte[] Fingerprint(Bitmap frame)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var data = frame.LockBits(new Rectangle(Point.Empty, frame.Size), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        try
        {
            for (int y = 0; y < data.Height; y++)
                hash.AppendData(new ReadOnlySpan<byte>((byte*)data.Scan0 + (long)y * data.Stride, checked(data.Width * 3)));
            return hash.GetHashAndReset();
        }
        finally { frame.UnlockBits(data); }
    }

    public static JsonObject Wait(Func<Action, Bitmap> capture, int timeout, Action guard, byte[]? baseline = null, bool waitForChange = false)
    {
        long started = Environment.TickCount64;
        bool Expired() => Environment.TickCount64 - started >= timeout;
        void Pending() { guard(); if (Expired()) throw new OperationCanceledException(); }
        int matches = 0, samples = 0;
        Bitmap? prior = null;
        bool changed = false, failed = false;
        try
        {
            do
            {
                guard();
                Bitmap current;
                try { current = capture(Pending); }
                catch (Exception e) when (Expired() && e is OperationCanceledException or TimeoutException) { guard(); break; }
                catch (Exception e) when (e is not (AreaConflictException or WorkspaceChangedException) &&
                    e is InvalidOperationException or TimeoutException or System.ComponentModel.Win32Exception or System.Runtime.InteropServices.ExternalException)
                {
                    guard();
                    failed = true;
                    break;
                }
                samples++;
                try
                {
                    bool same = prior != null && EqualPixels(prior, current);
                    changed |= prior != null ? !same : baseline != null && !Fingerprint(current).AsSpan().SequenceEqual(baseline);
                    matches = same ? matches + 1 : 0;
                }
                finally { prior?.Dispose(); prior = current; }
                guard();
                long left = timeout - (Environment.TickCount64 - started);
                if (matches >= 2 && (!waitForChange || changed) || left <= 0) break;
                Thread.Sleep((int)Math.Min(left, 120));
            } while (Environment.TickCount64 - started < timeout);
        }
        finally { prior?.Dispose(); }
        // 第三帧可能阻塞到截止时间之后。即使像素一致，也不能报告在期限内稳定。
        long elapsed = Environment.TickCount64 - started;
        bool stable = !failed && matches >= 2 && elapsed < timeout && (!waitForChange || changed);
        string state = failed ? "capture_failed" : stable ? changed ? "changed_stable" : baseline != null ? "unchanged" : "stable"
            : changed ? "changing" : waitForChange && samples >= 3 ? "unchanged" : "timeout";
        return new() { ["stable"] = failed ? null : stable, ["changed"] = failed ? null : changed,
            ["state"] = state, ["samples"] = samples, ["elapsedMs"] = elapsed };
    }

    // 每行只比较有效 RGB 像素，忽略行尾对齐填充。缩略图可能漏掉光标或单个字符的变化。
    internal static unsafe bool EqualPixels(Bitmap a, Bitmap b)
    {
        if (a.Size != b.Size) return false;
        var box = new Rectangle(Point.Empty, a.Size);
        var first = a.LockBits(box, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        try
        {
            var second = b.LockBits(box, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            try
            {
                int bytes = checked(box.Width * 3);
                for (int y = 0; y < box.Height; y++)
                {
                    var x = new ReadOnlySpan<byte>((byte*)first.Scan0 + (long)y * first.Stride, bytes);
                    var z = new ReadOnlySpan<byte>((byte*)second.Scan0 + (long)y * second.Stride, bytes);
                    if (!x.SequenceEqual(z)) return false;
                }
                return true;
            }
            finally { b.UnlockBits(second); }
        }
        finally { a.UnlockBits(first); }
    }
}
