#Requires -Version 7.0
param([string] $Version)
$ErrorActionPreference = 'Stop'
if (!$IsWindows -or [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture -ne 'X64') {
    throw '请在 Windows x64 PowerShell 上构建'
}
if (!$Version) { $Version = ([xml](Get-Content -LiteralPath "$PSScriptRoot/../src/Directory.Build.props" -Raw)).Project.PropertyGroup.Version }
if ($Version -cnotmatch '^[0-9]+\.[0-9]+\.[0-9]+(-[a-z]+\.[0-9]+|\-nightly\.\d{8}\.\d+\.\d+)?$') { throw '版本号无效' }
$root = Split-Path $PSScriptRoot -Parent
Push-Location $root
try {
    $name = "MQVirtualDesktop-$Version-win-x64"
    $out = Join-Path $root "dist/$name"
    $zip = "$out.zip"
    $check = Join-Path $root "dist/check-$Version"
    foreach ($path in $out, $zip, "$zip.sha256", $check) {
        if (Test-Path -LiteralPath $path) { throw '输出路径已存在，请使用新的版本号' }
    }
    # 项目只依赖 SDK 内置的目标框架。使用空的本机源，避免隐式访问用户的外部包源。
    $offline = Join-Path $root 'dist/offline-source'
    New-Item -ItemType Directory -Path $offline -Force | Out-Null
    dotnet restore MQVirtualDesktop.slnx --source $offline "-p:Version=$Version" -p:NuGetAudit=false
    if ($LASTEXITCODE) { throw '本地还原失败' }
    # 在编译阶段关闭符号并完整重编，避免发布时沿用带本机 PDB 路径的开发程序集。
    dotnet build MQVirtualDesktop.slnx -c Release -m:1 --no-restore --no-incremental -p:DebugType=none -p:DebugSymbols=false "-p:Version=$Version"
    if ($LASTEXITCODE) { throw '编译失败' }
    foreach ($test in 'MQVirtualDesktop.Offline.Tests','MQVirtualDesktop.Host.Tests') {
        dotnet run --project "tests/$test" -c Release --no-build
        if ($LASTEXITCODE) { throw $test }
    }
    $startupTest = Join-Path $root 'dist/startup-tests'
    New-Item -ItemType Directory -Path $startupTest -Force | Out-Null
    dotnet run --project tests/MQVirtualDesktop.Startup.Tests -c Release --no-build -- $startupTest
    if ($LASTEXITCODE) { throw '启动项冲突与恢复检查失败' }
    foreach ($project in 'Client','Host') {
        dotnet publish "src/MQVirtualDesktop.$project" -c Release -o $out --no-build -p:DebugType=none -p:DebugSymbols=false "-p:Version=$Version"
        if ($LASTEXITCODE) { throw $project }
    }
    foreach ($file in 'MQVirtualDesktop.exe','MQVirtualDesktop.Host.exe','MQVirtualDesktop.dll','MQVirtualDesktop.Host.dll') {
        $actual = [Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $out $file)).ProductVersion
        if ($actual -cne $Version) { throw "文件版本不一致 $file" }
        if ($file.EndsWith('.dll')) {
            $stream = [IO.File]::OpenRead((Join-Path $out $file))
            try {
                $pe = [Reflection.PortableExecutable.PEReader]::new($stream)
                try {
                    if ($pe.ReadDebugDirectory() | Where-Object { $_.Type -in 'CodeView','EmbeddedPortablePdb' }) {
                        throw "程序集含调试符号或本机符号路径 $file"
                    }
                } finally { $pe.Dispose() }
            } finally { $stream.Dispose() }
        }
    }
    & ./tests/scripts/Test-MQVirtualDesktopMcp.ps1 $out -Extended
    & ./tests/scripts/Test-MQVirtualDesktopLanguages.ps1 $out
    $guards = Start-Process -FilePath (Join-Path $out 'MQVirtualDesktop.Host.exe') -ArgumentList 'check-guards' -WindowStyle Hidden -PassThru -Wait
    if ($guards.ExitCode) { throw '登录期限和停机准入检查失败' }
    Compress-Archive -LiteralPath 'skills/mqvirtualdesktop' -DestinationPath (Join-Path $out 'MQVirtualDesktop-skill.zip')
    $skill = [IO.Compression.ZipFile]::OpenRead((Join-Path $out 'MQVirtualDesktop-skill.zip'))
    try {
        if (Compare-Object @('mqvirtualdesktop/SKILL.md','mqvirtualdesktop/agents/openai.yaml') $skill.Entries.FullName -CaseSensitive) {
            throw '技能包清单不一致'
        }
    }
    finally { $skill.Dispose() }
    '@start "" "%~dp0MQVirtualDesktop.Host.exe" emergency-signout' | Set-Content -LiteralPath (Join-Path $out '注销桌面.cmd') -Encoding ascii
    Copy-Item -LiteralPath 'tools/Setup-MQVirtualDesktop.ps1' -Destination $out
    Copy-Item -LiteralPath 'LICENSE' -Destination $out
    Copy-Item -LiteralPath 'CHANGELOG.md' -Destination "$out/版本更新.md"
    Copy-Item -LiteralPath '使用说明.md','UserGuide.md' -Destination $out
    $pictures = 'fullscreen-zh.jpg','zoom-zh.jpg','pan-zh.jpg','multiwindow-zh.jpg'
    New-Item -ItemType Directory -Path "$out/images" | Out-Null
    foreach ($picture in $pictures) { Copy-Item -LiteralPath "images/$picture" -Destination "$out/images" }
    # 限定发布内容，防止把开发配置、测试工具或临时文件一并交付。
    $expected = @(
        'MQVirtualDesktop.exe', 'MQVirtualDesktop.dll', 'MQVirtualDesktop.deps.json', 'MQVirtualDesktop.runtimeconfig.json',
        'MQVirtualDesktop.Host.exe', 'MQVirtualDesktop.Host.dll', 'MQVirtualDesktop.Host.deps.json', 'MQVirtualDesktop.Host.runtimeconfig.json',
        '注销桌面.cmd', 'MQVirtualDesktop-skill.zip', 'Setup-MQVirtualDesktop.ps1',
        '使用说明.md', 'UserGuide.md', '版本更新.md', 'LICENSE'
    )
    $expected += $pictures | ForEach-Object { "images/$_" }
    function Get-MQPackagePaths([string] $Folder) {
        foreach ($item in Get-ChildItem -LiteralPath $Folder -Force -Recurse) {
            $relative = [IO.Path]::GetRelativePath($Folder, $item.FullName).Replace('\','/')
            if ($item.LinkType -or ($item.PSIsContainer -and $relative -cne 'images')) { throw "发布目录含非预期路径 $relative" }
            if (!$item.PSIsContainer) { $relative }
        }
    }
    if (Compare-Object $expected @(Get-MQPackagePaths $out) -CaseSensitive) { throw '发布目录含非预期文件或缺少必要文件' }
    $expected | Sort-Object | ForEach-Object {
        "$((Get-FileHash -LiteralPath (Join-Path $out $_)).Hash)  $_"
    } | Set-Content -LiteralPath (Join-Path $out 'SHA256SUMS.txt') -Encoding utf8
    Compress-Archive -LiteralPath $out -DestinationPath $zip
    Expand-Archive -LiteralPath $zip -DestinationPath $check
    $copy = Join-Path $check $name
    if (Compare-Object ($expected + 'SHA256SUMS.txt') @(Get-MQPackagePaths $copy) -CaseSensitive) {
        throw '解压文件与发布目录不一致'
    }
    if ((Get-FileHash -LiteralPath (Join-Path $out 'SHA256SUMS.txt')).Hash -ne
        (Get-FileHash -LiteralPath (Join-Path $copy 'SHA256SUMS.txt')).Hash) { throw '清单不一致' }
    foreach ($line in Get-Content -LiteralPath (Join-Path $copy 'SHA256SUMS.txt') -Encoding utf8) {
        $hash, $file = $line -split '  ', 2
        if ((Get-FileHash -LiteralPath (Join-Path $copy $file)).Hash -ne $hash) { throw "校验失败 $file" }
    }
    "$((Get-FileHash -LiteralPath $zip).Hash)  $name.zip" | Set-Content -LiteralPath "$zip.sha256" -Encoding ascii
    Write-Output $zip
}
finally { Pop-Location }
