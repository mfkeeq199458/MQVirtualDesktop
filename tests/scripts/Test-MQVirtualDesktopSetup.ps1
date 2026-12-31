#Requires -Version 7.0
param([Parameter(Mandatory)][string] $Package,
    [Parameter(Mandatory)][string] $Sandbox)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath $Sandbox).Path
$work = Join-Path $root ("安装 回退-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $work | Out-Null
$setup = Join-Path $Package 'Setup-MQVirtualDesktop.ps1'
$target = Join-Path $work 'MQVirtualDesktop'
$backup = Join-Path $work 'old'
# 只接受本场景预期的拒绝原因，不能把脚本或环境故障当作保护生效。
function Confirm-MQRefusal([scriptblock] $Operation, [string] $Reason) {
    try { & $Operation }
    catch {
        if (!$Reason -or $_.Exception.Message -notmatch "^($Reason)") { throw }
        return
    }
    throw 'An unsafe installation operation was not rejected'
}
function Confirm-InstalledPackage {
    if (Compare-Object (Get-ChildItem -LiteralPath $Package -Force).Name (Get-ChildItem -LiteralPath $target -Force).Name -CaseSensitive) {
        throw 'Unexpected installed files'
    }
    foreach ($file in Get-ChildItem -LiteralPath $Package -File -Recurse) {
        $relative = [IO.Path]::GetRelativePath($Package, $file.FullName)
        if ((Get-FileHash -LiteralPath $file.FullName).Hash -ne (Get-FileHash -LiteralPath (Join-Path $target $relative)).Hash) {
            throw $file.Name
        }
    }
    & "$PSScriptRoot/Test-MQVirtualDesktopMcp.ps1" $target
}
& $setup Install $target
Confirm-InstalledPackage
$originalLanguage = $env:MQVD_LANGUAGE
try {
    foreach ($language in 'en','zh-CN','zh-TW','fr-FR','invalid!') {
        $env:MQVD_LANGUAGE = $language
        try { & $setup Install $target; throw 'Duplicate installation allowed' }
        catch {
            $expected = $language -in 'zh-CN','zh-TW' ? '目标目录已存在' : 'Destination exists'
            if (!$_.Exception.Message.StartsWith($expected)) { throw }
        }
    }
} finally { $env:MQVD_LANGUAGE = $originalLanguage }
# 用测试进程的临时资料目录模拟中断。升级与卸载都必须保留原程序和待恢复文件。
$localData = $env:LOCALAPPDATA
$testData = (New-Item -ItemType Directory -Path (Join-Path $work 'profiles')).FullName
try {
    $env:LOCALAPPDATA = $testData
    $data = (New-Item -ItemType Directory -Path (Join-Path $testData 'MQVirtualDesktop')).FullName
    $pendingReason = '请先核对并恢复暂存的启动项|Resolve pending startup changes'
    foreach ($name in 'startup.pending','agent.pending','orphan.lnk.held') {
        $pending = Join-Path $data $name
        Set-Content -LiteralPath $pending -Value 'fixture'
        Confirm-MQRefusal { & $setup Upgrade $target $backup } $pendingReason
        Confirm-MQRefusal { & $setup Uninstall $target } $pendingReason
        if ((Get-Content -LiteralPath $pending) -cne 'fixture' -or !(Test-Path -LiteralPath $target) -or
            (Test-Path -LiteralPath $backup)) { throw "Startup recovery files or package changed $name" }
        Remove-Item -LiteralPath $pending
    }
    [IO.Directory]::Delete($data, $false)
} finally { $env:LOCALAPPDATA = $localData }
[IO.Directory]::Delete($testData, $false)
$backupReason = '请使用与安装目录同级|Use a new sibling directory'
$contentsReason = '目录内容与发布包不一致|Unexpected package contents'
Confirm-MQRefusal { & $setup Restore (Join-Path $target 'nested') $target } '目标目录不能位于源目录内|Choose a destination outside'
Confirm-MQRefusal { & $setup Upgrade $target (Join-Path $target 'backup') } $backupReason
$extra = Join-Path $target 'user.txt'
Set-Content -LiteralPath $extra 'keep'
Confirm-MQRefusal { & $setup Uninstall $target } $contentsReason
if ((Get-Content -LiteralPath $extra) -ne 'keep') { throw 'Unexpected removal' }
Remove-Item -LiteralPath $extra
$extraImage = Join-Path $target 'images/extra.jpg'
Set-Content -LiteralPath $extraImage 'keep'
Confirm-MQRefusal { & $setup Uninstall $target } $contentsReason
if ((Get-Content -LiteralPath $extraImage) -ne 'keep') { throw 'Unexpected image removal' }
Remove-Item -LiteralPath $extraImage
$guide = Join-Path $target 'UserGuide.md'
Add-Content -LiteralPath $guide -Value 'fixture'
$modifiedReason = '文件缺失、内容已修改或名称不符|Modified file'
Confirm-MQRefusal { & $setup Upgrade $target $backup } $modifiedReason
Confirm-MQRefusal { & $setup Uninstall $target } $modifiedReason
if (!(Test-Path -LiteralPath $guide) -or (Test-Path -LiteralPath $backup)) { throw 'Modified package changed' }
Copy-Item -LiteralPath (Join-Path $Package 'UserGuide.md') -Destination $guide
$picture = Join-Path $target 'images/zoom-zh.jpg'
Set-Content -LiteralPath $picture 'modified'
Confirm-MQRefusal { & $setup Uninstall $target } $modifiedReason
Copy-Item -LiteralPath (Join-Path $Package 'images/zoom-zh.jpg') -Destination $picture
# 即使文件和清单同时缺失也不是完整备份。
$manifest = Join-Path $target 'SHA256SUMS.txt'
$runtime = Join-Path $target 'MQVirtualDesktop.runtimeconfig.json'
$entries = Get-Content -LiteralPath $manifest -Encoding utf8
Remove-Item -LiteralPath $runtime
$entries | Where-Object { $_ -notlike '*  MQVirtualDesktop.runtimeconfig.json' } | Set-Content -LiteralPath $manifest -Encoding utf8
Confirm-MQRefusal { & $setup Restore $backup $target } $contentsReason
if (Test-Path -LiteralPath $backup) { throw 'Incomplete package copied' }
Copy-Item -LiteralPath (Join-Path $Package 'MQVirtualDesktop.runtimeconfig.json') -Destination $runtime
Copy-Item -LiteralPath (Join-Path $Package 'SHA256SUMS.txt') -Destination $manifest
Confirm-InstalledPackage
# 清单可读但不允许删除。卸载必须在移除第一个文件前发现占用。
$locked = [IO.File]::Open($manifest, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
try { Confirm-MQRefusal { & $setup Uninstall $target } '请关闭占用文件的程序|Close applications using' }
finally { $locked.Dispose() }
Confirm-InstalledPackage
& $setup Uninstall $target
if (Test-Path -LiteralPath $target) { throw 'Uninstall failed' }
& $setup Install $target
& $setup Upgrade ($target + [IO.Path]::DirectorySeparatorChar) $backup
Confirm-InstalledPackage
Confirm-MQRefusal { & $setup Upgrade $target $backup } $backupReason
& $setup Uninstall $target
& $setup Restore $target $backup
Confirm-InstalledPackage
& $setup Uninstall $target
if (Test-Path -LiteralPath $target) { throw 'Rollback removal failed' }
# 还原应保留原备份。验证成功后只清除此脚本新建的测试副本。
if (!(Test-Path -LiteralPath $backup)) { throw 'Backup removed during restore' }
& $setup Uninstall $backup
[IO.Directory]::Delete($work, $false)
Write-Output 'Install, pending startup recovery, locked, extra and modified files, incomplete manifest, nested path, upgrade, backup, restore, uninstall OK'
