#Requires -Version 7.0
param([ValidatePattern('^((rc|review)\.[0-9]+|nightly\.\d{8}\.\d+\.\d+)$')][string] $Label)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$version = ([xml](Get-Content -LiteralPath "$root/src/Directory.Build.props" -Raw)).Project.PropertyGroup.Version
if ($version -cnotmatch '^\d+\.\d+\.\d+$') { throw '版本号无效' }
if ($Label) { $version = "$version-$Label" }
$name = "MQVirtualDesktop-$version-source"
$output = Join-Path $root 'dist'
$zip = Join-Path $output "$name.zip"
if ((Test-Path -LiteralPath $zip) -or (Test-Path -LiteralPath "$zip.sha256")) { throw '源码包已存在，请使用新的版本或标签' }

# 按清单导出工作区文件，不依赖 Git，也不包含本机资料。
$paths = @(
    '.gitattributes', '.gitignore', 'LICENSE', 'README.md', 'README.en.md', 'MQVirtualDesktop.slnx',
    'CONTRIBUTING.md', 'SECURITY.md', 'CODE_OF_CONDUCT.md',
    '.github/ISSUE_TEMPLATE/bug_report.md', '.github/ISSUE_TEMPLATE/feature_request.md',
    '.github/pull_request_template.md', '.github/workflows/static.yml',
    '.github/workflows/build.yml', '.github/workflows/security.yml', '.github/workflows/release.yml',
    '.github/dependabot.yml', 'tools/Package-MQVirtualDesktop.ps1', 'tools/publish_release.py',
    'docs/images/start-zh.jpg', 'docs/images/start-en.jpg',
    'docs/images/overview-zh.jpg', 'docs/images/overview-en.jpg',
    'docs/images/fullscreen-zh.jpg', 'docs/images/multiwindow-zh.jpg',
    'docs/images/zoom-zh.jpg', 'docs/images/pan-zh.jpg',
    'tools/Build-MQVirtualDesktop.ps1', 'tools/Setup-MQVirtualDesktop.ps1', 'tools/Export-MQVirtualDesktop.ps1',
    'skills/mqvirtualdesktop/SKILL.md', 'skills/mqvirtualdesktop/agents/openai.yaml',
    '一键编译.cmd', 'docs/使用说明.md', 'docs/Guide.md',
    'src/Directory.Build.props', 'src/Shared/Assets/MQVirtualDesktop.ico',
    'src/Shared/Locales/en.json', 'src/Shared/Locales/zh.json',
    'tests/Directory.Build.props', 'tests/integration/codex_sessions.py'
)
foreach ($folder in 'src/MQVirtualDesktop.Client','src/MQVirtualDesktop.Host','src/Shared',
                      'tests/MQVirtualDesktop.Offline.Tests','tests/MQVirtualDesktop.Host.Tests','tests/MQVirtualDesktop.Startup.Tests') {
    foreach ($file in Get-ChildItem -LiteralPath (Join-Path $root $folder) -File -Recurse) {
        $path = [IO.Path]::GetRelativePath($root, $file.FullName).Replace('\','/')
        if ($path -notmatch '/(bin|obj|build|dist)/' -and $file.Extension -in '.cs','.csproj','.xaml') { $paths += $path }
    }
}
$paths += Get-ChildItem -LiteralPath (Join-Path $root 'tests/scripts') -File -Filter 'Test-MQVirtualDesktop*.ps1' |
    ForEach-Object { 'tests/scripts/' + $_.Name }
$paths = @($paths | Sort-Object -Unique)
foreach ($relative in $paths) {
    $file = Get-Item -LiteralPath (Join-Path $root $relative) -Force
    if ($file.PSIsContainer -or $file.LinkType) { throw "源码归档拒绝链接或目录 $relative" }
}
New-Item -ItemType Directory -Path $output -Force | Out-Null
$archive = [IO.Compression.ZipFile]::Open($zip, [IO.Compression.ZipArchiveMode]::Create)
try {
    foreach ($path in $paths) {
        $null = [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, (Join-Path $root $path), "$name/$path")
    }
}
finally { $archive.Dispose() }

$archive = [IO.Compression.ZipFile]::OpenRead($zip)
try {
    if ($archive.Entries.Count -ne $paths.Count) { throw '源码包条目计数不符' }
    foreach ($path in $paths) {
        $stream = $archive.GetEntry("$name/$path").Open()
        try {
            if ((Get-FileHash -InputStream $stream).Hash -ne (Get-FileHash -LiteralPath (Join-Path $root $path)).Hash) {
                throw "源码包校验失败 $path"
            }
        }
        finally { $stream.Dispose() }
    }
}
finally { $archive.Dispose() }
"$((Get-FileHash -LiteralPath $zip).Hash)  $name.zip" | Set-Content -LiteralPath "$zip.sha256" -Encoding ascii
Write-Output "已归档并校验 $($paths.Count) 个源文件 $zip"
