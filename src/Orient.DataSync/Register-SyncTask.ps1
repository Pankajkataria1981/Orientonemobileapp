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
    [string] $WorkingDir      = "",
    # Run the task as this account instead of SYSTEM. Needed when the cycle must read the evidence SMB share
    # (SYSTEM can't use a saved share credential): use a dedicated account that holds a cmdkey credential to the
    # share AND has rights on the local SQL. Leave blank to run as SYSTEM (data-only, no evidence).
    [string] $RunAsUser       = ""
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

$settings = New-ScheduledTaskSettingsSet -StartWhenAvailable `
    -MultipleInstances IgnoreNew `
    -ExecutionTimeLimit (New-TimeSpan -Hours 2) `
    -RestartCount 2 -RestartInterval (New-TimeSpan -Minutes 1)

if (Get-ScheduledTask -TaskName $TaskName -ErrorAction SilentlyContinue) {
    Unregister-ScheduledTask -TaskName $TaskName -Confirm:$false
}

if ($RunAsUser) {
    # Dedicated account (can read the evidence share via its cmdkey credential, and has local SQL rights).
    $sec = Read-Host "Password for '$RunAsUser'" -AsSecureString
    $pw  = [Runtime.InteropServices.Marshal]::PtrToStringAuto([Runtime.InteropServices.Marshal]::SecureStringToBSTR($sec))
    Register-ScheduledTask -TaskName $TaskName -Action $action -Trigger $trigger -Settings $settings `
        -User $RunAsUser -Password $pw -RunLevel Highest `
        -Description "Downloads OrientOne data + evidence images from Azure to the HO server."
    $pw = $null; [GC]::Collect()
    Write-Host "Registered task '$TaskName' - runs '$ExePath --once' every $IntervalMinutes minute(s) as $RunAsUser."
} else {
    # SYSTEM: fine for SQL (Windows-auth, no stored password) but CANNOT read the SMB evidence share.
    $principal = New-ScheduledTaskPrincipal -UserId "SYSTEM" -LogonType ServiceAccount -RunLevel Highest
    Register-ScheduledTask -TaskName $TaskName -Action $action -Trigger $trigger `
        -Principal $principal -Settings $settings `
        -Description "Downloads OrientOne data from Azure to the HO server (SYSTEM; data only, no evidence share)."
    Write-Host "Registered task '$TaskName' - runs '$ExePath --once' every $IntervalMinutes minute(s) as SYSTEM (data only)."
}
Write-Host "Run once now to test:  Start-ScheduledTask -TaskName $TaskName"
Write-Host "Watch it:              Get-ScheduledTaskInfo -TaskName $TaskName"
