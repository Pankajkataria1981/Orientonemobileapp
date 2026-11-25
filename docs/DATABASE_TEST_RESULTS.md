# Database verification — actual results (2026-11-17)

Machine: Windows 11, .NET SDK 10.0.403, sqlcmd (ODBC 11 client), SqlLocalDB with engines 2014 (12.0.2000.8), 2019, 2025 (17.0.4025.3).
Two engines were used:

| Instance | Engine | Notes |
|---|---|---|
| `(localdb)\MSSQLLocalDB` | SQL Server 17.0.4025.3 Express | requested target; DB set to `COMPATIBILITY_LEVEL = 120` → only a **proxy** for 2014 |
| `(localdb)\OrientSql2014` | **SQL Server 2014 12.0.2000.8 (RTM) Express** | created with `sqllocaldb create OrientSql2014 12.0 -s`; a real 2014 engine (RTM, no SP). Instance left in place (empty) for future checks; remove with `sqllocaldb stop OrientSql2014 & sqllocaldb delete OrientSql2014` |

Test scripts used: `src/Orient.Database/Verification/Smoke.sql`, `src/Orient.Database/Verification/Permissions.sql`
(not part of the migrations). All functional test data in Smoke.sql is created inside a transaction that is rolled back.
Both verification databases were **dropped** at the end (no Orient databases remain on either instance; no `.mdf` files left).

## 1. Build and lint

