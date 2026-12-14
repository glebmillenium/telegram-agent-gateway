param([Parameter(Mandatory)][string]$GatewayExe, [switch]$Direct)
$ErrorActionPreference = 'Stop'
$exe = (Resolve-Path -LiteralPath $GatewayExe).Path
$dir = Join-Path ([IO.Path]::GetTempPath()) ('gateway-desktop-' + [guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($dir)
$portProbe = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
$portProbe.Start()
try { $port = $portProbe.LocalEndpoint.Port }
finally { $portProbe.Stop() }
$config = if ($Direct) { Join-Path (Split-Path -Parent $exe) 'gateway.json' } else { Join-Path $dir 'gateway.json' }
if (Test-Path -LiteralPath $config) { throw 'Refusing to overwrite an existing configuration' }
@{ port = $port; stateDirectory = (Join-Path $dir 'state'); bots = @() } | ConvertTo-Json | Set-Content -LiteralPath $config -Encoding utf8
$secretFile = [IO.Path]::ChangeExtension($config, 'secrets.dpapi')
if ($Direct) {
    $clear = [Text.Encoding]::UTF8.GetBytes('{"TGNET_TEST_FIXTURE":"isolated"}')
    Add-Type -AssemblyName System.Security.Cryptography.ProtectedData
    $sealed = [Security.Cryptography.ProtectedData]::Protect($clear, $null, [Security.Cryptography.DataProtectionScope]::CurrentUser)
    [IO.File]::WriteAllBytes($secretFile, $sealed)
}
$client = [Net.Http.HttpClient]::new()
$client.Timeout = [TimeSpan]::FromSeconds(1)
function Assert-Eventually([scriptblock]$Condition, [string]$Check) {
    $deadline = [DateTime]::UtcNow.AddSeconds(12)
    do {
        if (& $Condition) { Write-Output "PASS $Check"; return }
        Start-Sleep -Milliseconds 150
    } while ([DateTime]::UtcNow -lt $deadline)
    throw "Failed: $Check"
}
function Get-Healthy {
    try {
        $value = $client.GetStringAsync("http://127.0.0.1:$port/health").GetAwaiter().GetResult() | ConvertFrom-Json
        return $value.status -eq 'ok' -and $value.runtime -eq 'dotnet'
    } catch { return $false }
}
$process = $null
$duplicate = $null
try {
    $launch = [Diagnostics.ProcessStartInfo]::new($exe)
    $launch.UseShellExecute = $false
    $launch.CreateNoWindow = $true
    if (!$Direct) { foreach ($arg in @('--config', $config)) { $launch.ArgumentList.Add($arg) } }
    $process = [Diagnostics.Process]::Start($launch)
    Assert-Eventually { Get-Healthy } 'desktop starts its own server'
    Assert-Eventually {
        $process.Refresh()
        $process.MainWindowHandle -ne [IntPtr]::Zero -and $process.MainWindowTitle.StartsWith('Telegram')
    } 'overview is visible'
    if (!$process.CloseMainWindow()) { throw 'Could not close the overview' }
    Assert-Eventually {
        $process.Refresh()
        !$process.HasExited -and $process.MainWindowHandle -eq [IntPtr]::Zero -and (Get-Healthy)
    } 'close hides the overview and leaves the same process and health alive'
    $duplicate = [Diagnostics.Process]::Start($launch)
    Assert-Eventually { $duplicate.HasExited -and $duplicate.ExitCode -eq 0 -and (Get-Healthy) } 'no second application on the same port'
    Assert-Eventually {
        $process.Refresh()
        $process.MainWindowHandle -ne [IntPtr]::Zero -and $process.MainWindowTitle.StartsWith('Telegram')
    } 'second launch reopens the existing overview'
} finally {
    # Never stop any other gateway instance. Only reap the processes started by this test.
    foreach ($child in @($duplicate, $process)) {
        if ($null -ne $child) {
            if (!$child.HasExited) { $child.Kill(); $child.WaitForExit() }
            $child.Dispose()
        }
    }
    $client.Dispose()
    if ($Direct) { Remove-Item -LiteralPath $config,$secretFile }
}
