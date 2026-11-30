[CmdletBinding()]
param(
    [Parameter(Position = 0)]
    [string]$Config = (Join-Path $PSScriptRoot '..\gateway.example.json'),
    [switch]$OpenLog
)

$ErrorActionPreference = 'Stop'
$client = $null
$response = $null
try {
    $configPath = (Get-Item -LiteralPath $Config).FullName
    $settings = Get-Content -Raw -Encoding UTF8 -LiteralPath $configPath | ConvertFrom-Json
    $port = if ($null -eq $settings.port) { 8876 } else { [int]$settings.port }
    if ($port -lt 1 -or $port -gt 65535) { throw 'port' }
    $stateDirectory = $settings.stateDirectory
    if (!$stateDirectory) { $stateDirectory = 'state/dotnet-sidecar' }
    $directory = [IO.Path]::GetDirectoryName($configPath)
    $stateDirectory = [IO.Path]::GetFullPath([IO.Path]::Combine($directory, $stateDirectory))
    $log = [IO.Path]::Combine($stateDirectory, 'gateway.log')

    if ($OpenLog) {
        if (Test-Path -LiteralPath $log -PathType Leaf) {
            $notepad = Join-Path $env:SystemRoot 'System32\notepad.exe'
            Start-Process -FilePath $notepad -ArgumentList ('"' + $log + '"')
        } else {
            [Console]::Error.WriteLine("Log does not exist: $log")
        }
    }

    Add-Type -AssemblyName System.Net.Http
    $handler = [Net.Http.HttpClientHandler]::new()
    $handler.AllowAutoRedirect = $false
    $handler.UseProxy = $false
    $client = [Net.Http.HttpClient]::new($handler)
    $client.Timeout = [TimeSpan]::FromSeconds(3)
    $client.MaxResponseContentBufferSize = 65536
    $response = $client.GetAsync("http://127.0.0.1:$port/health").GetAwaiter().GetResult()
    if ([int]$response.StatusCode -ne 200 -or $response.Content.Headers.ContentType.MediaType -ne 'application/json') {
        throw 'health'
    }
    $data = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult() | ConvertFrom-Json
    if ($data.status -cne 'ok' -or $null -eq $data.events) { throw 'health' }
    [ordered]@{
        status = 'ok'; port = $port; events = [long]$data.events
        offsets = $data.offsets; deliveries = $data.deliveries; replies = $data.replies; log = $log
    } | ConvertTo-Json -Depth 6
} catch {
    [Console]::Error.WriteLine('Local .NET gateway status unavailable. Check the config, port and gateway.log.')
    exit 1
} finally {
    if ($null -ne $response) { $response.Dispose() }
    if ($null -ne $client) { $client.Dispose() }
}