```
dotnet build src/Orient.Database            → Build succeeded. 0 Warning(s) 0 Error(s)
dotnet run --project src/Orient.Database -- lint
  → lint: 18 file(s) scanned, 0 finding(s).   exit=0
```
Negative test of the linter (fixture in a scratch folder with forbidden syntax in code, comments and strings):
`lint --path <fixture>` → `24 finding(s)`, exit=1; every forbidden construct in code was reported
(STRING_AGG, DROP … IF EXISTS, CREATE OR ALTER, CONCAT_WS, TRIM(, DATEDIFF_BIG, AT TIME ZONE, GREATEST(, LEAST(, JSON_VALUE,
JSON_QUERY, OPENJSON, FOR JSON, ISJSON, STRING_SPLIT, TRANSLATE(, APPROX_COUNT_DISTINCT, COMPRESS(, DECOMPRESS(,
SESSION_CONTEXT, SYSTEM_VERSIONING, PERIOD FOR SYSTEM_TIME, DATA_COMPRESSION, ONLINE = ON); the same words inside
comments and string literals and `LTRIM(RTRIM(…))` were correctly ignored.

## 2. Migration on LocalDB 17 (compat 120)

```
sqllocaldb start MSSQLLocalDB
dotnet run --project src/Orient.Database -- migrate --connection "Server=(localdb)\MSSQLLocalDB;Integrated Security=true;TrustServerCertificate=true" --create-db OrientFieldForce_Verify --compat 120
```
Run 1 (final scripts, fresh DB): `Database OrientFieldForce_Verify created (READ_COMMITTED_SNAPSHOT ON).`,
`Compatibility level: 120 (changed from 170)`, 16 × `apply … ok`, `Migration finished: 16 applied, 0 unchanged.` exit=0.
Run 2 (same command): 15 × `skip … (unchanged)`, `apply 0016_DbRolesAndPermissions.sql (run-always) … ok`,
`Migration finished: 1 applied, 15 unchanged.` exit=0.

Script-level re-runnability: every `Scripts/0*.sql` was executed a second time directly with
`sqlcmd -E -b -f 65001 -i <file>` (sqlcmd default `QUOTED_IDENTIFIER OFF`) → all 16 `rc=0`;
`SELECT COUNT(*) FROM sys.sql_modules WHERE uses_quoted_identifier = 0 OR uses_ansi_nulls = 0` → `0`.

Change detection (same DB):
* after editing 0008 and 0012 → `apply 0008_Procedures_Common.sql (changed, re-apply)`, `apply 0012_Procedures_Reports.sql (changed, re-apply)`, `apply 0016… (run-always)`, `3 applied, 13 unchanged`, exit=0;
* copy of the scripts with one line appended to `0001_Security.sql` (`--scripts <copy> --dry-run`) →
  `ERROR: 0001_Security.sql was already applied with checksum b1ecfcf4… but the file has changed (d5d33079…)` exit=1;
* atomicity: a script `0099_Bad.sql` (CREATE TABLE / lowercase `go  ` / INSERT / `GO` / SELECT from a missing table) →
  `ERROR in 0099_Bad.sql, batch 3 (starts at line 5): Msg 208 … Invalid object name 'dbo.TableThatDoesNotExist'. The script was rolled back`,
  exit=1; afterwards the probe table did not exist and no AppSchemaVersion row was written.

## 3. Migration on the real SQL Server 2014 engine

```
dotnet run --project src/Orient.Database -- migrate --connection "Server=(localdb)\OrientSql2014;Integrated Security=true;TrustServerCertificate=true" --create-db OrientFieldForce_Verify14 --compat 120
```
(`OrientFieldForce_Verify` could not be used on this instance: `Msg 5170 Cannot create file 'C:\Users\admin\OrientFieldForce_Verify.mdf' because it already exists` — both LocalDB instances share the profile folder; the runner now prints such SQL errors without a stack trace.)
Run 1: `Server: SQL Server 12.0.2000.8 (Express Edition (64-bit))`, 16 × `apply … ok`, `16 applied, 0 unchanged`, exit=0.
Run 2: `1 applied, 15 unchanged` (0016 run-always), exit=0. Direct sqlcmd re-run of all 16 scripts: all `rc=0`.

Inventory (from the 2014 catalog): 57 tables (56 dbo + archive.AppEmployeeGPSLogArchive), 8 views, 5 scalar functions,
27 procedures, 1 table type, 110 non-PK indexes, 88 foreign keys, 104 CHECK constraints.

## 4. Smoke test (both engines, identical output apart from GUIDs/timestamps/hashes)

`sqlcmd -S <instance> -d <db> -E -b -I -f 65001 -W -s "|" -i Smoke.sql` → rc=0 on both. Results:

| Area | Result |
|---|---|
| Settings validation | `50130 … GPSUpdateIntervalSeconds must be between 30 and 3600`; `50130 … TransactionRetentionDays must be between 365 and 3650`; `50124 unknown setting key 'NoSuchKey'`; `50129 value must be a time HH:mm` |
| GPS device check | `50400 device is not registered to this employee` |
| GPS call 1 (6 rows: 3 Location, 1 GpsUnavailable without coordinates, 1 in-batch duplicate, 1 latitude 126) | `Received 6, Inserted 4, Duplicates 1, Rejected 1`; 4 accepted ids; rejected `COORDINATES_OUT_OF_RANGE` |
| GPS call 2 (same BatchID, same points) | `Received 6, Inserted 0, Duplicates 5, Rejected 1`, same 4 accepted ids; GPS rows for employee = 4; batch row `PointsReceived 6, PointsInserted 4, PointsDuplicate 1, PointsRejected 1, RepeatCount 1` |
| Late older point | inserted (1), but `LastLocation … OK newest point kept` (lat 26.914000 = newest fix); duty session `PointsReceived 5`, First/LastPointUtc correct |
| usp_Report_GpsGaps (600 s) | 2 gaps of 1200 s; the second shows `DiagnosticEventType 2, Reason GpsUnavailable` |
| usp_AppAlert_Raise ×2 | `IsNew 1, OccurrenceCount 1` then `IsNew 0, OccurrenceCount 2`; severity escalated 2→3; visible in vw_AppTrackingAlert |
| usp_AppActivityTimeline_Add ×2 same reference | `IsNew 1` then `IsNew 0` (same ActivityID) |
| usp_AppSettings_Set | global 300→120 (version 2), employee override `NO`→stored `false` (version 3), effective employee=`false` / global=`true`, override removal (version 4), same value again → `Changed 0`; `Delta 3, HistoryRows 3` |
| Lockout | FailedCount 1..4 with RemainingAttempts 4..1, 5th → `IsLockedOut 1`, LockoutEndUtc = now + 30 min, `ACCOUNT_LOCKED` event; successful login resets to 0/NULL and returns MustChangePassword 1 |
| Refresh tokens | issue → rotate `0 Rotated` → re-use old `3 ReuseDetected` → rotate the (now family-revoked) new token `3 ReuseDetected`; active tokens 0; `TOKEN_REUSE` events 2 |
| Views / computed | vw_AppAttendanceEvidence 1 row; visit DurationMinutes 42 |
| Reports | DailyAttendance `CheckedInOnly`; MissingAttendance empty (employee checked in); FuelByVehicle 1 vehicle 20.000 L / 2094.40 / AvgRate 104.72, FuelType 1; VisitSummary 1 completed, avg 42 min; SyncHealth row with HasSyncProblem 1 (on duty, never sent a heartbeat) |
| usp_Dashboard_Kpis | Active 1, Field 1, OnDuty 1, Present 1, Missing 0, GpsFresh 0 / Stale 1 (5-min-old fix > 120 s × 2), VisitsCompleted 1, FuelTx 1 / 2094.40 / 20.000, PendingVerification 3, OpenAlerts 1, HighOrCritical 1, DevicesWithSyncProblems 1 |
| Audit chain | 3 × usp_AppAuditLog_Insert (one with 20,000 Devanagari characters = multi-chunk) → VerifyChain `IsValid 1, RowsChecked 3` |
| Tamper detection (trigger disabled by dbo inside the rolled-back tx) | modified NewValues of row 2 → `IsValid 0, FirstBrokenAuditID 2, RowHashMismatch`; deleted row 2 → `IsValid 0, FirstBrokenAuditID 3, PrevHashMismatch` |
| Rollback | `Transaction rolled back.` |
| UPDATE / DELETE AppAuditLog (trigger enabled) | `OK UPDATE blocked: 50210 AppAuditLog is append-only…`, `OK DELETE blocked: 50210 …`; chain still valid |
| Retention guards | ArchiveGps(cutoff = now) → `50602 Refused … GPSDataRetentionDays (180 days)`; MarkEvidenceForDeletion(now − 300 d) → `50605 Refused … at least 365 days`; PurgeExpiredTokens inside a transaction → `50600`; default runs of all 5 retention procs → `Succeeded`, 0 rows; all 7 runs logged in AppRetentionRun |
| Left behind | Employees 0, Credentials 0, GpsRows 0, Attendance 0, Alerts 0, Tokens 0, SettingsVersion 1. Only rows written outside the rolled-back transaction remained (audit rows from section C / the permission test — 1 on LocalDB 17, 3 on 2014 where the smoke ran twice — and AppRetentionRun rows), in databases that were dropped afterwards |
| Seed | Roles 7, Permissions 25, RolePermissions 93, Settings 55, VisitTypes 8, Purposes 9, Departments 1, CompanyProfile 1; per role: SuperAdmin 25, Admin 24, Supervisor 12 (team), HRManager 11, Auditor 11, FleetManager 9, Employee 1 (self) |

## 5. Permission test (both engines)

`sqlcmd … -i Permissions.sql` (EXECUTE AS login-less users in each role; users dropped afterwards, `perm-test users left: 0`):

| Role | Test | Outcome |
|---|---|---|
| app | UPDATE / INSERT AppAuditLog directly | denied 229 / denied 229 |
| app | EXEC usp_AppAuditLog_Insert | allowed |
| app | DELETE AppAttendance | denied 229 |
| app | UPDATE AppSettings directly / EXEC usp_AppSettings_Set | denied 229 / denied 229 |
| app | EXEC usp_Retention_PurgeExpiredTokens | denied 229 |
| app | build `dbo.GpsPointTableType` + EXEC InsertBatch | allowed (proc ran; refused the unknown device with 50400) |
| app | DELETE AppEmployeeGPSLog | denied 229 |
| report | SELECT AppUserCredential / SELECT AppEmployee | denied 229 / allowed |
| report | EXEC usp_Dashboard_Kpis / EXEC usp_AppAlert_Raise | allowed / denied 229 |
| worker | SELECT AppRefreshToken / SELECT archive table | denied 229 / denied 229 (retention procs reach it by ownership chaining) |

## 6. HASHBYTES limit on SQL Server 2014 (12.0.2000.8)

* `HASHBYTES('SHA2_256', @v)` with an 8001-byte `VARBINARY(MAX)` variable → `Msg 8152 String or binary data would be truncated.`
* The same input written as an expression (`CAST(REPLICATE(...,8000) AS VARBINARY(MAX)) + 0x00`) → **no error, hash identical
  to the hash of the first 8000 bytes (silent truncation)**.
* Therefore `ufn_Sha256_Long` uses 3984-character chunks (32-byte running hash + 7968 = 8000 bytes). On 2014:
  a change at character 15,000 of a 20,000-character value changes the hash (`YES`); NULL and empty string hash differently (`YES`).
  `ufn_Sha256_Long(REPLICATE(N'x', 20000))` = `2284b363…c1548` on both 12.0.2000.8 and 17.0.4025.3.

## 7. bootstrap-admin (LocalDB 17 verify DB, password = random value in ORIENT_BOOTSTRAP_PASSWORD, never printed)

* `--code ADMIN01 --name "Verify Admin"` → `SuperAdmin 'ADMIN01' created (EmployeeID 3). The password must be changed at first login.` + reminder to remove the env var; exit 0.
  Stored: role SuperAdmin, MustChangePassword 1, IsPortalUser 1, hash prefix `$argon2id$v=19$m=65536,t=3,p=2`, length 100;
  audit row `BootstrapAdmin / AppEmployee / 3 / System`; VerifyChain `IsValid 1`.
* second run (`ADMIN02`) → `Refused: an active SuperAdmin already exists.` exit 3.
* on the 2014 DB without the env var and with redirected stdin → `No console available: set ORIENT_BOOTSTRAP_PASSWORD.` exit 2;
  with a 6-character password → `Password must be at least 8 characters.` exit 2; employees still 0.

## 8. Defects found and fixed during verification
1. `usp_AppSettings_Set`: removing an override (`@SettingValue = NULL`) was treated as "unchanged" because of NULL
   three-valued logic → replaced by an explicit NULL-safe, case-sensitive comparison; re-tested (Delta 3, History 3).
2. Scripts executed by sqlcmd without `-I` created modules with `QUOTED_IDENTIFIER OFF` (breaks DML on tables with filtered
   indexes, Msg 1934) → every script now starts with `SET ANSI_NULLS ON; SET QUOTED_IDENTIFIER ON;`; re-tested (0 modules off).
3. Runner printed a stack trace for SQL errors outside a script → now prints `SQL ERROR: Msg …` and exits 1.
4. `usp_Report_FuelByVehicle` returned NULL FuelType for vehicles not in the master → falls back to the transaction's fuel type.

## 9. Cleanup
```
DROP DATABASE OrientFieldForce_Verify    (MSSQLLocalDB)  → dropped
DROP DATABASE OrientFieldForce_Verify14  (OrientSql2014) → dropped
remaining OrientFieldForce% databases: 0 on both instances; no OrientFieldForce*.mdf in C:\Users\admin
```

---------------------------------------------------------------------------------------------------------------------
# Enterprise modules 0019–0026 — actual results (2026-11-18)

Engine: `(localdb)\OrientSql2014` = **SQL Server 12.0.2000.8 (2014 RTM) Express**, database compatibility level 120.
Throwaway database `OrientEnt_Verify14` (created by the runner, dropped at the end). The dev databases
`OrientFieldForce_AdminDev` / `OrientFieldForce_ApiDev` on the same instance were not connected to or modified.

## E1. Lint
```
dotnet run --project src/Orient.Database -- lint --path src/Orient.Database/Scripts        → lint: 28 file(s) scanned, 0 finding(s).  exit=0
dotnet run --project src/Orient.Database -- lint --path src/Orient.Database/Verification   → lint: 3 file(s) scanned, 0 finding(s).
```

## E2. Migration (fresh DB) and idempotency
```
sqllocaldb start OrientSql2014
dotnet run --project src/Orient.Database -- migrate --connection "Server=(localdb)\OrientSql2014;Integrated Security=true;TrustServerCertificate=true" --create-db OrientEnt_Verify14 --compat 120 --scripts src/Orient.Database/Scripts
```
Run 1: `Server: SQL Server 12.0.2000.8 (Express Edition (64-bit))`, `Compatibility level: 120`, 26 × `apply … ok`
(0019 20 ms, 0020 21 ms, 0021 47 ms, 0022 47 ms, 0023 37 ms, 0024 26 ms, 0025 45 ms, 0026 8 ms),
`Migration finished: 26 applied, 0 unchanged.` exit=0.
Run 2 (same DB): `apply 0016 (run-always) … ok`, `apply 0026 (run-always) … ok`, all others `skip … (unchanged)`,
`Migration finished: 2 applied, 24 unchanged.` exit=0.
Script-level re-run: 0019–0026 executed a second time directly with `sqlcmd -b -I -f 65001` → exit=0 for every script; the
re-applied 0025 inserted 0 permissions / 0 role grants / 0 settings / 0 masters (metadata updates only).
The whole sequence (drop DB → migrate → migrate again) was repeated after smoke-script fixes with the same outcome.

Seed state after run 1: AppPermission 63 (0 without DisplayName), AppSettings 103 global rows, leave types 6, purposes 5,
policies 6, broadcast categories 8; role grants SuperAdmin 63, Admin 61, HRManager 22, Supervisor 16, Auditor 13, Employee 19,
FleetManager 11; Hindi text round-trips (`आपातकालीन चेतावनी`); `CK_AppAlert_AlertType` = `([AlertType]>=(1) AND [AlertType]<=(30))`;
modules with QUOTED_IDENTIFIER OFF: 0.

## E3. Smoke test `src/Orient.Database/Verification/EnterpriseSmoke.sql`
`sqlcmd -S "(localdb)\OrientSql2014" -d OrientEnt_Verify14 -E -I -f 65001 -W -s "|" -i EnterpriseSmoke.sql` →
**80 checks, 80 passed, 0 failed** (final run). Highlights (expected = actual):

| Area | Check | Result |
|---|---|---|
| Scope | self scope → `ZT_S` | PASS |
| Scope | team scope, M ← A ← B ← C (3 levels, 3 departments) + assigned dept D2 + self → `ZT_A,ZT_B,ZT_C,ZT_M,ZT_P,ZT_Q,ZT_SA,ZT_Y` | PASS |
| Scope | dept override (`AppUserDataScope`) own D1 + assigned unit U1 + self → `ZT_C,ZT_DV,ZT_IN,ZT_M,ZT_S,ZT_X,ZT_Z` | PASS |
| Scope | manager cycle P↔Q terminates → `ZT_P,ZT_Q`; inactive viewer → empty; all scope → every employee (14) | PASS |
| Scope | `fn_AppAccessibleEmployees` object type `IF` (inline TVF) | PASS |
| Perm | Employee role 19 codes; D override removes `attendance.mark`; expired D ignored; G adds `leave.admin`; expired G ignored | PASS |
| Perm | D override on `access.manage` wins over SuperAdmin role grant (63 → 62) | PASS |
| Perm | inactive role grants nothing; inactive employee → 0 rows (`usp_AppAccess_GetEffective` RS2: `IsActive 0, DataScope NULL`) | PASS |
| Touch | `usp_AppAccess_Touch @EmployeeID` → 1 row, `@RoleID` (Supervisor) → 2 rows; AccessVersion deltas 1/1/1/0; no params → 50141 | PASS |
| Audit | first PrevHash = 32 zero bytes; new → Duplicate 0; same EventUUID → Duplicate 1 with the same AuditEventID, 1 stored row; NULL EventUUID → generated; 25,000-char JSON stored | PASS |
| Audit | Verify (5 rows) IsValid 1, HeadMatches 1; UPDATE → 50230; DELETE recent/unarchived → 50231; row count unchanged | PASS |
| Audit | trigger disabled by dbo + row modified → `IsValid 0, RowHashMismatch` at that id; last row deleted → `IsValid 0, HeadMismatch` | PASS |
| Retention | cutoff too new → 50620; AuditRetentionDays 100 → 50130 (settings min 365); with 365: 3 old rows archived (`Succeeded/3`), live/archive/checkpoint 2/3/1, checkpoint LastRowHash = PrevHash of first live row, Verify 1/2/1, re-upload of archived UUID → Duplicate 1, archive DELETE → 50232; device-event archive `Succeeded/0`; broadcast purge ran (0) | PASS |
| Leave | second Debit same request/year → 2601 (no double deduction); next-year Debit ok; one Reversal ok; positive Debit → 547; short leave To ≤ From → 547; second final decision same level → 2601; reject without remarks → 547; AppLeaveAudit DELETE → 50250 | PASS |
| Broadcast | duplicate recipient → 2627 (PK); read receipt for non-recipient → 547; DeliveredToApp without DeliveredUtc → 547 | PASS |
| Salary | second slip same employee/month → 2627; `..\..\` FileReference → 547; duplicate CardNumber → 2601 | PASS |
| Alert | AlertType 25 accepted, 31 → 547; AppAlertResolution UPDATE → 50240; `usp_AppAlert_Raise @AlertType = 19` → **50101** (see open item) | PASS (documents the open item) |
| DbPerm | report: CardNumber/DateOfBirthLocal → 230, `COUNT(*)` on AppEmployee → 230, EmployeeCode allowed, verification audit / access grants → 229, CardNumberRef → 230, AppAuditEvent SELECT + `usp_AppAuditEvent_Verify` allowed, `usp_AppAccess_Touch` → 229 | PASS |
| DbPerm | app: fn / Touch / `usp_AppAuditEvent_Insert` allowed; direct INSERT AppAuditEvent → 229; UPDATE CardNumber → 230, UPDATE UpdatedUtc allowed; DELETE ledger → 229; retention proc → 229; archive SELECT → 229 | PASS |
| DbPerm | portal: UPDATE CardNumber allowed, UPDATE AppAuditEvent → 229; worker: SELECT access grants → 229, `usp_Retention_ArchiveDeviceEvents` allowed | PASS |

## E4. Defects found during this verification
1. Smoke-script defects only (no schema change needed): wrong expectations (error 213 for INSERT-EXEC with two result sets;
   a sign test hit the unique index first) and retention procedures called via `INSERT … EXEC` — that opens a transaction, so the
   procedures correctly refused with 50600. Fixed in the script; final run 80/80.
2. Observed behaviour (documented, intended): with column-level DENY the report role cannot `SELECT *` / `COUNT(*)` on AppEmployee.
3. Open item outside the allowed scope: `usp_AppAlert_Raise` (0008) rejects AlertType > 18 — 0008 was not modified.

## E5. Cleanup
```
DROP DATABASE OrientEnt_Verify14 (OrientSql2014) → dropped; remaining user databases: OrientFieldForce_AdminDev, OrientFieldForce_ApiDev (untouched)
```