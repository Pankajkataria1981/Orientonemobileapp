# In-house approval on the HO server

This is the end-to-end setup for doing **approvals in-house** on the HO PC against a **local copy** of the Azure
data, with the **same codebase** running in both places. It builds on the downloader in
[DATA_SYNC_HO.md](DATA_SYNC_HO.md).

```
Azure VM (phones upload)  ──Orient.DataSync (one-way, scheduled)──▶  HO PC: OrientOneMirror + evidence folder
   source of field data                                              Admin portal here → HO staff approve → ERP
```

## How approvals are protected from the refresh

The download is one-way and refreshes tables each cycle, so approvals are protected two ways (both in
`appsettings.json`, already set):

- **`PreserveColumns`** — on `AppFuelTransaction`, `AppAttendance`, `AppVisitMaster` the sync refreshes every column
  from Azure **except** the review columns (`VerificationStatus`, `ReviewedByEmployeeID`, `ReviewedUtc`,
  `ReviewerRemarks`), which keep their **local** value. (`AppActivityTimeline.VerificationStatus` too.)
- **`ExcludeTables`** — `AppApprovalHistory` and `AppVisitApproval` are never synced; the local copy owns them.

Proven: a fuel transaction approved locally (`VerificationStatus=2` + remarks) and its `AppApprovalHistory` row
**survive a full sync cycle untouched**.

Also handled automatically: audit/ledger tables with append-only triggers (`AppAuditLog`, `AppAuditEvent`,
`AppAuditEventHead`, `AppAuditArchiveCheckpoint`, `AppAlertResolution`, `AppLeaveAudit`, `AppLeaveBalanceLedger`)
are copied **insert-new-only** (never updated/deleted), so their triggers don't reject the write.

## Build order (important)

The local DB must be a **full app database** (tables + procedures + views + seed), not just copied tables — the
Admin portal needs all of it. So build the schema with the app's own migrator **first**, then let the sync fill it
with data. (If you re-point at a partially-built DB, drop it and redo in this order.)

### 1. Build `OrientOneMirror` with the full schema (done once; elevated)
```powershell
# Drop any partial copy, then migrate the full schema (same scripts as the VM):
sqlcmd -S localhost -E -b -Q "IF DB_ID('OrientOneMirror') IS NOT NULL BEGIN ALTER DATABASE OrientOneMirror SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE OrientOneMirror; END"
dotnet D:\OrientApps\_staging\DbTool\Orient.Database.dll migrate --connection "Server=localhost;Database=OrientOneMirror;Integrated Security=True;TrustServerCertificate=True;Encrypt=False" --create-db OrientOneMirror --compat 120
```

### 2. Fill it with Azure data
```powershell
D:\OrientApps\DataSync\Orient.DataSync.exe --once --no-evidence   # data (confirm: "0 failed")
D:\OrientApps\DataSync\Orient.DataSync.exe --evidence-only        # images (needs the share — see §4)
```
HO staff log in with their **normal (Azure) credentials** — users/roles/permissions/password hashes sync down.

## 3. Run the Admin portal locally against the mirror

Approvals use the **Admin portal only** (it talks to SQL directly), so you don't need the API locally. Publish the
same Admin build and point it at the mirror with env vars (same keys the VM uses, different values):

```powershell
dotnet publish src\Orient.Admin\Orient.Admin.csproj -c Release -o D:\OrientApps\ApprovalAdmin
```
Set for that site (machine scope, or in the IIS site's environment):
```
Database__ConnectionString = Server=localhost;Database=OrientOneMirror;Integrated Security=True;TrustServerCertificate=True;Encrypt=False
EvidenceStorage__RootPath   = D:\OrientEvidence
```
(plus any other keys the VM's Admin sets — data-protection, etc.). Recommended: a **separate IIS site** (e.g.
`OrientApprovalAdmin` on its own port + app pool) so it doesn't disturb any existing local instance. The app pool
identity needs read on `D:\OrientEvidence` and rights on `OrientOneMirror`. The portal then shows each record with
its evidence images inline, and HO staff approve/reject there.

## 4. Schedule the sync (data + images) as a dedicated account

SYSTEM can run the data sync but **can't read the SMB evidence share**. For images on a schedule, run the task as a
dedicated account that holds the share credential and has local SQL rights:

```powershell
# One-time on the HO PC, as the dedicated account (e.g. OrientSync): cache the share credential
cmdkey /add:orient-one.tail87ddea.ts.net /user:orient-one\ho_reader /pass

# Register the scheduled task to run as that account, elevated:
D:\OrientApps\DataSync\Register-SyncTask.ps1 -ExePath D:\OrientApps\DataSync\Orient.DataSync.exe -IntervalMinutes 15 -RunAsUser "OFPL1397\OrientSync"
Start-ScheduledTask -TaskName OrientDataSync
Get-ScheduledTaskInfo -TaskName OrientDataSync
```
The `OrientSync` account needs: `cmdkey` credential to `\\orient-one...\OrientData`, **read** on `D:\OrientEvidence`
(write for the sync), and `dbcreator`/`db_owner` on `OrientOneMirror`. (SYSTEM-only, `-RunAsUser` omitted, gives
data-only syncing with no images.)

## 5. ERP

Point your ERP import at `OrientOneMirror`. Approved fuel records are those with `VerificationStatus = 2` (Verified);
`AppApprovalHistory` holds the decision trail. Table list: see [DATA_SYNC_HO.md](DATA_SYNC_HO.md).

## Notes

- **Re-running the schema migrator later** (new app version with new tables/columns): run step 1's `migrate` again
  (without the drop) against `OrientOneMirror` to add them, the same as the VM. The sync also auto-creates new
  tables / adds new columns on its own, but running the migrator keeps the local schema a true match (procs/views).
- **New approvable types (leave, salary):** add their review columns to `PreserveColumns` and their history tables to
  `ExcludeTables` the same way, if you start approving those in-house too.
