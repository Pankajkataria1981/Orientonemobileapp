<#
.SYNOPSIS
    Sets the four machine-level environment variables Orient.DataSync reads. Run ELEVATED.

.DESCRIPTION
    Prompts for the Azure SQL details and evidence paths and stores them as Machine env vars so the SYSTEM
    scheduled task can read them. You type the Azure reader password here — it is never printed or logged.
    The local target uses Windows authentication, so no local password is stored.

.EXAMPLE
    .\Set-SyncEnv.ps1
#>
param(
    [string] $AzureHost,                       # Azure VM Tailscale IP (100.x.y.z) or public IP
    [int]    $AzurePort      = 1433,
    [string] $SourceDatabase = "OrientOneDB",
    [string] $SourceLogin    = "sync_ro",
    [string] $TargetServer   = "localhost",
    [string] $TargetDatabase = "OrientOneMirror",
    [string] $EvidenceSource,                  # UNC/mounted path to the Azure evidence store (over Tailscale)
    [string] $EvidenceTarget = "D:\OrientEvidence"
)

$ErrorActionPreference = "Stop"

if (-not $AzureHost)      { $AzureHost      = Read-Host "Azure SQL host (Tailscale 100.x IP or public IP)" }
if (-not $EvidenceSource) { $EvidenceSource = Read-Host "Azure evidence store path (e.g. \\$AzureHost\EvidenceStore)" }

$sec = Read-Host "Azure reader password (login '$SourceLogin')" -AsSecureString
$pw  = [Runtime.InteropServices.Marshal]::PtrToStringAuto([Runtime.InteropServices.Marshal]::SecureStringToBSTR($sec))

$source = "Server=$AzureHost,$AzurePort;Database=$SourceDatabase;User ID=$SourceLogin;Password=$pw;Encrypt=True;TrustServerCertificate=True"
$target = "Server=$TargetServer;Database=$TargetDatabase;Integrated Security=True;TrustServerCertificate=True;Encrypt=False"

[Environment]::SetEnvironmentVariable('ORIENT_SYNC_SOURCE',          $source,         'Machine')
[Environment]::SetEnvironmentVariable('ORIENT_SYNC_TARGET',          $target,         'Machine')
[Environment]::SetEnvironmentVariable('ORIENT_SYNC_EVIDENCE_SOURCE', $EvidenceSource, 'Machine')
[Environment]::SetEnvironmentVariable('ORIENT_SYNC_EVIDENCE_TARGET', $EvidenceTarget, 'Machine')

$pw = $null; [GC]::Collect()

Write-Host ""
Write-Host "Set (Machine scope):"
Write-Host "  ORIENT_SYNC_SOURCE          = Server=$AzureHost,$AzurePort;Database=$SourceDatabase;User ID=$SourceLogin;Password=***;..."
Write-Host "  ORIENT_SYNC_TARGET          = $target"
Write-Host "  ORIENT_SYNC_EVIDENCE_SOURCE = $EvidenceSource"
Write-Host "  ORIENT_SYNC_EVIDENCE_TARGET = $EvidenceTarget"
Write-Host ""
Write-Host "Open a NEW shell (so it picks up the vars), then test:  Orient.DataSync.exe --dry-run"
