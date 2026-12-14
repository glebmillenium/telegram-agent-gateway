param(
    [string]$RuntimeDirectory = (Split-Path $PSScriptRoot -Parent),
    [switch]$RunController
)
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'GatewaySystem.psm1') -Force
try {
    if ($RunController) { Start-SystemController -RuntimeDirectory $RuntimeDirectory }
    else { Invoke-SystemEntry -RuntimeDirectory $RuntimeDirectory }
} catch {
    [Console]::Error.WriteLine('Telegram gateway system startup failed (' + $_.Exception.GetType().Name + ').')
    exit 1
}
