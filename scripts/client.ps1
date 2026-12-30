# Compatible with Windows PowerShell 5.1 and PowerShell 7.
# .\scripts\client.ps1 --auth-file C:\private\test.json event-status --event-id EVENT
# .\scripts\client.ps1 --auth-file C:\private\test.json reply-event --event-id EVENT --text "Reply"
$ErrorActionPreference = 'Stop'
$toolNames = @{
    'ping'                = 'ping'
    'status'              = 'status'
    'event-status'        = 'get_slack_event_status'
    'reply-event'         = 'reply_to_slack_event'
    'routed-event-status' = 'get_routed_event_status'
    'reply-routed-event'  = 'reply_to_routed_event'
}
$options = @{}
$command = $null
try {
    for ($i = 0; $i -lt $args.Count; $i++) {
        $key = [string]$args[$i]
        if ($toolNames.ContainsKey($key) -and $null -eq $command) {
            $command = $key
            continue
        }
        if ($key -notin '--auth-file','--event-id','--text','--port' -or
            $options.ContainsKey($key) -or ++$i -ge $args.Count) { throw 'arguments' }
        $options[$key] = [string]$args[$i]
    }
    $port = if ($options.ContainsKey('--port')) { [int]$options['--port'] } else { 8876 }
    $isReply = $command -in 'reply-event','reply-routed-event'
    $needsEvent = $command -notin 'ping','status'
    if (!$command -or !$options['--auth-file'] -or $port -lt 1 -or $port -gt 65535 -or
        $needsEvent -ne $options.ContainsKey('--event-id') -or
        ($needsEvent -and $options['--event-id'] -cnotmatch '\A[A-Za-z0-9_.:-]{1,128}\z') -or
        $isReply -ne $options.ContainsKey('--text')) { throw 'arguments' }
    $arguments = @{}
    if ($needsEvent) { $arguments.event_id = $options['--event-id'] }
    if ($isReply) {
        $value = $options['--text']
        $codePoints = $value.Length - [regex]::Matches($value, '[\uD800-\uDBFF][\uDC00-\uDFFF]').Count
        if ($codePoints -lt 1 -or $codePoints -gt 65536 -or $value.Contains([char]0)) { throw 'text' }
        $arguments.text = $value
    }
} catch {
    [Console]::Error.WriteLine('Usage: client.ps1 --auth-file FILE COMMAND [--event-id ID] [--text TEXT] [--port NUMBER]')
    exit 2
}

$client = $null
$httpRequest = $null
$response = $null
try {
    $file = Get-Item -LiteralPath $options['--auth-file']
    if ($file.Length -gt 65536) { throw 'credential' }
    $auth = [IO.File]::ReadAllText($file.FullName) | ConvertFrom-Json
    if ($auth.version -isnot [int] -and $auth.version -isnot [long] -or $auth.version -ne 1 -or $auth.bearer -isnot [string] -or
        $auth.bearer.Length -gt 8192 -or $auth.bearer -cnotmatch '\A[A-Za-z0-9._~+/\-]+=*\z') { throw 'credential' }

    $version = '2026-07-28'
    $requestId = 'local-gateway-client'
    $toolName = $toolNames[$command]
    $payload = @{
        jsonrpc = '2.0'; id = $requestId; method = 'tools/call'
        params = @{
            name = $toolName; arguments = $arguments
            _meta = @{
                'io.modelcontextprotocol/protocolVersion' = $version
                'io.modelcontextprotocol/clientCapabilities' = @{}
                'io.modelcontextprotocol/clientInfo' = @{ name = 'telegram-gateway-local-client'; version = '1' }
            }
        }
    }
    Add-Type -AssemblyName System.Net.Http
    $handler = [Net.Http.HttpClientHandler]::new()
    $handler.UseProxy = $false
    $handler.AllowAutoRedirect = $false
    $client = [Net.Http.HttpClient]::new($handler)
    $client.Timeout = if ($isReply) { [TimeSpan]::FromMinutes(4) } else { [TimeSpan]::FromSeconds(40) }
    $client.MaxResponseContentBufferSize = 1MB
    $httpRequest = [Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::Post, "http://127.0.0.1:$port/mcp")
    $httpRequest.Headers.Authorization = [Net.Http.Headers.AuthenticationHeaderValue]::new('Bearer', $auth.bearer)
    $httpRequest.Headers.Add('Accept', 'application/json, text/event-stream')
    $httpRequest.Headers.Add('MCP-Protocol-Version', $version)
    $httpRequest.Headers.Add('Mcp-Method', 'tools/call')
    $httpRequest.Headers.Add('Mcp-Name', $toolName)
    $json = $payload | ConvertTo-Json -Depth 10 -Compress
    $httpRequest.Content = [Net.Http.StringContent]::new($json, [Text.Encoding]::UTF8, 'application/json')
    $response = $client.SendAsync($httpRequest).GetAwaiter().GetResult()
    if ([int]$response.StatusCode -ne 200 -or $response.Content.Headers.ContentType.MediaType -ne 'application/json') { throw 'http' }
    $body = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult() | ConvertFrom-Json
    if ($body.jsonrpc -cne '2.0' -or $body.id -cne $requestId -or $null -eq $body.result -or
        $body.error -or $body.result.isError) { throw 'rpc' }
    $result = $body.result.structuredContent
    if ($null -eq $result) { $result = $body.result }
    $outputJson = $result | ConvertTo-Json -Depth 32 -Compress
    if ($outputJson.Contains($auth.bearer)) { throw 'credential in response' }
    Write-Output $outputJson
    if ($isReply -and ($result.status -cne 'sent' -or !$result.receipt)) {
        [Console]::Error.WriteLine('Reply unconfirmed. Check event-status for the same event.')
        exit 1
    }
} catch {
    [Console]::Error.WriteLine('Gateway request unconfirmed. Check the local gateway and event-status before retrying.')
    exit 1
} finally {
    if ($response) { $response.Dispose() }
    if ($httpRequest) { $httpRequest.Dispose() }
    if ($client) { $client.Dispose() }
}
exit 0
