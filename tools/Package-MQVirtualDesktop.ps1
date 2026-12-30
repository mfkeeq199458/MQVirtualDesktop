#Requires -Version 7.0
# 在干净的 Windows CI 工作区运行。传统安装包和免安装包分别验证，不混用文件清单。
param([string] $Version)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
Set-Location -LiteralPath $root
$base = ([xml](Get-Content src/Directory.Build.props -Raw)).Project.PropertyGroup.Version
if (!$Version) { $Version = $base }
$label = ''
if ($Version -cne $base) {
    if (!$Version.StartsWith("$base-nightly.")) { throw '发布版本与源码不一致' }
    $label = $Version.Substring($base.Length + 1)
    if ($label -cnotmatch '^nightly\.\d{8}\.\d+\.\d+$') { throw '预发布版本无效' }
}
if (Test-Path dist) { throw '需要干净的打包工作区，已有 dist 目录' }
& ./tests/scripts/Test-MQVirtualDesktopLanguages.ps1 -StaticOnly
& ./tools/Build-MQVirtualDesktop.ps1 -Version $Version
$prefix = "MQVirtualDesktop-$Version"
$name = "$prefix-win-x64"
$legacy = Join-Path $root "dist/$name"
& ./tests/scripts/Test-MQVirtualDesktopSetup.ps1 -Package $legacy -Sandbox "$root/dist"

# 依赖审计同时覆盖传递依赖。无外部包的项目也必须能生成有效的 JSON 报告。
$report = dotnet list MQVirtualDesktop.slnx package --vulnerable --include-transitive --format json
if ($LASTEXITCODE) { throw 'NuGet vulnerability check failed' }
$audit = ($report -join ' ') | ConvertFrom-Json
if (!$audit.projects -or ($report -match '"vulnerabilities"\s*:')) { throw "NuGet audit failed: $report" }
Write-Output "NuGet audit OK ($($audit.projects.Count) projects)"

if ($label) { & ./tools/Export-MQVirtualDesktop.ps1 -Label $label }
else { & ./tools/Export-MQVirtualDesktop.ps1 }
$source = "$prefix-source.zip"
$archive = [IO.Compression.ZipFile]::OpenRead("$root/dist/$source")
try {
    $expected = @(git -c core.quotePath=false ls-files)
    if ($LASTEXITCODE -or !$expected -or (git status --porcelain --untracked-files=no)) { throw '源码树发生变化' }
    $paths = @($archive.Entries | ForEach-Object { $_.FullName.Substring("$prefix-source/".Length) })
    if ($paths -match '(^|/)(AGENTS\.md|\.env(\..*)?|.*\.(key|pem|pfx|p12|snk|bak|log|dmp|pdb))$' -or
        (Compare-Object $expected $paths -CaseSensitive)) { throw '源码白名单与 Git 清单不一致或包含敏感文件' }
} finally { $archive.Dispose() }

