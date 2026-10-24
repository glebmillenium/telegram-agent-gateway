param(
    [ValidateSet('check', 'serve', 'status')][string]$Action = 'check',
    [Parameter(Mandatory=$true)][string]$ConfigPath
)
$gatewayRoot = Split-Path -Parent $PSScriptRoot
$gatewayPython = Join-Path $gatewayRoot '.venv\Scripts\python.exe'
& $gatewayPython -m telegram_gateway.runtime $Action --config $ConfigPath
exit $LASTEXITCODE
