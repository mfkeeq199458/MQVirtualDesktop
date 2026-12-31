using System.Diagnostics;
using System.Runtime.InteropServices;

namespace MQVirtualDesktop;

// 只从本进程所在的 Windows 父会话查询，绝不接受调用方提供的注销编号。
internal static class LocalSession
{
    internal readonly record struct Child(int Parent, int Id, long Logon);
    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode)]
    static extern bool WTSQuerySessionInformation(nint server, int session, int info, out nint buffer, out int size);
    [DllImport("wtsapi32.dll")] static extern void WTSFreeMemory(nint buffer);
    [DllImport("wtsapi32.dll", SetLastError = true)] static extern bool WTSLogoffSession(nint server, int session, bool wait);

    // WTSSessionInfoEx，Windows x64 的 WTSINFOEXW 第一级，联合体按 8 字节对齐。
    [StructLayout(LayoutKind.Explicit)]
    struct Info
    {
        [FieldOffset(0)] internal int Level;
        [FieldOffset(8)] internal int Id;
        [FieldOffset(12)] internal int State;
        [FieldOffset(16)] internal int Flags;
        [FieldOffset(168)] internal long Logon;
    }

    static Info? Read(int session)
    {
        if (session <= 0 || !Environment.Is64BitProcess ||
            !WTSQuerySessionInformation(0, session, 25, out var ptr, out var bytes)) return null;
        try
        {
            if (ptr == 0 || bytes < Marshal.SizeOf<Info>()) return null;
            var info = Marshal.PtrToStructure<Info>(ptr);
            return info.Level == 1 && info.Id == session ? info : null;
        }
        finally { WTSFreeMemory(ptr); }
    }

    internal enum Phase { Unknown, Unlocked, Locked, Disconnected }

    internal static Phase Classify(int? state, int? flags) => (state, flags) switch
    {
        (0, 1) => Phase.Unlocked,
        (0, 0) => Phase.Locked,
        (4, _) => Phase.Disconnected,
        _ => Phase.Unknown
    };

    internal static (Phase State, long Logon) Snapshot(int session) =>
        Read(session) is { } info ? (Classify(info.State, info.Flags), info.Logon) : default;

    internal static bool Unlocked(int session) => Read(session) is { State: 0, Flags: 1 };
    internal static bool CurrentUnlocked()
    {
        using var self = Process.GetCurrentProcess();
        return Unlocked(self.SessionId);
    }

    internal static Child? CurrentChild()
    {
        using var self = Process.GetCurrentProcess();
        int parent = self.SessionId;
        if (!Common.WTSGetChildSessionId(out var id) || id is 0 or > int.MaxValue || id == parent ||
            Read((int)id) is not { Logon: > 0 } info) return null;
        return new(parent, (int)id, info.Logon);
    }

    internal static bool Matches(Child expected, Child? current) =>
        expected.Parent > 0 && expected.Id > 0 && expected.Id != expected.Parent && expected.Logon > 0 && expected == current;

    internal static void SignOut(Child expected)
    {
        if (!Unlocked(expected.Parent) || !Matches(expected, CurrentChild()))
            throw new InvalidOperationException(L.Get("VerifyLink"));
        if (!WTSLogoffSession(0, expected.Id, false)) throw new InvalidOperationException(L.Get("EndRejected"));
    }
}
