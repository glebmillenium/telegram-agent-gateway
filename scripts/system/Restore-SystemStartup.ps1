param([Parameter(Mandatory=$true)][string]$BackupDirectory)
$ErrorActionPreference = 'Stop'
$backup = [IO.Path]::GetFullPath($BackupDirectory)
$saved = Get-Content -Raw -LiteralPath (Join-Path $backup 'rollback.json') | ConvertFrom-Json -AsHashtable
# Only the coordinator is stopped. Component tasks and the working transport stay alive.
$coordinator = Get-ScheduledTask -TaskName $saved.system_task -ErrorAction SilentlyContinue
if ($null -ne $coordinator -and $coordinator.State -eq 'Running') {
    Stop-ScheduledTask -TaskName $saved.system_task
    for ($n=0;$n -lt 40;$n++) {
        if ((Get-ScheduledTask -TaskName $saved.system_task).State -ne 'Running') { break }
        Start-Sleep -Milliseconds 250
    }
    if ((Get-ScheduledTask -TaskName $saved.system_task).State -eq 'Running') { throw 'Coordinator stop not confirmed' }
}
foreach ($name in @('TelegramGateway-CSharp','TelegramGateway-CSharp-Tray')) {
    [void](Register-ScheduledTask -TaskName $name -Xml ([IO.File]::ReadAllText((Join-Path $backup ($name+'.xml')))) -Force)
}
if ($saved.previous_system_task) {
    [void](Register-ScheduledTask -TaskName $saved.system_task -Xml ([IO.File]::ReadAllText((Join-Path $backup ($saved.system_task+'.xml')))) -Force)
} elseif ($null -ne $coordinator) { Unregister-ScheduledTask -TaskName $saved.system_task -Confirm:$false }
foreach ($name in $saved.files.Keys) {
    $target = Join-Path $saved.production $name
    if ($saved.files[$name]) { Copy-Item -LiteralPath (Join-Path $backup $name) -Destination $target }
    elseif (Test-Path -LiteralPath $target) { Remove-Item -LiteralPath $target }
}
if ($saved.shortcut_existed) { Copy-Item -LiteralPath (Join-Path $backup 'Telegram Gateway.lnk') -Destination $saved.shortcut }
elseif (Test-Path -LiteralPath $saved.shortcut) { Remove-Item -LiteralPath $saved.shortcut }
Write-Output 'Startup registration restored; transport, secrets, routes and message storage unchanged.'
