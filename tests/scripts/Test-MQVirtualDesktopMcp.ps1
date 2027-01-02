param([Parameter(Mandatory)][string] $Directory, [switch] $Extended)
$ErrorActionPreference = 'Stop'
$client = Join-Path $Directory 'MQVirtualDesktop.exe'
$inputLines = @(
    '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18"}}'
    '{"jsonrpc":"2.0","method":"notifications/initialized"}'
    '{"jsonrpc":"2.0","id":2,"method":"tools/list"}'
    '{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"logoff"}}'
    '{"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"launch","arguments":{"command":"fake.exe","layer":"another"}}}'
    '{"jsonrpc":"2.0","id":5,"method":"tools/call","params":{"name":"click","arguments":{"x":1,"y":"x"}}}'
    '{"jsonrpc":"2.0","id":6,"method":"tools/call","params":{}}'
    '{"jsonrpc":"2.0","id":7,"method":"ping"}'
    '{"jsonrpc":"2.0","id":8,"method":"tools/call","params":{"name":"type","arguments":{}}}'
    '{"jsonrpc":"2.0","id":9,"method":"tools/list"}'
    '{"jsonrpc":"2.0","id":10,"method":"tools/call","params":{"name":"drag","arguments":{"path":[[0,0],[1]]}}}'
)
$expected = @(
    'status','enable_child_sessions','ensure_ready','list_tasks','finish_task','force_end_task',
    'screenshot','click','mouse_move','drag','scroll','key','type','launch','inspect','wait',
    'element','list_windows','clipboard_read','clipboard_write','ask_user','wait_stable','capabilities','window','wait_window','scroll_find','batch'
)
foreach ($mode in 'generic','shared') {
    $options = @('mcp')
    if ($mode -ne 'generic') { $options += "--$mode" }
    $response = @($inputLines | & $client @options | ForEach-Object { $_ | ConvertFrom-Json })
    if ($LASTEXITCODE -ne 0 -or $response.Count -ne 10) { throw 'MCP message count' }
    if (!$response[0].result.instructions.Contains('list_windows')) { throw 'Missing MCP instructions' }
    if ($response[0].result.serverInfo.name -cne 'mqvirtualdesktop') { throw 'MCP initialize' }
    $names = $response[1].result.tools.name
    if ($response[0].result.protocolVersion -cne '2025-06-18') { throw 'MCP known version' }
    if (Compare-Object $expected $names -CaseSensitive) { throw "MCP tools $names" }
    $readonly = @($response[1].result.tools | Where-Object { $_.annotations.readOnlyHint } | ForEach-Object { $_.name })
    if ('status' -notin $readonly -or 'enable_child_sessions' -in $readonly -or 'ensure_ready' -in $readonly) { throw 'Desktop startup annotations' }
    # 重复列举不能复用已挂入上一个响应的 JsonNode。
    if (($response[1].result | ConvertTo-Json -Depth 20) -cne ($response[8].result | ConvertTo-Json -Depth 20)) {
        throw 'MCP schema changed between requests'
    }
    foreach ($id in 3,4,5,6,8,10) {
        if ($response[$id - 1].result.isError -ne $true -and !$response[$id - 1].error) { throw "MCP invalid input $id" }
    }
    if ($response[6].id -ne 7 -or $null -eq $response[6].result) { throw 'MCP ping' }
    Write-Output "MCP $mode OK"
}
$missingId = '{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"list_windows","arguments":{}}}'
$missingReply = $missingId | & $client mcp --shared | ConvertFrom-Json
if ($LASTEXITCODE -or !$missingReply.result.isError -or $missingReply.result.content[0].text -notmatch 'threadId') { throw 'Missing shared ID' }
foreach ($removed in '--dedicated', '--codex') {
    $null = '' | & $client mcp $removed 2>$null
    if ($LASTEXITCODE -ne 2) { throw "Expected usage error for $removed, got exit code $LASTEXITCODE" }
}

