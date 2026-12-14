param(
    [Parameter(Mandatory=$true)][string]$RuntimeDirectory,
    [Parameter(Mandatory=$true)][string]$BackupDirectory
)
$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath($RuntimeDirectory)
$backup = [IO.Path]::GetFullPath($BackupDirectory)
$production = Join-Path $root 'production'
$systemTask = 'TelegramGateway-CSharp-System'
$componentTasks = @('TelegramGateway-CSharp','TelegramGateway-CSharp-Tray')
if (-not [IO.Directory]::Exists($production) -or [IO.Directory]::Exists($backup)) { throw 'Invalid runtime or existing backup directory' }
foreach ($relative in @('bin\Gateway.exe','tray\GatewayTray.exe','production\Start-Gateway.ps1')) {
    if (-not [IO.File]::Exists((Join-Path $root $relative))) { throw 'Stable runtime is incomplete' }
}
$transport = Get-ScheduledTask -TaskName 'TelegramGateway-CSharp'
$shell = $transport.Actions[0].Execute
if (-not [IO.File]::Exists($shell) -or [IO.Path]::GetFileName($shell) -ne 'pwsh.exe') { throw 'PowerShell 7 launcher required' }
$user = [Security.Principal.WindowsIdentity]::GetCurrent().Name
$tasks = @{}
foreach ($name in $componentTasks) { $tasks[$name] = Export-ScheduledTask -TaskName $name }
$existing = Get-ScheduledTask -TaskName $systemTask -ErrorAction SilentlyContinue
if ($null -ne $existing -and $existing.State -eq 'Running') { throw 'Stop only the existing coordinator before updating startup registration' }
if ($null -ne $existing) { $tasks[$systemTask] = Export-ScheduledTask -TaskName $systemTask }
[void][IO.Directory]::CreateDirectory($backup)
foreach ($name in $tasks.Keys) { [IO.File]::WriteAllText((Join-Path $backup ($name+'.xml')),$tasks[$name]) }
$files = @{}
foreach ($name in @('GatewaySystem.psm1','Start-System.ps1')) {
    $target = Join-Path $production $name
    $files[$name] = [IO.File]::Exists($target)
    if ($files[$name]) { Copy-Item -LiteralPath $target -Destination (Join-Path $backup $name) }
}
$shortcut = Join-Path ([Environment]::GetFolderPath('Programs')) 'Telegram Gateway.lnk'
$shortcutExisted = [IO.File]::Exists($shortcut)
if ($shortcutExisted) { Copy-Item -LiteralPath $shortcut -Destination (Join-Path $backup 'Telegram Gateway.lnk') }
$manifest = @{runtime=$root;production=$production;system_task=$systemTask;
    previous_system_task=($null -ne $existing);files=$files;shortcut=$shortcut;shortcut_existed=$shortcutExisted;
    unchanged_hashes=@{}}
foreach ($relative in @('bin\Gateway.exe','tray\GatewayTray.exe','tray\GatewayTray.dll','production\Start-Gateway.ps1')) {
    $manifest.unchanged_hashes[$relative] = (Get-FileHash -LiteralPath (Join-Path $root $relative) -Algorithm SHA256).Hash
}
[IO.File]::WriteAllText((Join-Path $backup 'rollback.json'),($manifest | ConvertTo-Json -Depth 5))
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Restore-SystemStartup.ps1') -Destination (Join-Path $backup 'Restore-SystemStartup.ps1')

try {
    foreach ($name in @('GatewaySystem.psm1','Start-System.ps1')) {
        Copy-Item -LiteralPath (Join-Path $PSScriptRoot $name) -Destination (Join-Path $production $name)
    }
    foreach ($name in $componentTasks) {
        [xml]$document = $tasks[$name]
        $namespace = [Xml.XmlNamespaceManager]::new($document.NameTable)
        $namespace.AddNamespace('t',$document.DocumentElement.NamespaceURI)
        $triggers = $document.SelectSingleNode('/t:Task/t:Triggers',$namespace)
        if ($null -ne $triggers) { $triggers.RemoveAll() }
        $retry = $document.SelectSingleNode('/t:Task/t:Settings/t:RestartOnFailure',$namespace)
        if ($null -ne $retry) { [void]$retry.ParentNode.RemoveChild($retry) }
        # Registration updates the definition; it does not terminate its running instance.
        [void](Register-ScheduledTask -TaskName $name -Xml $document.OuterXml -Force)
    }
    $entry = Join-Path $production 'Start-System.ps1'
    $arguments = '-NoLogo -NoProfile -NonInteractive -WindowStyle Hidden -File "'+$entry+'" -RuntimeDirectory "'+$root+'" -RunController'
    $action = New-ScheduledTaskAction -Execute $shell -Argument $arguments -WorkingDirectory $production
    $trigger = New-ScheduledTaskTrigger -AtLogOn -User $user
    $settings = New-ScheduledTaskSettingsSet -StartWhenAvailable -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
        -MultipleInstances IgnoreNew -ExecutionTimeLimit ([TimeSpan]::Zero) -RestartCount 3 -RestartInterval ([TimeSpan]::FromMinutes(1))
    $task = New-ScheduledTask -Action $action -Trigger $trigger -Settings $settings -Principal $transport.Principal `
        -Description 'Telegram gateway application: one logon entry owns transport and tray lifecycle.'
    [void](Register-ScheduledTask -TaskName $systemTask -InputObject $task -Force)
    $wsh = New-Object -ComObject WScript.Shell
    try {
        $link = $wsh.CreateShortcut($shortcut)
        $link.TargetPath = $shell
        $link.Arguments = '-NoLogo -NoProfile -NonInteractive -WindowStyle Hidden -File "'+$entry+'" -RuntimeDirectory "'+$root+'"'
        $link.WorkingDirectory = $production
        $link.WindowStyle = 7
        $link.Description = 'Start or restore Telegram gateway and tray together'
        $link.IconLocation = (Join-Path $root 'tray\GatewayTray.exe')+',0'
        $link.Save()
    } finally { [void][Runtime.InteropServices.Marshal]::ReleaseComObject($wsh) }
    foreach ($relative in $manifest.unchanged_hashes.Keys) {
        if ((Get-FileHash -LiteralPath (Join-Path $root $relative) -Algorithm SHA256).Hash -ne $manifest.unchanged_hashes[$relative]) {
            throw 'Stable component changed during installation'
        }
    }
    [pscustomobject]@{status='installed';task=$systemTask;backup=$backup;shortcut=$shortcut;transport_restarted=$false} | ConvertTo-Json -Compress
} catch {
    foreach ($name in $tasks.Keys) { [void](Register-ScheduledTask -TaskName $name -Xml $tasks[$name] -Force) }
    if ($null -eq $existing -and (Get-ScheduledTask -TaskName $systemTask -ErrorAction SilentlyContinue)) {
        Unregister-ScheduledTask -TaskName $systemTask -Confirm:$false
    }
    foreach ($name in $files.Keys) {
        $target = Join-Path $production $name
        if ($files[$name]) { Copy-Item -LiteralPath (Join-Path $backup $name) -Destination $target }
        elseif (Test-Path -LiteralPath $target) { Remove-Item -LiteralPath $target }
    }
    if ($shortcutExisted) { Copy-Item -LiteralPath (Join-Path $backup 'Telegram Gateway.lnk') -Destination $shortcut }
    elseif (Test-Path -LiteralPath $shortcut) { Remove-Item -LiteralPath $shortcut }
    throw
}
