#Requires -Version 7.0
param([ValidateRange(1, 2147483647)][int[]] $TestSessionId = @())
# 实机验收前后只查询状态。不会读取窗口或登录命令，不尝试关闭进程或修复配置。
$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw '仅支持 Windows' }
if (!('MQVirtualDesktopVerification.Session' -as [type])) {
    Add-Type -TypeDefinition @'
using System.Runtime.InteropServices;
namespace MQVirtualDesktopVerification {
    public static class Session {
        [DllImport("wtsapi32.dll", SetLastError=true)]
        public static extern bool WTSIsChildSessionsEnabled(out bool enabled);
        [DllImport("wtsapi32.dll", SetLastError=true)]
        public static extern bool WTSGetChildSessionId(out uint session);
    }
}
'@
}
function Test-MQVirtualDesktopEntry([string] $Key, [string] $Name) {
    $handle = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey($Key)
    if (!$handle) { return $false }
    try { return $Name -in $handle.GetValueNames() }
    finally { $handle.Dispose() }
}
$enabled = $false
$child = [uint32]0
$supported = [MQVirtualDesktopVerification.Session]::WTSIsChildSessionsEnabled([ref]$enabled)
$found = [MQVirtualDesktopVerification.Session]::WTSGetChildSessionId([ref]$child)
$errorCode = [Runtime.InteropServices.Marshal]::GetLastWin32Error()
$empty = $child -eq [uint32]::MaxValue -and ($found -or $errorCode -eq 1168)
$processes = @(Get-Process -Name 'MQVirtualDesktop','MQVirtualDesktop.Host' -ErrorAction SilentlyContinue)
# 已连接的 Codex 在没有桌面时也保留 stdio 客户端。只识别同会话的固定启动方式。
$mcpClients = 0
if ($empty -and $processes.Count -and !($processes | Where-Object ProcessName -eq 'MQVirtualDesktop.Host')) {
    $currentSession = (Get-Process -Id $PID).SessionId
    foreach ($client in $processes) {
        if ($client.SessionId -ne $currentSession -or !$client.Path) { continue }
        $entry = Get-CimInstance Win32_Process -Filter "ProcessId=$($client.Id) AND Name='MQVirtualDesktop.exe'"
        if (!$entry -or $entry.ExecutablePath -ne $client.Path -or
            $entry.CommandLine -cne ('"' + $client.Path + '" mcp --codex')) { continue }
        $parent = Get-Process -Id $entry.ParentProcessId -ErrorAction SilentlyContinue
        if ($parent -and $parent.ProcessName -eq 'codex' -and $parent.SessionId -eq $currentSession -and
            $parent.StartTime -le $client.StartTime -and !$client.HasExited) { $mcpClients++ }
    }
}
$scriptEntry = Test-MQVirtualDesktopEntry 'Environment' 'UserInitMprLogonScript'
$agentEntry = Test-MQVirtualDesktopEntry 'Software\Microsoft\Windows\CurrentVersion\Run' 'MQVirtualDesktopAgent'
# 仅读取根目录下匹配普通权限定向入口的名称，不输出用户名、定义或参数。
$scheduler = New-Object -ComObject Schedule.Service
$scheduler.Connect()
$targeted = @($scheduler.GetFolder('\').GetTasks(1) | Where-Object { $_.Name -match '^MQVirtualDesktop-[a-f0-9]{32}$' }).Count
$pending = (Test-Path -LiteralPath (Join-Path $env:LOCALAPPDATA 'MQVirtualDesktop/startup.pending')) -or
    (Test-Path -LiteralPath (Join-Path $env:LOCALAPPDATA 'MQVirtualDesktop/agent.pending'))
# 会话标记可能在注销后由系统保留。仅检查指定编号的键是否存在，不读取内容或清理它们。
foreach ($number in $TestSessionId) {
    $session = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\SessionInfo\$number"
    [pscustomobject]@{
        TestSession = $number
        StartupHasBeenRun = Test-Path -LiteralPath (Join-Path $session 'StartupHasBeenRun')
        RunStuffHasBeenRun = Test-Path -LiteralPath (Join-Path $session 'RunStuffHasBeenRun')
    }
}
$data = Join-Path $env:LOCALAPPDATA 'MQVirtualDesktop'
$held = 0
$temporary = 0
if (Test-Path -LiteralPath $data) {
    $held = @(Get-ChildItem -LiteralPath $data -File -Force -Filter '*.lnk.held').Count
    $temporary = @(Get-ChildItem -LiteralPath $data -File -Force -Filter '*.tmp' |
        Where-Object { $_.Name -match '^(host\.json|startup\.pending|agent\.pending)\.[a-f0-9]{32}\.tmp$' }).Count
}
[pscustomobject]@{
    ParentSession = (Get-Process -Id $PID).SessionId
    Enabled = $supported -and $enabled
    NoChild = $empty
    Processes = $processes.Count
    CodexMcpClients = $mcpClients
    LoginScript = $scriptEntry
    AgentRun = $agentEntry
    TargetedTasks = $targeted
    PendingRecovery = $pending
    HeldShortcuts = $held
    TempFiles = $temporary
}
if (!$supported -or !$enabled -or !$empty -or $processes.Count -ne $mcpClients -or $scriptEntry -or $agentEntry -or $targeted -or $pending -or $held -or $temporary) {
    throw '未确认环境空闲，停止实机验收。请先核实会话和任务归属。'
}