$compact = 'status','enable_child_sessions','launch','list_tasks','finish_task','force_end_task','list_windows','window','inspect','screenshot','wait','mouse','keyboard','element','batch','clipboard_read','clipboard_write','ask_user'
foreach ($shared in $false,$true) {
    $options = @('mcp','--compact')
    if ($shared) { $options += '--shared' }
    $raw = $inputLines[2] | & $client @options
    $tools = ($raw | ConvertFrom-Json -Depth 64).result.tools
    if ($LASTEXITCODE -or $tools.Count -ne 18 -or (Compare-Object $compact $tools.name -CaseSensitive)) { throw 'Compact discovery' }
    $read = @($tools | Where-Object { $_.annotations.readOnlyHint } | ForEach-Object { $_.name })
    if (Compare-Object @('status','list_tasks','list_windows','inspect','screenshot','wait') $read -CaseSensitive) { throw 'Compact read permissions' }
    foreach ($t in $tools) {
        if ($t.name -in 'enable_child_sessions','finish_task','force_end_task' -and !$t.annotations.destructiveHint) { throw 'Missing close annotation' }
    }
    Write-Output "Compact shared=$shared OK: $($tools.Count) tools, $([Text.Encoding]::UTF8.GetByteCount($raw)) bytes"
}

if (!$Extended) { return }
# Missing shared metadata is a hard guard before dispatch. Even valid launch samples cannot start a host.
$compactBad = @(
    '{"name":"mouse","arguments":{"action":"move","x":1,"y":2,"button":"left"}}'
    '{"name":"mouse","arguments":{"action":"drag","path":[[0,0],[1,1]],"space":"image"}}'
    '{"name":"keyboard","arguments":{"action":"type","keys":"x"}}'
    '{"name":"element","arguments":{"action":"scroll_find","element":"e"}}'
    '{"name":"wait","arguments":{"target":"window","state":"closed"}}'
    '{"name":"wait","arguments":{"target":"stable","timeout":5001}}'
    '{"name":"launch","arguments":{"prepareOnly":true,"args":"x"}}'
    '{"name":"status","arguments":{"probeCapture":true}}'
    '{"name":"enable_child_sessions","arguments":{"confirmed":true}}'
    '{"name":"finish_task","arguments":{"force":true}}'
    '{"name":"click","arguments":{"x":1,"y":1}}'
    '{"name":"mouse","arguments":{"action":"logoff"}}'
)
$compactGood = @(
    '{"name":"status","arguments":{}}'
    '{"name":"status","arguments":{"details":true,"probeCapture":false}}'
    '{"name":"launch","arguments":{"prepareOnly":true}}'
    '{"name":"launch","arguments":{"folder":"C:\\Example"}}'
    '{"name":"mouse","arguments":{"action":"click","x":1,"y":1}}'
    '{"name":"mouse","arguments":{"action":"move","x":1,"y":2}}'
    '{"name":"mouse","arguments":{"action":"scroll","x":1,"y":2,"direction":"up"}}'
    '{"name":"mouse","arguments":{"action":"drag","path":[[0,0],[1,1]]}}'
    '{"name":"keyboard","arguments":{"action":"key","keys":"enter"}}'
    '{"name":"keyboard","arguments":{"action":"type","text":"abc"}}'
    '{"name":"wait","arguments":{"target":"element","window":"w","name":"a"}}'
    '{"name":"wait","arguments":{"target":"window","window":"w","state":"closed"}}'
    '{"name":"wait","arguments":{"target":"stable","timeout":500}}'
    '{"name":"element","arguments":{"action":"scroll_find","window":"w","container":"c","name":"abc"}}'
    '{"name":"element","arguments":{"action":"invoke","element":"e"}}'
    '{"name":"enable_child_sessions","arguments":{}}'
    '{"name":"finish_task","arguments":{}}'
)
$cases = foreach ($p in ($compactBad + $compactGood)) { '{"jsonrpc":"2.0","id":1,"method":"tools/call","params":' + $p + '}' }
$checks = @($cases | & $client mcp --shared --compact | ForEach-Object { $_ | ConvertFrom-Json })
if ($LASTEXITCODE -or $checks.Count -ne $cases.Count) { throw 'Compact response count' }
for ($i = 0; $i -lt $cases.Count; ++$i) {
    if (!$checks[$i].result.isError -or ($checks[$i].result.content[0].text -match 'threadId') -ne ($i -ge $compactBad.Count)) {
        throw "Compact validation $i"
    }
    if ($PSVersionTable.PSVersion -ge [version]'7.4') {
        $call = ($cases[$i] | ConvertFrom-Json).params
        $tool = $tools | Where-Object name -CEQ $call.name
        $matchesSchema = $false
        if ($tool) {
            $schema = $tool.inputSchema | ConvertTo-Json -Compress -Depth 64
            $matchesSchema = $call.arguments | ConvertTo-Json -Compress -Depth 64 | Test-Json -Schema $schema -ErrorAction SilentlyContinue
        }
        if ($matchesSchema -ne ($i -ge $compactBad.Count)) { throw "Compact schema mismatch $i" }
    }
}
Write-Output "Compact: $($compactBad.Count) invalid, $($compactGood.Count) valid OK"
# 隔离验证通道绝不能登录正式桌面。
$isolated = '{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"ensure_ready","arguments":{}}}' |
    & $client verify-stdio | ConvertFrom-Json
