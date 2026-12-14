Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function New-ComponentState {
    @{ Desired = $true; SeenRunning = $false; LastRun = ''; Attempts = 0; NextTry = 0.0 }
}

function Resolve-Component {
    param([hashtable]$State, [string]$TaskState, [long]$Result, [string]$LastRun,
          [bool]$Occupied, [double]$Now, [bool]$Ensure = $false)
    if ($Ensure) {
        $State.Desired = $true; $State.SeenRunning = $false
        $State.Attempts = 0; $State.NextTry = 0.0
    }
    if ($State.LastRun -ne '' -and $State.LastRun -ne $LastRun) { $State.SeenRunning = $true }
    $State.LastRun = $LastRun
    if ($TaskState -in @('Running','Queued')) {
        $State.SeenRunning = $true; $State.Desired = $true
        return 'observe'
    }
    if ($TaskState -ne 'Ready') { return 'blocked' }
    # Task.Stop (the tray's Stop/Restart buttons) and normal tray exit are intent.
    if (-not $Ensure -and $State.SeenRunning -and $Result -in @(0,267014)) {
        $State.Desired = $false
    }
    if (-not $State.Desired) { return 'paused' }
    if ($Occupied) { return 'attached' } # Never start a second transport or icon.
    if ($State.Attempts -ge 8) { return 'retry_limit' }
    if ($Now -lt $State.NextTry) { return 'backoff' }
    $State.Attempts++
    $State.NextTry = $Now + [Math]::Min(60, 5 * [Math]::Pow(2, $State.Attempts - 1))
    $State.SeenRunning = $false
    return 'start'
}

function Get-SystemNames([string]$RuntimeDirectory) {
    $sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
    $bytes = [Text.Encoding]::UTF8.GetBytes([IO.Path]::GetFullPath($RuntimeDirectory).ToLowerInvariant())
    $hash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)).Substring(0,16)
    @{ Mutex = "Local\TelegramGateway.System.$sid.$hash"; Ensure = "Local\TelegramGateway.Ensure.$sid.$hash" }
}