$assets = "$root/dist/assets"
$out = "$root/dist/portable/$name"
New-Item -ItemType Directory -Path $assets,$out | Out-Null
Copy-Item -LiteralPath "$root/dist/$source" -Destination $assets
foreach ($project in 'Client','Host') {
    dotnet publish "src/MQVirtualDesktop.$project" -c Release -r win-x64 --self-contained true -o $out "-p:Version=$Version" -p:DebugType=none -p:DebugSymbols=false
    if ($LASTEXITCODE) { throw "Publish $project" }
}
foreach ($app in 'MQVirtualDesktop','MQVirtualDesktop.Host') {
    foreach ($ext in 'dll','exe') {
        if ((Get-Item "$out/$app.$ext").VersionInfo.ProductVersion -cne $Version) { throw "$app.$ext version" }
    }
    $config = Get-Content "$out/$app.runtimeconfig.json" -Raw | ConvertFrom-Json
    if ('Microsoft.NETCore.App' -notin $config.runtimeOptions.includedFrameworks.name) { throw 'Missing runtime' }
}
$runtime = $config.runtimeOptions.includedFrameworks
if ('Microsoft.WindowsDesktop.App' -notin $runtime.name) { throw 'Missing desktop runtime' }
$cache = (Get-Content src/MQVirtualDesktop.Host/obj/project.assets.json -Raw | ConvertFrom-Json -AsHashtable).project.restore.packagesPath
New-Item -ItemType Directory -Path "$out/ThirdParty","$out/images" | Out-Null
foreach ($framework in $runtime) {
    $pack = $framework.name.ToLowerInvariant() + '.runtime.win-x64'
    $path = Join-Path $cache "$pack/$($framework.version)"
    $license = Get-ChildItem $path -File | Where-Object BaseName -eq LICENSE | Select-Object -First 1
    if (!$license) { throw "Missing license $pack" }
    Copy-Item $license.FullName "$out/ThirdParty/$pack-LICENSE.txt"
    if (Test-Path "$path/THIRD-PARTY-NOTICES.TXT") {
        Copy-Item "$path/THIRD-PARTY-NOTICES.TXT" "$out/ThirdParty/$pack-NOTICES.txt"
    }
}
foreach ($file in 'LICENSE','注销桌面.cmd','MQVirtualDesktop-skill.zip') { Copy-Item "$legacy/$file" $out }
foreach ($picture in 'fullscreen','zoom','pan','multiwindow') { Copy-Item "docs/images/$picture-zh.jpg" "$out/images/" }
(Get-Content docs/使用说明.md -Raw).Replace('具备本机 RDP ActiveX 和 .NET 10 Desktop Runtime。','具备本机 RDP ActiveX。此便携包已内置 .NET 10 桌面运行时。') | Set-Content "$out/MQVirtualDesktop使用说明.md"
(Get-Content docs/Guide.md -Raw).Replace('the local RDP ActiveX control and .NET 10 Desktop Runtime.', 'and the local RDP ActiveX control. The .NET 10 Desktop Runtime is included.') | Set-Content "$out/MQVirtualDesktop-Guide.md"

$files = Get-ChildItem $out -Recurse -Force -File | Sort-Object FullName
$files | ForEach-Object {
    $relative = [IO.Path]::GetRelativePath($out, $_.FullName).Replace('\','/')
    if ($_.LinkType -or $_.Name -eq 'AGENTS.md' -or $_.Extension -notin '.exe','.dll','.md','.json','.cmd','.txt','.zip','','.jpg') {
        throw "Unexpected file $relative"
    }
    "$((Get-FileHash -LiteralPath $_.FullName).Hash)  $relative"
} | Set-Content "$out/SHA256SUMS.txt" -Encoding utf8NoBOM
$zip = "$assets/$name.zip"
[IO.Compression.ZipFile]::CreateFromDirectory($out,$zip,[IO.Compression.CompressionLevel]::Optimal,$true)
[IO.Compression.ZipFile]::ExtractToDirectory($zip,"$root/dist/unpacked")
$copy = "$root/dist/unpacked/$name"
$manifest = Get-Content "$out/SHA256SUMS.txt"
if ((Get-FileHash "$out/SHA256SUMS.txt").Hash -ne (Get-FileHash "$copy/SHA256SUMS.txt").Hash -or
    @(Get-ChildItem $copy -File -Recurse -Force).Count -ne $manifest.Count + 1) { throw 'Archive manifest mismatch' }
foreach ($line in $manifest) {
    $hash,$file = $line -split '  ',2
    if ((Get-FileHash -LiteralPath "$copy/$file").Hash -ne $hash) { throw "Hash mismatch $file" }
}
& ./tests/scripts/Test-MQVirtualDesktopMcp.ps1 $copy -Extended
& ./tests/scripts/Test-MQVirtualDesktopLanguages.ps1 $copy
$guard = Start-Process "$copy/MQVirtualDesktop.Host.exe" -ArgumentList check-guards -WindowStyle Hidden -PassThru -Wait
if ($guard.ExitCode) { throw 'Guard tests failed' }
Get-ChildItem "$assets/*.zip" | Sort-Object Name | ForEach-Object {
    "$((Get-FileHash -LiteralPath $_.FullName).Hash)  $($_.Name)"
} | Set-Content "$assets/SHA256SUMS.txt" -Encoding ascii
Get-Content "$assets/SHA256SUMS.txt"
