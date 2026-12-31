#Requires -Version 7.0
param(
    [Parameter(Mandatory)][ValidateSet('Install','Upgrade','Restore','Uninstall')] [string] $Action,
    [Parameter(Mandatory)][string] $Directory,
    [string] $Backup
)
$ErrorActionPreference = 'Stop'
try {
    $locale = if ([string]::IsNullOrWhiteSpace($env:MQVD_LANGUAGE)) {
        [cultureinfo]::CurrentUICulture
    } else { [cultureinfo]::GetCultureInfo($env:MQVD_LANGUAGE.Trim()) }
    $zh = $locale.TwoLetterISOLanguageName -eq 'zh'
} catch [Globalization.CultureNotFoundException] { $zh = $false }
$target = [IO.Path]::TrimEndingDirectorySeparator($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Directory))
if ($Backup) { $Backup = [IO.Path]::TrimEndingDirectorySeparator($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Backup)) }
if ($Action -in 'Upgrade','Restore' -and !$Backup) { throw ($zh ? "请使用 -Backup 指定备份目录。" : 'Specify -Backup') }

# 新版只允许 images 下的指定配图。旧版仍按原有的单层清单核验。
function Confirm-MQPackage([string] $Folder) {
    $item = Get-Item -LiteralPath $Folder -Force
    $files = @(Get-ChildItem -LiteralPath $Folder -Force)
    if (!$item.PSIsContainer -or $item.LinkType -or ($files | Where-Object { $_.LinkType -or ($_.PSIsContainer -and $_.Name -cne 'images') })) {
        throw ($zh ? "安装目录不安全，发现链接或子目录 $Folder" : "Unsafe package directory $Folder")
    }
    $product = 'MQVirtualDesktop'
    $required = @("$product.exe", "$product.Host.exe", "$product.dll", "$product.Host.dll",
        "$product.deps.json", "$product.Host.deps.json", "$product.runtimeconfig.json", "$product.Host.runtimeconfig.json",
        "$product-skill.zip", "Setup-$product.ps1")
    if ('images' -cin $files.Name) {
        $images = Get-Item -LiteralPath (Join-Path $Folder 'images') -Force
        $pictures = @(Get-ChildItem -LiteralPath $images.FullName -Force)
        if (!$images.PSIsContainer -or $images.LinkType -or ($pictures | Where-Object { $_.PSIsContainer -or $_.LinkType })) {
            throw ($zh ? "配图目录不安全。" : 'Unsafe image directory')
        }
        $files = @($files | Where-Object { !$_.PSIsContainer }) + $pictures
        $required += @('使用说明.md','UserGuide.md','版本更新.md','images/fullscreen-zh.jpg',
            'images/zoom-zh.jpg','images/pan-zh.jpg','images/multiwindow-zh.jpg')
    } else {
        $required += @("$product-Guide.md", "$($product)使用说明.md")
        if ('版本更新.md' -cin $files.Name) { $required += '版本更新.md' }
    }
    $paths = @($files | ForEach-Object { [IO.Path]::GetRelativePath($item.FullName, $_.FullName).Replace('\','/') })
    # 旧版备份中的附加文件存在时仍须逐项核验。
    if ("$($product)验收记录.md" -cin $files.Name) { $required += "$($product)验收记录.md" }
    if ('注销桌面.cmd' -cin $files.Name) { $required += '注销桌面.cmd' }
    if ('LICENSE' -cin $files.Name) { $required += 'LICENSE' }
    $names = @('SHA256SUMS.txt')
    foreach ($line in Get-Content -LiteralPath (Join-Path $Folder 'SHA256SUMS.txt') -Encoding utf8) {
        if ($line -notmatch '^([A-Fa-f0-9]{64})  ((?:images/)?[\w.-]+)$') { throw ($zh ? "文件校验清单无效。" : 'Invalid manifest') }
        $hash, $name = $Matches[1], $Matches[2]
        if ($name -cnotin $required -or $name -in $names -or $name -cnotin $paths -or
            (Get-FileHash -LiteralPath (Join-Path $Folder $name)).Hash -ne $hash) { throw ($zh ? "文件缺失、内容已修改或名称不符 $name" : "Modified file $name") }
        $names += $name
    }
    if ($names.Count -ne $files.Count -or ($required | Where-Object { $_ -cnotin $names })) {
        throw ($zh ? "目录内容与发布包不一致 $Folder" : "Unexpected package contents $Folder")
    }
    $products = @($files | Where-Object { $_.Extension -in '.dll','.exe' } | ForEach-Object { $_.VersionInfo.ProductVersion } | Sort-Object -Unique)
    if ($products.Count -ne 1 -or !$products[0]) { throw ($zh ? "程序版本不一致。" : 'Inconsistent application versions') }
    return $files
}

function Copy-MQPackage([string] $Source, [string] $Destination) {
    $files = Confirm-MQPackage $Source
    if (Test-Path -LiteralPath $Destination) { throw ($zh ? "目标目录已存在 $Destination" : "Destination exists $Destination") }
    if ($Destination.StartsWith(([IO.Path]::TrimEndingDirectorySeparator($Source) + [IO.Path]::DirectorySeparatorChar),
        [StringComparison]::OrdinalIgnoreCase)) { throw ($zh ? "目标目录不能位于源目录内。" : 'Choose a destination outside the source package') }
    New-Item -ItemType Directory -Path $Destination | Out-Null
    if (Test-Path -LiteralPath (Join-Path $Source 'images') -PathType Container) {
        New-Item -ItemType Directory -Path (Join-Path $Destination 'images') | Out-Null
    }
    foreach ($file in $files) {
        $relative = [IO.Path]::GetRelativePath($Source, $file.FullName)
        Copy-Item -LiteralPath $file.FullName -Destination (Join-Path $Destination $relative)
    }
    $null = Confirm-MQPackage $Destination
}

if ($Action -eq 'Install') { Copy-MQPackage $PSScriptRoot $target; return }
if ($Action -eq 'Restore') { Copy-MQPackage $Backup $target; return }
$data = Join-Path $env:LOCALAPPDATA 'MQVirtualDesktop'
if ((Test-Path -LiteralPath (Join-Path $data 'startup.pending')) -or
    (Test-Path -LiteralPath (Join-Path $data 'agent.pending')) -or
    ((Test-Path -LiteralPath $data -PathType Container) -and
     (Get-ChildItem -LiteralPath $data -File -Force -Filter '*.lnk.held' | Select-Object -First 1))) {
    throw ($zh ? "请先核对并恢复暂存的启动项，再升级或卸载。$data" : "Resolve pending startup changes before upgrading or uninstalling. $data")
}
$installed = Confirm-MQPackage $target
if ((Get-Item -LiteralPath $target).FullName -eq $PSScriptRoot) { throw ($zh ? "请从单独解压的发布目录运行安装脚本。" : 'Run setup from a separate package') }
foreach ($process in Get-Process -Name 'MQVirtualDesktop','MQVirtualDesktop.Host' -ErrorAction SilentlyContinue) {
    if (!$process.Path -or (Split-Path $process.Path) -eq (Get-Item -LiteralPath $target).FullName) {
        throw ($zh ? "请先退出正在使用安装目录的程序。" : 'Exit the running client and host before continuing.')
    }
}
if ($Action -eq 'Upgrade') {
    $null = Confirm-MQPackage $PSScriptRoot
    $stage = "$target.stage-$([guid]::NewGuid().ToString('N'))"
    if ((Test-Path -LiteralPath $Backup) -or [IO.Path]::GetPathRoot($Backup) -ne [IO.Path]::GetPathRoot($target) -or
        (Split-Path $Backup) -ne (Split-Path $target)) { throw ($zh ? "请使用与安装目录同级且不存在的新目录作为备份。" : 'Use a new sibling directory as backup') }
    Copy-MQPackage $PSScriptRoot $stage
    # 同级目录的改名必须拒绝已被其他进程创建的目的地，不能把安装目录移入其中。
    [IO.Directory]::Move($target, $Backup)
    try { [IO.Directory]::Move($stage, $target) }
    catch { if (!(Test-Path -LiteralPath $target)) { [IO.Directory]::Move($Backup, $target) }; throw }
    return
}
# 先核对整包文件是否占用，持有只允许删除共享的句柄，避免卸载一半才发现另一文件被锁。
$handles = [Collections.Generic.List[IO.FileStream]]::new()
try {
    foreach ($file in $installed) {
        if ($file.Attributes -band ([IO.FileAttributes]::ReadOnly -bor [IO.FileAttributes]::Hidden -bor [IO.FileAttributes]::System)) {
            throw ($zh ? "受保护的文件无法卸载 $($file.Name)" : "Cannot uninstall protected file $($file.Name)")
        }
        try {
            $handles.Add([IO.File]::Open($file.FullName, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Delete))
        } catch [IO.IOException] {
            throw ($zh ? "请关闭占用文件的程序，再重新卸载 $($file.Name)" : "Close applications using $($file.Name) before uninstalling")
        }
    }
    foreach ($file in $installed) { Remove-Item -LiteralPath $file.FullName }
} finally { foreach ($handle in $handles) { $handle.Dispose() } }
if (Test-Path -LiteralPath (Join-Path $target 'images') -PathType Container) {
    [IO.Directory]::Delete((Join-Path $target 'images'), $false)
}
[IO.Directory]::Delete($target, $false)
