<#
.SYNOPSIS
    Registers (or updates) a Windows Scheduled Task that runs the HO downloader every few minutes.

.DESCRIPTION
    Runs Orient.DataSync.exe --once on a fixed interval, whether or not a user is logged on. Using --once
    (one cycle per fire) instead of --loop means a crash or hang can never wedge the schedule: the next
    fire starts a fresh process. Run this script from an ELEVATED PowerShell.

.EXAMPLE
    .\Register-SyncTask.ps1 -ExePath "D:\OrientApps\DataSync\Orient.DataSync.exe" -IntervalMinutes 15
#>
param(
    [Parameter(Mandatory = $true)] [string] $ExePath,
    [int]    $IntervalMinutes = 15,
    [string] $TaskName        = "OrientDataSync",
    [string] $WorkingDir      = ""
)

$ErrorActionPreference = "Stop"

if (-not (Test-Path $ExePath)) { throw "Executable not found: $ExePath" }
if (-not $WorkingDir) { $WorkingDir = Split-Path -Parent $ExePath }

$action = New-ScheduledTaskAction -Execute $ExePath -Argument "--once" -WorkingDirectory $WorkingDir

# Fire at startup and then every N minutes, forever.
$trigger = New-ScheduledTaskTrigger -AtStartup
$trigger.Repetition = (New-ScheduledTaskTrigger -Once -At (Get-Date) `
    -RepetitionInterval (New-TimeSpan -Minutes $IntervalMinutes) `
    -RepetitionDuration ([TimeSpan]::MaxValue)).Repetition

# Run as SYSTEM so it works with the machine's SQL Windows-auth and needs no stored password.
$principal = New-ScheduledTaskPrincipal -UserId "SYSTEM" -LogonType ServiceAccount -RunLevel Highest

$settings = New-ScheduledTaskSettingsSet -StartWhenAvailable `
    -MultipleInstances IgnoreNew `
    -ExecutionTimeLimit (New-TimeSpan -Hours 2) `
    -RestartCount 2 -RestartInterval (New-TimeSpan -Minutes 1)

if (Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue) {
    Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false
}

Register-ScheduledTask -TaskName $TaskName -Action $action -Trigger $trigger `
    -Principal $principal -Settings $settings `
    -Description "Downloads OrientOne data + evidence images from Azure to the HO server."

Write-Host "Registered task '$TaskName' - runs '$ExePath --once' every $IntervalMinutes minute(s) as SYSTEM."
Write-Host "Run once now to test:  Start-ScheduledTask -TaskName $TaskName"
Write-Host "Watch it:              Get-ScheduledTaskInfo -TaskName $TaskName"
