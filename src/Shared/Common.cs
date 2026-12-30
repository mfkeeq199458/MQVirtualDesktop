using System.Runtime.InteropServices;

namespace MQVirtualDesktop;

/// <summary>宿主与客户端共享的部署约定、会话状态和 Windows 会话查询。</summary>
internal static class Common
{
    public static bool Testing { get; set; }
    public const string HostMutex = @"Local\MQVirtualDesktop.Host";
    public const string SeatMutex = @"Local\MQVirtualDesktop.Seat";
    public static bool SeatReserved()
    {
        if (!Mutex.TryOpenExisting(SeatMutex, out var handle)) return false;
        handle.Dispose();
        return true;
    }

    public const string AgentPipe = "MQVirtualDesktop-Agent";
    public const string AutostartValue = "MQVirtualDesktopAgent";
    public const string AutostartKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public const string LogonScriptKey = "Environment";
    public const string LogonScriptValue = "UserInitMprLogonScript";
    public const string SessionInfoKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\SessionInfo";

    public static readonly string DataDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MQVirtualDesktop");
    public static readonly HostState State = new(DataDir);

    public const int TileWidth = 1440, TileHeight = 900, TileGap = 120, TileColumns = 2, TileRows = 2, TaskbarAllowance = 48;

    public static int CanvasWidth => TileColumns * TileWidth + (TileColumns + 1) * TileGap;
    public static int CanvasHeight => TileRows * TileHeight + (TileRows + 1) * TileGap + TaskbarAllowance;

    [DllImport("wtsapi32.dll", SetLastError = true)]
    public static extern bool WTSIsChildSessionsEnabled(out bool enabled);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    public static extern bool WTSGetChildSessionId(out uint sessionId);
    public static bool NoChild()
    {
        bool found = WTSGetChildSessionId(out var id);
        return id == uint.MaxValue && (found || Marshal.GetLastWin32Error() == 1168);
    }
}
