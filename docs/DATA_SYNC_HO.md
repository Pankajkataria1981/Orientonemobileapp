# HO data + image downloader (`Orient.DataSync`)

Pulls all OrientOne **SQL data** and **evidence images** from the Azure server **down to the HO (in-house)
server** on a schedule, so approval and ERP work happen entirely in-house. It is **catalog-driven**: it reads the
source schema every run, so new tables are created, new columns are added, and dropped columns are tolerated —
**no code change when the schema grows**. Everything else is in [`appsettings.json`](../src/Orient.DataSync/appsettings.json).

```
Azure VM (phones upload here)  ──outbound pull──▶  HO server (SQL mirror + image folder)  ──▶  your ERP
          source                                            target
```

## How it decides what to copy

- **Tables ≤ `FullReloadMaxRows` (default 100k):** fully refreshed each run (an upsert by primary key), so edits and
  approvals made on Azure are caught. With `PropagateDeletes: false` (default) a row deleted on Azure is **kept**
  locally — nothing you are reviewing disappears.
- **Larger tables (GPS logs, evidence, audit):** **incremental** — only rows past the last watermark
  (`ModifiedUtc`/`UpdatedUtc`/… if present, else `RowNo`) are pulled. Progress is stored per table in
  `dbo._SyncState` on the target, so a run resumes where the last left off.
- **Images:** `AppEvidence` stores a `StoragePath` (the file lives on disk), so the files are copied from the Azure
  evidence folder to the HO folder, keyed on `ReceivedUtc` so only newly-arrived photos copy each run.

## 1. Connectivity — keep Azure the only front door

Your HO PC should make an **outbound** connection to Azure and open **no public ports**. Two ways, pick one:

- **Tailscale (recommended).** You already use it for the OCR PC. Add the Azure VM and the HO PC to your tailnet;
  then use the Azure VM's Tailscale IP in the connection string and the evidence UNC path. No SQL/SMB port is ever
  exposed to the public internet.
- **Direct IP.** If you must use Azure's public IP, lock the **Azure SQL/NSG firewall** to your office's IP only.
  The tool works either way — it is just a connection string.

## 2. A read-only login on Azure (least privilege)

Create a reader-only SQL login the sync uses (so a leaked sync credential cannot change field data):

```sql
-- On the Azure OrientOneDB
CREATE LOGIN sync_ro WITH PASSWORD = '<strong-password>';
CREATE USER sync_ro FOR LOGIN sync_ro;
ALTER ROLE db_datareader ADD MEMBER sync_ro;   -- read everything, write nothing
```

Give the HO PC **read** access to the Azure **evidence store** folder (share it read-only over Tailscale).

## 3. Build / publish to the HO server

Framework-dependent (needs the .NET 10 runtime on the HO PC):

```powershell
dotnet publish src\Orient.DataSync\Orient.DataSync.csproj -c Release -o D:\OrientApps\DataSync
```

Self-contained (no runtime needed on the HO PC):

```powershell
dotnet publish src\Orient.DataSync\Orient.DataSync.csproj -c Release -r win-x64 --self-contained -o D:\OrientApps\DataSync
```

## 4. Configure (no rebuild needed)

Secrets go in **environment variables** (machine-level), referenced from `appsettings.json` as `env:NAME`:

```powershell
# Run elevated; these are machine-wide so the SYSTEM scheduled task can read them.
[Environment]::SetEnvironmentVariable('ORIENT_SYNC_SOURCE', 'Server=100.x.y.z,1433;Database=OrientOneDB;User ID=sync_ro;Password=***;Encrypt=True;TrustServerCertificate=True', 'Machine')
[Environment]::SetEnvironmentVariable('ORIENT_SYNC_TARGET', 'Server=localhost;Database=OrientOneMirror;Integrated Security=True;TrustServerCertificate=True', 'Machine')
[Environment]::SetEnvironmentVariable('ORIENT_SYNC_EVIDENCE_SOURCE', '\\100.x.y.z\EvidenceStore', 'Machine')
[Environment]::SetEnvironmentVariable('ORIENT_SYNC_EVIDENCE_TARGET', 'D:\OrientEvidence', 'Machine')
```

The shipped `appsettings.json` already points at these and sets `CreateTargetDatabase: "OrientOneMirror"` — a
**dedicated mirror database** the tool builds itself (no foreign keys, so copy order never matters). Keeping the
mirror separate from the local app DB is the clean setup; edit the file to change anything.

## 5. First run — prove it, in order

```powershell
cd D:\OrientApps\DataSync
.\Orient.DataSync.exe --dry-run            # shows each table's plan (full/incremental + watermark); copies nothing
.\Orient.DataSync.exe --once --no-evidence # data only, one pass
.\Orient.DataSync.exe --evidence-only      # then the images
.\Orient.DataSync.exe --once               # full cycle (data + images)
```

## 6. Put it on a schedule

```powershell
# Elevated:
D:\OrientApps\DataSync\Register-SyncTask.ps1 -ExePath D:\OrientApps\DataSync\Orient.DataSync.exe -IntervalMinutes 15
Start-ScheduledTask -TaskName OrientDataSync      # test it now
Get-ScheduledTaskInfo -TaskName OrientDataSync    # last run time + result
```

It registers a task that runs `--once` every 15 minutes as **SYSTEM** (so local SQL Windows-auth works with no
stored password). `--once` per fire means a hang can never wedge the schedule — the next fire is a fresh process.

## 7. Feeding your ERP

Point your ERP import at the **mirror DB** (`OrientOneMirror`) on the HO PC. Core tables:

| Area | Tables |
|------|--------|
| **Fuel** | `AppFuelTransaction` (head), `AppFuelOCRResult`, `AppFuelCorrectionAudit`, `AppFuelFraudAlert`, `AppVehicleMaster` (`FuelType` + `AllowedFuelTypes`), `AppVehicleAssignment`, `AppFuelStationMaster` |
| **People / org** | `AppEmployee`, `AppDepartment`, `AppReportingLocation`, `AppUnit` |
| **Attendance / duty / GPS** | `AppAttendance`, `AppAttendanceCorrection`, `AppDutySession`, `AppEmployeeGPSLog`, `AppEmployeeLastLocation` |
| **Visits** | `AppVisitMaster`, `AppVisitActivity`, `AppVisitApproval` |
| **Leave / salary** | `AppLeaveRequest`, `AppLeaveApproval`, `AppLeaveBalance`, `AppSalarySlip` |
| **Approvals / audit** | `AppApprovalHistory`, `AppAuditEvent`, `AppVerificationResult` |
| **Images** | `AppEvidence` — join to any record via `OwnerType` + `OwnerID`; the file is at `TargetPath\<StoragePath>` |

`dbo._SyncState` (sync bookkeeping) and `dbo.AppSchemaVersion` are excluded from the mirror by default.

## Notes / limits

- **Updates on huge tables:** incremental catches new rows and rows whose watermark advances. If a >100k-row table
  gets in-place status edits and its watermark is insert-only, set `{ "FullReload": true }` for it (or give it a
  `ModifiedUtc`) in `TableOverrides`.
- **Deletes:** off by default. Set `PropagateDeletes: true` only if you want an exact mirror.
- **Security:** reader-only source login, outbound-only from the HO PC, images never leave your network.