function Get-LogonKey {
    if (-not ('GatewaySystem.NativeSession' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
namespace GatewaySystem {
 public static class NativeSession {
  [StructLayout(LayoutKind.Sequential)] struct Luid { public uint Low; public int High; }
  [StructLayout(LayoutKind.Sequential)] struct Stats {
   public Luid TokenId, AuthenticationId; public long Expiration;
   public int TokenType, Impersonation; public uint Charged, Available, Groups, Privileges;
   public Luid Modified;
  }
  [DllImport("advapi32.dll", SetLastError=true)] static extern bool OpenProcessToken(IntPtr p,uint a,out IntPtr t);
  [DllImport("advapi32.dll", SetLastError=true)] static extern bool GetTokenInformation(IntPtr t,int c,out Stats s,int n,out int r);
  [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
  [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
  public static string Logon() {
   if(!OpenProcessToken(GetCurrentProcess(),8,out var t)) throw new InvalidOperationException("Session unavailable");
   try {
    if(!GetTokenInformation(t,10,out var s,Marshal.SizeOf<Stats>(),out _)) throw new InvalidOperationException("Session unavailable");
    return s.AuthenticationId.High.ToString("X8")+s.AuthenticationId.Low.ToString("X8");
   } finally { CloseHandle(t); }
  }
 }
}
'@
    }
    return [GatewaySystem.NativeSession]::Logon()
}

function Get-ComponentSnapshot {
    param($Folder, [string]$TaskName, [string]$Executable)
    $task = $Folder.GetTask($TaskName)
    try {
        $names = @{ 0='Unknown'; 1='Disabled'; 2='Queued'; 3='Ready'; 4='Running' }
        $state = $names[[int]$task.State]
        $session = [Diagnostics.Process]::GetCurrentProcess().SessionId
        $ids = @()
        foreach ($process in [Diagnostics.Process]::GetProcessesByName([IO.Path]::GetFileNameWithoutExtension($Executable))) {
            try {
                if ($process.SessionId -eq $session -and $process.MainModule.FileName -ieq $Executable) {
                    if ($process.ProcessName -eq 'GatewayTray') {
                        $command = (Get-CimInstance Win32_Process -Filter ("ProcessId="+$process.Id)).CommandLine
                        if ($command -match '(?:^|\s)--overview(?:\s|$)') { continue }
                    }
                    $ids += $process.Id
                }
            } catch { throw 'Component ownership could not be verified' }
            finally { $process.Dispose() }
        }
        $occupied = $ids.Count -gt 0
        if (-not $occupied -and $state -eq 'Ready' -and [IO.Path]::GetFileName($Executable) -eq 'Gateway.exe') {
            # An unrelated listener must not cause a second transport to be launched.
            $occupied = @([Net.NetworkInformation.IPGlobalProperties]::GetIPGlobalProperties().GetActiveTcpListeners() |
                Where-Object Port -eq 8765).Count -gt 0
        }
        [pscustomobject]@{ State=$state; Result=[long]$task.LastTaskResult;
            LastRun=([datetime]$task.LastRunTime).ToUniversalTime().ToString('o'); Pids=$ids; Occupied=$occupied }
    } finally { [void][Runtime.InteropServices.Marshal]::ReleaseComObject($task) }
}

function Start-Component($Folder, [string]$TaskName) {
    $task = $Folder.GetTask($TaskName)
    try {
        if ([int]$task.State -ne 3) { return }
        $run = $task.Run($null)
        if ($null -ne $run) { [void][Runtime.InteropServices.Marshal]::ReleaseComObject($run) }
    } finally { [void][Runtime.InteropServices.Marshal]::ReleaseComObject($task) }
}

function Write-SystemState([string]$Path, $Data) {
    $temporary = $Path + '.' + [Guid]::NewGuid().ToString('N') + '.tmp'
    try {
        [IO.File]::WriteAllText($temporary, ($Data | ConvertTo-Json -Depth 8), [Text.UTF8Encoding]::new($false))
        [IO.File]::Move($temporary, $Path, $true)
    } finally {
        if ([IO.File]::Exists($temporary)) { [IO.File]::Delete($temporary) }
    }
}

function Invoke-SystemEntry {
    param([string]$RuntimeDirectory, [string]$SystemTaskName = 'TelegramGateway-CSharp-System')
    $names = Get-SystemNames $RuntimeDirectory
    $service = $folder = $task = $null
    try {
        $service = New-Object -ComObject Schedule.Service
        $service.Connect(); $folder = $service.GetFolder('\'); $task = $folder.GetTask($SystemTaskName)
        if ([int]$task.State -eq 1) { throw 'System startup task is disabled' }
        if ([int]$task.State -ne 4) {
            $run = $task.Run($null)
            if ($null -ne $run) { [void][Runtime.InteropServices.Marshal]::ReleaseComObject($run) }
        }
        for ($attempt = 0; $attempt -lt 40; $attempt++) {
            try {
                $signal = [Threading.EventWaitHandle]::OpenExisting($names.Ensure)
                try { [void]$signal.Set(); return } finally { $signal.Dispose() }
            } catch [Threading.WaitHandleCannotBeOpenedException] { Start-Sleep -Milliseconds 250 }
        }
        throw 'System controller did not become available'
    } finally {
        foreach ($item in @($task,$folder,$service)) {
            if ($null -ne $item -and [Runtime.InteropServices.Marshal]::IsComObject($item)) {
                [void][Runtime.InteropServices.Marshal]::ReleaseComObject($item)
            }
        }
    }
}

function Start-SystemController {
    param([string]$RuntimeDirectory)
    $root = [IO.Path]::GetFullPath($RuntimeDirectory)
    $names = Get-SystemNames $root
    $mutex = [Threading.Mutex]::new($false,$names.Mutex)
    $owned = $false; $signal = $service = $folder = $null
    try {
        try { $owned = $mutex.WaitOne(0) } catch [Threading.AbandonedMutexException] { $owned = $true }
        if (-not $owned) { return }
        $signal = [Threading.EventWaitHandle]::new($false,[Threading.EventResetMode]::AutoReset,$names.Ensure)
        $key = Get-LogonKey
        $stateFile = Join-Path $root 'production\system-state.json'
        $states = @{ Gateway=(New-ComponentState); Tray=(New-ComponentState) }
        $fresh = $true
        if ([IO.File]::Exists($stateFile)) {
            try {
                $saved = [IO.File]::ReadAllText($stateFile) | ConvertFrom-Json -AsHashtable
                if ($saved.version -eq 1 -and $saved.logon_key -eq $key) {
                    foreach ($name in @('Gateway','Tray')) {
                        foreach ($field in @('Desired','SeenRunning','LastRun','Attempts','NextTry')) {
                            $states[$name][$field] = $saved.components[$name].intent[$field]
                        }
                    }
                    $fresh = $false
                }
            } catch { throw 'Existing system intent state could not be read' }
        }
        $service = New-Object -ComObject Schedule.Service; $service.Connect(); $folder = $service.GetFolder('\')
        $specs = @(
            @{Name='Tray'; Task='TelegramGateway-CSharp-Tray'; Exe=(Join-Path $root 'tray\GatewayTray.exe')},
            @{Name='Gateway'; Task='TelegramGateway-CSharp'; Exe=(Join-Path $root 'bin\Gateway.exe')}
        )
        $ensure = $fresh
        while ($true) {
            $components = @{}
            $now = [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds() / 1000.0
            foreach ($spec in $specs) {
                $snapshot = Get-ComponentSnapshot $folder $spec.Task $spec.Exe
                $action = Resolve-Component $states[$spec.Name] $snapshot.State $snapshot.Result $snapshot.LastRun $snapshot.Occupied $now $ensure
                if ($action -eq 'start') { Start-Component $folder $spec.Task }
                $components[$spec.Name] = @{ intent=$states[$spec.Name]; task_state=$snapshot.State;
                    task_result=$snapshot.Result; pids=@($snapshot.Pids); action=$action }
            }
            $healthy = $false
            try {
                $response = Invoke-RestMethod -Uri 'http://127.0.0.1:8765/health' -NoProxy -TimeoutSec 2
                $healthy = $response.status -eq 'ok' -and $response.runtime -eq 'dotnet'
            } catch { }
            $applicationState = if (-not $states.Gateway.Desired) { 'paused' }
                elseif ($healthy -and $components.Tray.pids.Count -gt 0) { 'ready' } else { 'starting_or_degraded' }
            Write-SystemState $stateFile @{version=1;logon_key=$key;controller_pid=$PID;timestamp_utc=[DateTimeOffset]::UtcNow.ToString('o');
                state=$applicationState;healthy=$healthy;components=$components}
            $ensure = $signal.WaitOne(2000)
        }
    } finally {
        foreach ($item in @($folder,$service)) {
            if ($null -ne $item -and [Runtime.InteropServices.Marshal]::IsComObject($item)) {
                [void][Runtime.InteropServices.Marshal]::ReleaseComObject($item)
            }
        }
        if ($null -ne $signal) { $signal.Dispose() }
        if ($owned) { $mutex.ReleaseMutex() }
        $mutex.Dispose()
    }
}

Export-ModuleMember -Function New-ComponentState,Resolve-Component,Get-SystemNames,Get-LogonKey,Invoke-SystemEntry,Start-SystemController
