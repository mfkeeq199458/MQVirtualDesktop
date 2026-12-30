param(
    [Parameter(Mandatory, Position=0, ParameterSetName='Built')][string] $Directory,
    [Parameter(Mandatory, ParameterSetName='Static')][switch] $StaticOnly
)
$ErrorActionPreference = 'Stop'
$resources = @{}
foreach ($language in 'en','zh') {
    $path = Join-Path $PSScriptRoot "../../src/Shared/Locales/$language.json"
    $raw = Get-Content -Raw -LiteralPath $path -Encoding utf8
    $resources[$language] = $raw | ConvertFrom-Json -AsHashtable
    $json = [Text.Json.JsonDocument]::Parse($raw, [Text.Json.JsonDocumentOptions]::new())
    try {
        if (@($json.RootElement.EnumerateObject()).Count -ne $resources[$language].Count) { throw "重复翻译键 $language" }
    }
    finally { $json.Dispose() }
    if ($StaticOnly) { continue }
    $expectedBytes = [IO.File]::ReadAllBytes((Resolve-Path -LiteralPath $path).Path)
    foreach ($filename in 'MQVirtualDesktop.dll','MQVirtualDesktop.Host.dll') {
        $dll = (Resolve-Path -LiteralPath (Join-Path $Directory $filename)).Path
        $assembly = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes($dll))
        $embedded = $assembly.GetManifestResourceStream("MQVirtualDesktop.Locales.$language.json")
        if (!$embedded) { throw "缺少内嵌语言 $filename/$language" }
        try {
            $bytes = [byte[]]::new($embedded.Length)
            $embedded.ReadExactly($bytes, 0, $bytes.Length)
            if (![Linq.Enumerable]::SequenceEqual[byte]($expectedBytes, $bytes)) { throw "内嵌翻译与源码不一致 $filename/$language" }
        }
        finally { $embedded.Dispose() }
    }
}
if (Compare-Object @($resources.en.Keys) @($resources.zh.Keys) -CaseSensitive) { throw '翻译键不一致' }
$sources = Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot '../../src') -Include *.cs,*.xaml -File -Recurse |
    Where-Object { $_.FullName -notmatch '[\\/](bin|obj)[\\/]' }
$literals = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
foreach ($source in $sources) {
    $text = Get-Content -LiteralPath $source.FullName -Raw -Encoding utf8
    foreach ($label in [regex]::Matches($text, '\{ui:Loc\s+([A-Za-z][A-Za-z0-9]*)\}')) {
        $name = $label.Groups[1].Value
        if ($name -cnotin $resources.en.Keys) { throw "缺少界面翻译 $name in $($source.Name)" }
        $null = $literals.Add($name)
    }
    foreach ($key in [regex]::Matches($text, '"([A-Za-z][A-Za-z0-9]*)"')) { $null = $literals.Add($key.Groups[1].Value) }
    $calls = [regex]::Matches($text, '(?:\bL\.(?:Get|Format)\(\s*|\b(?:Tool|Property)\(\s*"[^"]+",\s*|\bRange\(\s*)"([^"]+)"')
    foreach ($call in $calls) {
        $name = $call.Groups[1].Value
        if ($name -cnotin $resources.en.Keys) { throw "缺少翻译 $name in $($source.Name)" }
    }
}
Write-Output "Verified $($resources.en.Count) keys per language in client and host"
foreach ($key in $resources.en.Keys) {
    if (!$literals.Contains($key)) { throw "未引用的翻译键 $key" }
    $slots = foreach ($language in 'en','zh') {
        $value = $resources[$language][$key]
        if ([string]::IsNullOrWhiteSpace($value)) { throw "空翻译 $language/$key" }
        ([regex]::Matches($value, '\{\d+\}').Value | Sort-Object) -join ','
    }
    if ($slots[0] -cne $slots[1]) { throw "占位符不一致 $key" }
}
if ($StaticOnly) { return }
$client = Join-Path $Directory 'MQVirtualDesktop.exe'
$hostExe = Join-Path $Directory 'MQVirtualDesktop.Host.exe'
$requests = @(
    '{"jsonrpc":"2.0","id":1,"method":"tools/list"}'
    '{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"type","arguments":{}}}'
)
$previous = $env:MQVD_LANGUAGE
$schema = $null
try {
    foreach ($culture in '', 'en-US', 'zh-CN', 'zh-TW', 'fr-FR', 'invalid!') {
        $env:MQVD_LANGUAGE = $culture
        $name = if ($culture) { $culture } else { [cultureinfo]::CurrentUICulture.Name }
        $expected = if ($name -match '^zh(-|$)') { $resources.zh } else { $resources.en }
        $reply = @($requests | & $client mcp --dedicated | ForEach-Object { $_ | ConvertFrom-Json })
        $tools = $reply[0].result.tools
        if ($LASTEXITCODE -or $reply[1].result.content[0].text -cne $expected.InvalidToolArgs) { throw "语言选择失败 $name" }
        $descriptions = @{ status = $expected.DesktopStatus; ensure_ready = $expected.EnsureReady; screenshot = $expected.Screenshot }
        foreach ($key in $descriptions.Keys) {
            $match = @($tools | Where-Object name -CEQ $key)
            if ($match.Count -ne 1 -or $match[0].description -cne $descriptions[$key]) { throw "工具翻译错误 $name $key" }
        }
        # 描述可以变化，工具名称、参数、枚举与约束必须稳定。
        $current = ($tools | ConvertTo-Json -Depth 30 -Compress) -replace '"description":"(?:[^"\\]|\\.)*"',''
        if ($schema -and $current -cne $schema) { throw "工具定义变化 $name" }
        $schema = $current
        if ($culture -in 'en-US','zh-CN') {
            $layout = Start-Process -FilePath $hostExe -ArgumentList 'check-layout' -WindowStyle Hidden -PassThru -Wait
            if ($layout.ExitCode) { throw "管理器或接管窗口离屏布局检查失败 $name" }
        }
        Write-Output "Language $name OK"
    }
}
finally { $env:MQVD_LANGUAGE = $previous }

# 使用工具实际导出的名称，保证双语说明与随包技能没有漏掉新增工具。
foreach ($file in 'docs/使用说明.md', 'docs/Guide.md', 'skills/mqvirtualdesktop/SKILL.md') {
    $guide = Get-Content -LiteralPath (Join-Path $PSScriptRoot "../../$file") -Raw -Encoding utf8
    foreach ($tool in $tools) {
        if (!$guide.Contains(('`' + $tool.name + '`'), [StringComparison]::Ordinal)) {
            throw "$file 缺少工具 $($tool.name)"
        }
    }
}
Write-Output "Both guides and skill cover all $($tools.Count) tools"