if ($LASTEXITCODE -or !$isolated.result.isError) { throw 'Unexpected startup in verification mode' }
$hello = '{"jsonrpc":"2.0","id":"version","method":"initialize","params":{"protocolVersion":"2099-01-01"}}' |
    & $client mcp | ConvertFrom-Json
if ($LASTEXITCODE -or $hello.result.protocolVersion -cne '2025-11-25') { throw 'MCP version fallback' }
$schemas = @{}
foreach ($t in $response[1].result.tools) { $schemas[$t.name] = $t.inputSchema }
if ($schemas.launch.oneOf.Count -ne 2 -or $schemas.launch.properties.folder.maxLength -ne 2048 -or
    $schemas.wait.anyOf.Count -ne 4 -or $schemas.wait.not.properties.state.const -cne 'missing' -or
    $schemas.ask_user.properties.message.maxLength -ne 500 -or $schemas.element.oneOf.Count -ne 4 -or
    $schemas.window.oneOf.Count -ne 2 -or $schemas.list_windows.properties.offset.minimum -ne 0 -or
    $schemas.screenshot.dependentRequired.x.Count -ne 3 -or $schemas.type.properties.text.maxLength -ne 2048 -or
    $schemas.click.then.properties.count.const -ne 1) { throw 'MCP conditional parameters' }
$element = $schemas.element
$actions = 'focus','invoke','set_value','toggle','select','expand','collapse','scroll_into_view','scroll','set_range'
if ((Compare-Object $actions $element.properties.action.enum -CaseSensitive) -or
    $element.properties.number.type -cne 'number' -or $element.additionalProperties) { throw 'Element schema' }

