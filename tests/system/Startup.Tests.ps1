$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot '..\..\scripts\system\GatewaySystem.psm1') -Force
$script:checks = 0
function Check($condition, [string]$name) {
    if (-not $condition) { throw "FAILED: $name" }
    $script:checks++
}

$state = New-ComponentState
Check ((Resolve-Component $state Running 267009 'current' $true 1) -eq 'observe') 'adopt running component'
Check ($state.Attempts -eq 0) 'adoption does not launch a duplicate'
Check ((Resolve-Component $state Ready 267014 'current' $false 2) -eq 'paused') 'tray Stop is intentional'
Check ((Resolve-Component $state Ready 267014 'current' $false 600) -eq 'paused') 'intentional Stop stays stopped'
Check ((Resolve-Component $state Ready 267014 'current' $false 601 $true) -eq 'start') 'explicit application entry resumes'
Check ((Resolve-Component $state Running 267009 'next' $true 602) -eq 'observe') 'tray Start is observed'
Check ((Resolve-Component $state Ready 1 'next' $false 603) -eq 'backoff') 'crash uses bounded backoff'
Check ((Resolve-Component $state Ready 1 'next' $false 607) -eq 'start') 'unexpected exit recovers'
Check ((Resolve-Component $state Running 267009 'after_crash' $true 608) -eq 'observe') 'recovered process adopted'
Check ((Resolve-Component $state Ready 0 'after_crash' $false 609) -eq 'paused') 'normal tray Exit is intentional'

$fresh = New-ComponentState
Check ((Resolve-Component $fresh Ready 267014 'previous_logon' $false 1) -eq 'start') 'new logon starts despite previous-session Stop'
$occupied = New-ComponentState
Check ((Resolve-Component $occupied Ready 1 'external' $true 1) -eq 'attached') 'never start alongside existing stable process'
Check ($occupied.Attempts -eq 0) 'occupied component consumes no launch attempt'
Check ((Resolve-Component (New-ComponentState) Disabled 0 '' $false 1) -eq 'blocked') 'do not reenable disabled tasks'

$rapid = New-ComponentState
[void](Resolve-Component $rapid Ready 0 'old' $false 1)
Check ((Resolve-Component $rapid Ready 0 'new' $false 2) -eq 'paused') 'normal exit between observations is respected'
$exhausted = New-ComponentState
$exhausted.Attempts = 8
Check ((Resolve-Component $exhausted Ready 1 'old' $false 1000) -eq 'retry_limit') 'retry budget is bounded'

# A persisted intentional stop survives controller replacement in the same logon.
$copy = ($state | ConvertTo-Json | ConvertFrom-Json -AsHashtable)
Check ((Resolve-Component $copy Ready 0 'after_crash' $false 9999) -eq 'paused') 'persisted intent survives controller restart'
# Restart button stops first; the controller must not race the UI to launch.
$restart = New-ComponentState
[void](Resolve-Component $restart Running 267009 'run1' $true 1)
Check ((Resolve-Component $restart Ready 267014 'run1' $false 2) -eq 'paused') 'restart stop phase has no automatic compensation'
Check ((Resolve-Component $restart Running 267009 'run2' $true 3) -eq 'observe') 'restart start phase resumes observation'
Check ($restart.Desired) 'manual restart restores desired running state'

[pscustomobject]@{status='PASS';checks=$script:checks} | ConvertTo-Json -Compress