# 所有请求都经不受信的调用方发出。有效参数应到达宿主校验，非法参数应更早拒绝。
$bad = @(
    '{"name":"finish_task","arguments":{"owner":"other"}}'
    '{"name":"enable_child_sessions","arguments":{"confirmed":true}}'
    '{"name":"finish_task","arguments":{"force":true}}'
    '{"name":"finish_task","arguments":{"usageId":"stale"}}'
    ('{"name":"batch","arguments":{"window":"w","steps":[{"action":"set_value","name":"box","value":"' + ('😀' * 501) + '"}]}}')
    '{"name":"click","arguments":{"label":1}}'
    '{"name":"click","arguments":{"label":1,"observation":"0123456789abcdef0123456789abcdef","x":1}}'
    '{"name":"mouse_move","arguments":{"x":1,"y":2,"space":"image"}}'
    '{"name":"drag","arguments":{"path":[[1,1],[2,2]],"observation":"no"}}'
    '{"name":"inspect","arguments":{"window":"w","labels":true}}'
    '{"name":"screenshot","arguments":{"zoom":5}}'
    '{"name":"ask_user","arguments":{"message":"wait","timeout":999}}'
    '{"name":"batch","arguments":{"window":"w","steps":[]}}'
    '{"name":"batch","arguments":{"window":"w","steps":[{"action":"select","role":"ListItem"}]}}'
    '{"name":"batch","arguments":{"window":"w","steps":[{"action":"set_value","name":"Field","value":"a"},{"action":"invoke","name":"OK"}]}}'
    '{"name":"batch","arguments":{"window":"w","steps":[{"action":"expand","name":"row","checked":false}]}}'
    '{"name":"wait_window","arguments":{"state":"closed"}}'
    '{"name":"wait_window","arguments":{"window":"w","pid":52}}'
    '{"name":"wait","arguments":{"window":"w"}}'
    '{"name":"wait","arguments":{"window":"w","name":"  "}}'
    '{"name":"wait","arguments":{"window":"w","state":"missing","text":"a"}}'
    '{"name":"wait","arguments":{"window":"","role":"edit"}}'
    '{"name":"ask_user","arguments":{"message":"  "}}'
    ('{"name":"ask_user","arguments":{"message":"' + ('界' * 501) + '"}}')
    ('{"name":"type","arguments":{"text":"' + ('a' * 2049) + '"}}')
    '{"name":"type","arguments":{"text":""}}'
    '{"name":"status","arguments":{"session":1}}'
    '{"name":"ensure_ready","arguments":{"command":"fake.exe"}}'
    '{"name":"capabilities","arguments":{"probeCapture":1}}'
    '{"name":"window","arguments":{"window":"w","action":"set_bounds","width":1}}'
    '{"name":"window","arguments":{"window":"w","action":"focus","y":3}}'
    '{"name":"window","arguments":{"window":"w","action":"close"}}'
    '{"name":"window","arguments":{"window":"w","action":"fit","owner":"x"}}'
    '{"name":"screenshot","arguments":{"x":1,"width":2,"height":3}}'
    '{"name":"screenshot","arguments":{"x":0,"y":0,"width":0,"height":3}}'
    '{"name":"wait_stable","arguments":{"y":0}}'
    '{"name":"wait_stable","arguments":{"observation":"bad"}}'
    '{"name":"wait_stable","arguments":{"waitForChange":"true"}}'
    '{"name":"list_windows","arguments":{"offset":-1}}'
    '{"name":"inspect","arguments":{"window":"w","includeScreenshot":"true"}}'
    '{"name":"list_windows","arguments":{"pid":0}}'
    '{"name":"list_windows","arguments":{"query":"  "}}'
    '{"name":"inspect","arguments":{"window":"w","maxDepth":21}}'
    '{"name":"inspect","arguments":{"window":"w","maxElements":0}}'
    '{"name":"inspect","arguments":{"window":"w","includeOffscreen":null}}'
    '{"name":"click","arguments":{"x":1,"y":1,"input":"message","count":2}}'
    '{"name":"click","arguments":{"x":1,"y":1,"input":"message","button":"right"}}'
    '{"name":"click","arguments":{"x":1,"y":1,"input":"message","modifiers":"ctrl"}}'
    '{"name":"drag","arguments":{"path":[[-1,0],[1,2]]}}'
    '{"name":"launch","arguments":{"command":" "}}'
    '{"name":"launch","arguments":{}}'
    '{"name":"launch","arguments":{"args":"ignored"}}'
    '{"name":"launch","arguments":{"folder":" "}}'
    '{"name":"launch","arguments":{"folder":"C:\\Example","args":""}}'
    '{"name":"launch","arguments":{"folder":"C:\\Example","command":"example.exe"}}'
    ('{"name":"launch","arguments":{"folder":"' + ('x' * 2049) + '"}}')
    '{"name":"element","arguments":{"element":"e","action":"set_value"}}'
    '{"name":"element","arguments":{"element":"e","action":"set_range","number":"2"}}'
    '{"name":"element","arguments":{"element":"e","action":"set_range","number":1e999}}'
    '{"name":"element","arguments":{"element":"e","action":"scroll","amount":"large"}}'
    '{"name":"element","arguments":{"element":"e","action":"scroll","direction":"other"}}'
    '{"name":"element","arguments":{"element":"e","action":"focus","value":"extra"}}'
    '{"name":"element","arguments":{"element":"e","action":"other"}}'
    '{"name":"click","arguments":{"x":1,"y":2,"modifiers":"alt+tab"}}'
    '{"name":"click","arguments":{"x":1,"y":2,"modifiers":"ctrl+control"}}'
    '{"name":"click","arguments":{"x":1,"y":2,"modifiers":"ctrl+Shift+CTRL"}}'
    '{"name":"click","arguments":{"x":1,"y":2,"modifiers":"alt\n"}}'
    '{"name":"click","arguments":{"x":1,"y":2,"modifiers":"ctrl++shift"}}'
    '{"name":"drag","arguments":{"path":[[2,2],[3,4]],"modifiers":"ctrl+"}}'
    ('{"name":"type","arguments":{"text":"' + ('😀' * 2049) + '"}}')
    '{"name":"click","arguments":{"x":1,"y":2,"button":"other"}}'
    '{"name":"drag","arguments":{"path":[[1,1],[2,2]],"modifiers":"win"}}'
    '{"name":"scroll","arguments":{"x":1,"y":2,"amount":0}}'
    '{"name":"list_windows","arguments":{"owner":"foreign"}}'
    '{"name":"list_windows","arguments":{"agent":"foreign"}}'
    '{"name":"list_windows","arguments":{"_meta":{"threadId":"foreign"}}}'
    '{"name":"type","arguments":{"text":"a\u0000b"}}'
    '{"name":"wait_stable","arguments":{"timeout":5001}}'
)
$good = @(
    '{"name":"batch","arguments":{"window":"w","steps":[{"action":"select","name":"删除"}]}}'
    '{"name":"enable_child_sessions","arguments":{}}'
    '{"name":"finish_task","arguments":{}}'
    '{"name":"finish_task","arguments":{"usageId":"0123456789abcdef0123456789abcdef"}}'
    '{"name":"status","arguments":{}}'
    '{"name":"ensure_ready","arguments":{}}'
    '{"name":"launch","arguments":{"folder":"C:\\Example"}}'
    '{"name":"launch","arguments":{"command":"C:\\Example.exe","args":"test"}}'
    ('{"name":"batch","arguments":{"window":"w","steps":[{"action":"set_value","name":"box","value":"' + ('😀' * 500) + '"}]}}')
    '{"name":"wait_stable","arguments":{"observation":"0123456789abcdef0123456789abcdef"}}'
    '{"name":"wait_stable","arguments":{"observation":"0123456789abcdef0123456789abcdef","x":0,"y":0,"width":1,"height":1,"waitForChange":false}}'
    '{"name":"click","arguments":{"label":1,"observation":"0123456789abcdef0123456789abcdef"}}'
    '{"name":"click","arguments":{"x":0,"y":0,"space":"image","observation":"0123456789abcdef0123456789abcdef"}}'
    '{"name":"inspect","arguments":{"window":"w","labels":true,"includeScreenshot":true,"zoom":3}}'
    '{"name":"screenshot","arguments":{"zoom":4,"labels":true}}'
    '{"name":"batch","arguments":{"window":"w","steps":[{"action":"set_value","automationId":"field","value":""},{"action":"check_checked","name":"a","checked":false}]}}'
    '{"name":"wait_window","arguments":{"state":"closed","window":"w"}}'
    '{"name":"wait_window","arguments":{"state":"responsive","timeout":200}}'
    '{"name":"window","arguments":{"window":"w","action":"set_bounds","x":0,"y":0,"width":400,"height":300}}'
    '{"name":"window","arguments":{"window":"w","action":"focus"}}'
    '{"name":"wait","arguments":{"window":"w","name":"控制","state":"missing","timeout":0}}'
    '{"name":"screenshot","arguments":{"x":0,"y":0,"width":3,"height":2}}'
    '{"name":"capabilities","arguments":{"probeCapture":false}}'
    '{"name":"inspect","arguments":{"window":"w","maxDepth":0,"maxElements":1,"maxTextChars":0,"includeOffscreen":false}}'
    '{"name":"inspect","arguments":{"window":"w","includeScreenshot":true}}'
    '{"name":"list_windows","arguments":{"pid":22,"query":"工具","offset":1}}'
    '{"name":"list_windows","arguments":{"offset":256}}'
    '{"name":"click","arguments":{"x":1,"y":1,"input":"message","button":"left","count":1}}'
    ('{"name":"ask_user","arguments":{"message":"' + ('😀' * 500) + '"}}')
    '{"name":"type","arguments":{"text":" "}}'
    '{"name":"element","arguments":{"element":"e","action":"set_range","number":2.5}}'
    '{"name":"element","arguments":{"element":"e","action":"scroll","amount":"large","direction":"right"}}'
    '{"name":"element","arguments":{"element":"e","action":"set_value","value":""}}'
    '{"name":"click","arguments":{"x":1,"y":2,"modifiers":"ctrl+shift"}}'
    '{"name":"click","arguments":{"x":1,"y":2,"modifiers":"ALT+Control+Shift"}}'
    '{"name":"drag","arguments":{"path":[[2,2],[3,4]],"modifiers":""}}'
    ('{"name":"type","arguments":{"text":"' + ('😀' * 2048) + '"}}')
)
$lines = foreach ($p in @($bad + $good)) { '{"jsonrpc":"2.0","id":1,"method":"tools/call","params":' + $p + '}' }
$checked = @($lines | & $client mcp --shared | ForEach-Object { $_ | ConvertFrom-Json })
if ($LASTEXITCODE -or $checked.Count -ne $lines.Count) { throw 'Parameter response count' }
for ($i = 0; $i -lt $lines.Count; ++$i) {
    if (!$checked[$i].result.isError -or ($checked[$i].result.content[0].text -match 'threadId') -ne ($i -ge $bad.Count)) {
        throw "Unexpected parameter validation $i"
    }
}
$broken = @(
    'null', '[{}]', '{', '{"jsonrpc":"2.0","id":1,"id":2,"method":"ping"}'
    '{"jsonrpc":"2.0","id":false,"method":"ping"}'
    '{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"list_windows","arguments":[]}}'
    '{"jsonrpc":"\uD800","id":1,"method":"ping"}'
    '{"jsonrpc":"2.0","id":"\uDC00","method":"ping"}'
    '{"jsonrpc":"2.0","id":"ok","method":"\uD800"}'
    '{"jsonrpc":2,"id":1,"method":"ping"}'
    '{"jsonrpc":"2.0","id":"alive","method":"ping"}'
)
$reply = @($broken | & $client mcp | ForEach-Object { $_ | ConvertFrom-Json })
if ($LASTEXITCODE -or $reply.Count -ne $broken.Count -or
    ($reply[0..($broken.Count - 2)].error.code -join ',') -ne '-32600,-32600,-32700,-32700,-32600,-32602,-32600,-32600,-32600,-32600') { throw 'Malformed JSON-RPC handling' }
if ($reply[-1].id -cne 'alive' -or $reply[-1].error -or $null -eq $reply[-1].result) { throw 'MCP ping after malformed requests' }
Write-Output "MCP schema, $($bad.Count) invalid, $($good.Count) valid, malformed request recovery OK"
