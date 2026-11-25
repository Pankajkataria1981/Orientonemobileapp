# Orient Smart Field Force — Database (SQL Server 2014)

> Source of truth for DDL: `src/Orient.Database/Scripts/*.sql`. This document explains it. Conventions follow
> `docs/ARCHITECTURE.md` §4 (UTC `DATETIME2(3)` `…Utc` columns, local business dates `DATE` `…Local`, enum values from
> `Orient.Domain/Enums.cs`, client GUID PK + `RowNo` clustered for offline transaction tables).
> Verification evidence: `docs/DATABASE_TEST_RESULTS.md`.

## 1. Scripts and the runner

| Script | Kind | Content |
|---|---|---|
| `0001_Security.sql` | table (apply once) | schema-version table, company, departments, reporting locations, employees, credentials, roles/permissions, devices, refresh tokens, login/security/data-access logs |
| `0002_Attendance_Duty_Evidence.sql` | table | attendance, corrections, duty sessions, evidence, verification results |
| `0003_Tracking.sql` | table | GPS upload batches, GPS log ★, last location, geo events, `dbo.GpsPointTableType` (TVP) |
| `0004_Visits.sql` | table | visit types/purposes, parties, assignments, visits, activities, checklist, follow-ups, approvals |
| `0005_Fuel.sql` | table | vehicles, vehicle assignments, stations, fuel transactions, OCR results, corrections, fuel fraud alerts |
| `0006_Common.sql` | table | settings (+version, history), sync audit, activity timeline, notifications, alerts, approval history, audit log, app releases, e-mail outbox, retention runs |
| `0007_Functions_Views.sql` | `reapply-on-change` | settings functions, spec-named views, live-location and sync-health views |
| `0008_Procedures_Common.sql` | `reapply-on-change` | alert raise, timeline add, settings set |
| `0009_Procedures_Audit.sql` | `reapply-on-change` | hash functions, audit insert/verify/head, append-only trigger |
| `0010_Procedures_Security.sql` | `reapply-on-change` | login audit, lockout, refresh-token issue/rotate/revoke |
| `0011_Procedures_Tracking.sql` | `reapply-on-change` | GPS batch ingestion |
| `0012_Procedures_Reports.sql` | `reapply-on-change` | reports + dashboard KPIs |
| `0013_Archive.sql` | table | `archive` schema + `archive.AppEmployeeGPSLogArchive` |
| `0014_Procedures_Retention.sql` | `reapply-on-change` | archival / purge procedures |
| `0015_SeedData.sql` | `reapply-on-change` | roles, permissions, role map, settings, visit masters, company placeholder, HO department |
| `0016_DbRolesAndPermissions.sql` | `run-always` | database roles + GRANT/DENY |
| `0017_Evidence_ManualCapture.sql` | table | `AppEvidence.ManualCapture` |
| `0018_ReleaseSignerAndPermissions.sql` | table | `AppAppRelease.SignerCertSha256`; Admin loses `app.release.manage` |
| `0019_AccessControl.sql` | table (+ modules, apply once) | M1: AppPermission metadata, AppUnit, AppEmployee.UnitID, data scope, overrides, AccessVersion, device permission snapshot, `fn_AppUserEffectiveDataScope`, `fn_AppAccessibleEmployees`, `fn_AppEffectivePermissions`, `usp_AppAccess_GetEffective`, `usp_AppAccess_Touch` |
| `0020_AuditEvents.sql` | table (+ modules) | M5: AppAuditEvent (hash chain), head row, archive + checkpoint, triggers, insert/verify/head procs, `usp_Retention_ArchiveAuditEvents` |
| `0021_DeviceSecurity.sql` | table (+ modules) | M5: connectivity / GPS-integrity / device-security events (+ archive), AppAlert CK 1..30, AppAlertResolution, `usp_Retention_ArchiveDeviceEvents` |
| `0022_Leave.sql` | table (+ trigger) | M2: leave masters, eligibility, policy, holidays, requests, approvals, hierarchy, balances, ledger, attachments, leave audit |
| `0023_SalarySlips.sql` | table (+ proc) | M3: AppEmployee.CardNumber/DateOfBirthLocal, slips, file versions, import batch/items, verification audit, access grants, access audit, `usp_Report_SalarySlipMissing` |
| `0024_Broadcast.sql` | table (+ proc) | M4: categories, broadcasts, recipients, groups, deliveries, read receipts, acks, push token, `usp_Retention_PurgeBroadcasts` |
| `0025_EnterpriseSeed.sql` | `reapply-on-change` | permission registry metadata, default role grants §1.1, settings §7, leave types/purposes/policies, broadcast categories |
| `0026_EnterpriseDbPermissions.sql` | `run-always` | GRANT/DENY for the enterprise objects (runs after 0016 every time) |
| `0027_SupervisorMobileAccess.sql` | once | `mobile.use` for Supervisor and HRManager (login now requires the effective permission) |
| `../Verification/EnterpriseSmoke.sql` | manual test | 80-check smoke test for 0019–0026 (throwaway `OrientEnt_*` DB only) |
| `manual/CreateLogins.sql` | manual template | server logins → users → roles (`<<SET_STRONG_PASSWORD>>` placeholders) |
| `manual/IndexMaintenance.sql` | manual (SQL Agent) | weekly reorganize/rebuild, statistics, CHECKDB |

Every script is idempotent (`IF OBJECT_ID(...) IS NULL CREATE TABLE`, `IF NOT EXISTS (sys.indexes …) CREATE INDEX`,
`DROP … ; GO CREATE …` for modules, `IF NOT EXISTS`/update-metadata seeding) and starts with
`SET ANSI_NULLS ON; SET QUOTED_IDENTIFIER ON;` (filtered indexes require it; sqlcmd defaults QUOTED_IDENTIFIER to OFF).

### Runner commands (`src/Orient.Database`)

```powershell
# build (scripts are copied to bin/<cfg>/net10.0/Scripts)
dotnet build src/Orient.Database

# 2014-compatibility lint (exit 1 on findings); --path to scan another folder
dotnet run --project src/Orient.Database -- lint

# create DB if missing (also sets READ_COMMITTED_SNAPSHOT ON), set compat 120, apply scripts
dotnet run --project src/Orient.Database -- migrate --connection "Server=SQLHOST;Integrated Security=true;TrustServerCertificate=true" --create-db OrientFieldForce --compat 120
#   existing DB: put Database=OrientFieldForce in the connection string and omit --create-db
#   --dry-run lists what would run; --timeout <sec> (default 600); --scripts <dir> overrides the script folder

# first SuperAdmin (password from env var or no-echo prompt; MustChangePassword = 1)
$env:ORIENT_BOOTSTRAP_PASSWORD = '<typed by the operator>'
dotnet run --project src/Orient.Database -- bootstrap-admin --connection "...;Database=OrientFieldForce" --code ADMIN01 --name "Full Name" [--email x] [--mobile x] [--department HO] [--mobile-user]
Remove-Item Env:ORIENT_BOOTSTRAP_PASSWORD
```

Runner rules:
* Scripts in `Scripts/*.sql` (top level only) run in ordinal file-name order, split on lines that contain only `GO`
  (case-insensitive, surrounding whitespace allowed). Each script runs in **one transaction** (all batches or none);
  `-- orient:no-transaction` in the first 5 lines disables that (not used today).
* `dbo.AppSchemaVersion(ScriptName, Checksum, AppliedUtc, AppliedBy, ApplyCount, ExecutionMs)` stores the SHA-256 of the
  LF-normalised UTF-8 text (CRLF/LF differences do not count as changes).
* Unchanged → skipped. Changed + `-- orient:reapply-on-change` → re-applied. `-- orient:run-always` → every run
  (0016: dropping/recreating a procedure drops its object-level DENYs, so permissions are re-asserted each time).
  Changed table script without a marker → **error, exit 1** ("add a new numbered migration"). Never edit 0001–0006/0013 after go-live; add `0017_…`.
* Exit codes: 0 ok, 1 failure/lint findings, 2 usage, 3 refused (bootstrap-admin).
* The runner is executed by a DBA/deployment account (needs `CREATE DATABASE`/`db_owner`); runtime logins never are.

### 2014 compatibility
* Target: SQL Server 2014 **Standard** (no partitioning, no ONLINE index rebuild, no data compression, no columnstore, no In-Memory OLTP).
* `lint` rejects: JSON_VALUE/JSON_QUERY/JSON_MODIFY/OPENJSON/FOR JSON/ISJSON, STRING_AGG/STRING_SPLIT/STRING_ESCAPE, CONCAT_WS,
  TRIM(, TRANSLATE(, DROP … IF EXISTS, CREATE OR ALTER, SYSTEM_VERSIONING, PERIOD FOR SYSTEM_TIME, APPROX_COUNT_DISTINCT,
  DATEDIFF_BIG, AT TIME ZONE, COMPRESS(/DECOMPRESS(, SESSION_CONTEXT, GREATEST(/LEAST(, DATE_BUCKET, DATETRUNC, GENERATE_SERIES,
  and Enterprise-only DATA_COMPRESSION, ONLINE = ON, COLUMNSTORE, MEMORY_OPTIMIZED, PARTITION FUNCTION/SCHEME. Comments,
  string literals and [bracketed] identifiers are ignored.
* LocalDB 17 (`MSSQLLocalDB`) is a newer engine: compatibility level 120 + lint is only a **proxy** for 2014.
  This machine also has the real SQL Server 2014 LocalDB engine (12.0.2000.8): `sqllocaldb create OrientSql2014 12.0 -s`
  creates an instance on which all scripts and smoke tests were also executed (see test results). Still run the scripts on
  the production 2014 server (patch level) before go-live.
* **HASHBYTES on 2014**: input above 8000 bytes either raises Msg 8152 or — in some expression forms — is **silently truncated
  to 8000 bytes** (verified on 12.0.2000.8). All long values are therefore hashed in 3984-character chunks (32-byte running
  hash + 7968 bytes = 8000 bytes).

## 2. ER overview (main relations)

```mermaid
erDiagram
    AppDepartment ||--o{ AppEmployee : has
    AppEmployee ||--o{ AppEmployee : manages
    AppEmployee ||--|| AppUserCredential : "logs in with"
    AppEmployee ||--o{ AppUserRole : has
    AppRole ||--o{ AppUserRole : grants
    AppRole ||--o{ AppRolePermission : contains
    AppPermission ||--o{ AppRolePermission : in
    AppEmployee ||--o{ AppEmployeeLocation : "reports to"
    AppReportingLocation ||--o{ AppEmployeeLocation : ""
    AppEmployee ||--o{ AppDeviceRegistration : owns
    AppEmployee ||--o{ AppRefreshToken : holds
    AppDeviceRegistration ||--o{ AppRefreshToken : bound
    AppEmployee ||--o{ AppAttendance : records
    AppEmployee ||--o{ AppDutySession : works
    AppDutySession ||--o{ AppEmployeeGPSLog : "tracks (logical, no FK)"
    AppEmployee ||--o{ AppEmployeeGPSLog : emits
    AppGPSUploadBatch ||--o{ AppEmployeeGPSLog : "uploads (logical)"
    AppEmployee ||--|| AppEmployeeLastLocation : "last fix"
    AppEmployee ||--o{ AppVisitAssignment : "is assigned"
    AppVisitAssignment ||--o| AppVisitMaster : "started as"
    AppVisitTypeMaster ||--o{ AppVisitMaster : types
    AppPartyMaster ||--o{ AppVisitMaster : visited
    AppVisitMaster ||--o{ AppVisitActivity : has
    AppVisitActivity ||--o{ AppVisitChecklistResult : has
    AppVisitMaster ||--o{ AppVisitFollowUp : creates
    AppVisitMaster ||--o{ AppVisitApproval : reviewed
    AppVehicleMaster ||--o{ AppVehicleAssignment : "assigned via"
    AppEmployee ||--o{ AppVehicleAssignment : drives
    AppVehicleMaster ||--o{ AppFuelTransaction : refuelled
    AppFuelStationMaster ||--o{ AppFuelTransaction : at
    AppFuelTransaction ||--o{ AppFuelOCRResult : "OCR per field"
    AppFuelTransaction ||--o{ AppFuelCorrectionAudit : corrected
    AppFuelTransaction ||--o{ AppFuelFraudAlert : flags
    AppEvidence }o--|| AppAttendance : "OwnerType 1"
    AppEvidence }o--|| AppDutySession : "OwnerType 2"
    AppEvidence }o--|| AppVisitMaster : "OwnerType 3"
    AppEvidence }o--|| AppFuelTransaction : "OwnerType 4"
    AppVerificationResult }o--|| AppEvidence : "same OwnerType/OwnerID"
    AppEmployee ||--o{ AppActivityTimeline : timeline
    AppEmployee ||--o{ AppAlert : concerns
```

`AppEvidence`, `AppVerificationResult`, `AppApprovalHistory`, `AppAlert`, `AppActivityTimeline` reference their owner
polymorphically via `OwnerType`/`ReferenceType` (= `OwnerType` enum: 1 Attendance, 2 DutySession, 3 Visit, 4 Fuel) +
GUID — no FK. GPS rows have no FK to duty session/batch because offline points may arrive before the duty-start record.

## 3. Tables

Legend: **PK** primary key; GUID tables = client-generated `UNIQUEIDENTIFIER PRIMARY KEY NONCLUSTERED` + `RowNo BIGINT IDENTITY` `UNIQUE CLUSTERED`.
All tables have `CreatedUtc`/`UpdatedUtc`-style UTC columns with `DEFAULT (SYSUTCDATETIME())`.

### Organisation & security (0001)
| Table | Purpose / key columns | Relationships & notes |
|---|---|---|
| AppSchemaVersion | Runner bookkeeping: ScriptName (UX), Checksum, AppliedUtc, ApplyCount | — |
| AppCompanyProfile | Single row (`CompanyProfileID = 1` CHECK): name EN/HI, tagline, address, phone, email, website, support contact, `LogoPath` + `LogoSha256` (no blob) | `CompanyProfileDto` |
| AppDepartment | DepartmentCode (UX), names EN/HI, parent, head | seeded `HO` |
| AppReportingLocation | Geofence: Latitude/Longitude `DECIMAL(9,6)`, RadiusMeters (10–10000), `LocationType` = AttendanceCategory value 1 Office / 2 ReportingPlace / 5 Site | `ReportingLocationDto` |
| AppEmployee | EmployeeCode (UX, login), FullName/FullNameHindi, DepartmentID, Designation, Mobile, Email, ManagerEmployeeID (self FK), PreferredLanguage (`en`/`hi`), IsFieldEmployee, IsActive, ReferencePhotoPath/Sha256 | read by `SqlSettingsProvider` (DepartmentID) |
| AppEmployeeLocation | employee ↔ reporting location, IsPrimary (filtered UX: one primary per employee) | |
| AppEmployeeAttendanceCategory | PK (EmployeeID, Category) — allowed AttendanceCategory values | `AllowedAttendanceCategories` |
| AppUserCredential | PK EmployeeID; `PasswordHash` (Argon2id PHC string), MustChangePassword, PasswordChangedUtc, PasswordExpiresUtc, FailedCount, LastFailedUtc, LockoutEndUtc, LastLoginUtc, IsPortalUser, IsMobileUser, SecurityStamp | lockout procs |
| AppPasswordHistory | previous hashes (reuse prevention), ChangeReason | |
| AppPasswordResetRequest | forgot-password requests; Status 1 Pending, 2 Completed, 3 Rejected, 4 Expired | `ForgotPasswordRequest` |
| AppRole | RoleName (UX), `DataScope` `all`/`dept`/`team`/`self` (= JWT `scope_data`), IsSystem | seeded from `Roles` |
| AppPermission | PermissionCode (UX), Category | seeded from `Permissions` |
| AppRolePermission / AppUserRole | M:N maps | |
| AppDeviceRegistration | DeviceID (app GUID, PK NC), EmployeeID, Status (DeviceStatus 0–3), hardware/app info, approval/revocation, **last heartbeat diagnostics** (pending counts, storage, last sync, last error, permissions, services, battery-optimisation, clock skew, DeviceSignals) | `DeviceInfo`, `DeviceHeartbeatRequest` |
| AppRefreshToken | TokenHash `CHAR(64)` lower-hex (UX), FamilyID, SessionID (`sid`), EmployeeID, DeviceID, Client mobile/portal, ExpiresUtc, RevokedUtc/Reason, ReplacedByTokenID (rotation chain) | rotation proc |
| AppLoginAudit | every attempt: code entered, Result (LoginResultCode 0–8), channel, IP, UA, app version | |
| AppSecurityEvent | ACCOUNT_LOCKED, TOKEN_REUSE, … with Severity (AlertSeverity) | |
| AppDataAccessLog | who viewed whose location/evidence/export | |

### Attendance, duty, evidence (0002)
| Table | Purpose / key columns |
|---|---|
| AppAttendance (GUID) | `AttendanceSubmitRequest`: AttendanceType, Category, ReportingLocationID, **AttendanceDateLocal**, DeviceCaptureTimeUtc, ServerReceivedUtc, full GeoFix (lat/lon/accuracy/altitude/speed/heading/FixTimeUtc/provider/IsMockLocation — all NULL when no fix), DeviceSignals, Remarks, CapturedOffline, SettingsVersion, ClockSkewSeconds; server: DistanceFromLocationMeters, InsideGeofence, VerificationStatus, RiskScore, RiskLevel, Flags, reviewer |
| AppAttendanceCorrection | correction requests/decisions (Status 1 Pending, 2 Approved, 3 Rejected) |
| AppDutySession (GUID) | duty = tracking session: Status (DutyStatus), StartDateLocal, TrackingIntervalSeconds, start/end GeoFix, DeviceSignals, EndReason (`Employee`/`DutyWindowExpired`/`Logout`/`ServerForced`), **PointsReceived/FirstPointUtc/LastPointUtc/LastPointReceivedUtc** maintained by the GPS proc, GpsDistanceKm |
| AppEvidence (GUID = EvidenceRef.EvidenceId) | OwnerType+OwnerID, EmployeeID, Kind (EvidenceKind), DeclaredSha256, DeclaredSizeBytes, ContentType, CapturedUtc, device quality (Sharpness/Brightness/FacesDetected/LivenessPassed); server: ReceivedUtc (NULL until binary arrives), StoredSha256, StoredSizeBytes, StoragePath, dimensions, ServerFacesDetected, PerceptualHash (64-bit dHash as BIGINT), DuplicateOfEvidenceID, AvScanStatus, RetentionStatus (0 Active, 1 MarkedForDeletion, 2 FileDeleted, 3 LegalHold) |
| AppVerificationResult | per rule: OwnerType/OwnerID, RuleCode, Passed, ScoreContribution, Details, Source `Server`/`AI`/`Reviewer`, RuleVersion |

### Tracking (0003)
| Table | Purpose / key columns |
|---|---|
| AppGPSUploadBatch (GUID BatchID) | one row per `GpsBatchRequest.BatchId`: received/inserted/duplicate/rejected counts, first/last capture, device clock + skew, RepeatCount (re-sends) |
| ★ AppEmployeeGPSLog | `GPSLogRowID BIGINT IDENTITY` clustered PK, `GPSEventID` UX; EmployeeID, DeviceID, DutySessionID, EventType (TrackingEventType; Location rows must have coordinates — CHECK), Latitude/Longitude, AccuracyMeters, Speed (m/s), Heading, Altitude, DeviceCaptureTimeUtc (original device time), FixTimeUtc, ServerReceivedTimeUtc, BatteryLevel, ChargingStatus, LocationProvider, MockLocationSignal, SyncStatus, TrackingSettingsVersion, UploadBatchID |
| AppEmployeeLastLocation | PK EmployeeID — newest Location fix (only replaced by a *newer* capture time), last event of any type, LastServerContactUtc |
| AppGeoEvent | derived events (geofence enter/exit, stop, gap) |
| type `dbo.GpsPointTableType` | TVP = `GpsPointDto` (doubles as FLOAT; procedure converts/clamps) |

### Visits (0004)
| Table | Purpose / key columns |
|---|---|
| AppVisitTypeMaster / AppVisitPurposeMaster | code (UX), names EN/HI, SortOrder, IsActive (`MasterItemDto`) |
| AppPartyMaster | customer/vendor/factory/site/government/bank/other with optional coordinates/radius |
| AppVisitAssignment (GUID = VisitPlanRequest.AssignmentId) | supervisor plan: AssignedEmployeeID, AssignedByEmployeeID, type/purpose/party, contact, LocationText + coordinates, **PlannedDateLocal**, PlannedTimeLocal `TIME(0)` (DTO "HH:mm"), Priority, Instructions, ExpectedOutcome, Status (VisitStatus), VisitID |
| AppVisitMaster (GUID) | create + check-in (GeoFix, ResolvedAddress, signals, offline flag, distance to planned) + check-out (GeoFix, Outcome, WorkCompleted, FollowUp*, NextAction, Remarks), **VisitDateLocal**, Status, computed `DurationMinutes`, verification/risk |
| AppVisitActivity (GUID = ActivityId) | notes, work details, contact details |
| AppVisitChecklistResult | `ChecklistItemDto` rows, UX (VisitActivityID, ItemText) |
| AppVisitFollowUp / AppVisitApproval | follow-up tasks; supervisor decisions (VerificationStatus 2/3/4) |

### Fuel (0005)
| Table | Purpose / key columns |
|---|---|
| AppVehicleMaster | RegistrationNumber, **RegistrationNormalized (UX)**, FuelType, TankCapacity, ExpectedEfficiency, LastAcceptedOdometerKm/Utc |
| AppVehicleAssignment | vehicle ↔ employee with FromDateLocal/ToDateLocal (authorised-vehicle rule) |
| AppFuelStationMaster | known stations with coordinates |
| AppFuelTransaction (GUID) | for each `OcrValue` field (VehicleNumber, Odometer, Rate, Quantity, Amount, BillNumber): `<F>Detected`, `<F>Confidence`, final value, `<F>Corrected`, `<F>CorrectionReason`, `<F>Source` (OcrSource); VehicleNumberNormalized, BillNumberNormalized, BillDateLocal, ReceiptDeferred, capture context (GeoFix + signals), **TransactionDateLocal**, computed PreviousOdometerKm, DistanceSinceLastKm, EfficiencyKmPerUnit, ComputedAmount, AmountDifference, DistanceToStationMeters, verification/risk |
| AppFuelOCRResult | per field per source (Device/Server/Manual) incl. model name & duration |
| AppFuelCorrectionAudit | every correction (stage Device / Review) with reason |
| AppFuelFraudAlert | one row per triggered rule (UX FuelTransactionID+RuleCode), explanation, score, status (`FraudAlertDto`) |

### Common (0006)
| Table | Purpose / key columns |
|---|---|
| AppSettings | SettingKey + ScopeType `Global`/`Department`/`Employee` + ScopeID (UX), SettingValue, DataType (`int`/`decimal`/`bool`/`string`/`time`), Category, Description, DefaultValue, Min/Max, IsEmployeeVisible. Global row = definition. **Write only via `usp_AppSettings_Set`.** |
| AppSettingsVersion | single row `Version BIGINT` (seed 1) |
| AppSettingsHistory | old/new value, version, who, reason |
| AppSyncAudit | per upload call: endpoint, device clock vs server (ClockSkewSeconds), counts, HTTP status, error |
| AppActivityTimeline | one row per business event; idempotent on (ReferenceType, ReferenceID, ActivityType) |
| AppNotification | per-employee notifications (`NotificationDto`) |
| AppAlert | all operational alerts (AlertType 1–18, Severity, Status), DedupKey, OccurrenceCount, First/LastSeenUtc, ack/resolve |
| AppApprovalHistory | reviewer decisions for any owner |
| AppAuditLog | hash-chained audit (PrevHash/RowHash `BINARY(32)`), append-only |
| AppAppRelease | APK releases (`AppReleaseDto`): Platform+VersionCode (UX), MinSupportedVersionCode, Mandatory, notes EN/HI, size, Sha256, DownloadPath, IsPublished |
| AppEmailOutbox | outgoing e-mail queue (Status 0 Pending, 1 Sending, 2 Sent, 3 Failed-retry, 4 Abandoned) |
| AppRetentionRun | log of every archival/purge run (Running/Succeeded/Failed/Refused) |

### Archive (0013)
`archive.AppEmployeeGPSLogArchive` — same columns as the GPS log + ArchivedUtc; PK GPSLogRowID; no triggers/FKs/CHECKs
(required by `DELETE … OUTPUT INTO`). Schema `archive` lives in the same database (simpler permissions & transactions); it can be
put on its own filegroup (`CREATE TABLE … ON [ARCHIVE]` in a later migration, or `CREATE CLUSTERED INDEX … WITH (DROP_EXISTING = ON) ON [ARCHIVE]`)
or moved to a separate `OrientFieldForceArchive` database later (then archive procs need a synonym).
Evidence "archive" = metadata kept in `AppEvidence` with `RetentionStatus = 2` after the file is deleted.

### Views & functions
| Object | Purpose |
|---|---|
| vw_AppAttendanceEvidence / vw_AppVisitEvidence / vw_AppFuelEvidence | per-module evidence (spec names) joined to the owner |
| vw_AppAttendanceVerification | verification results of attendance |
| vw_AppTrackingSession | spec `AppTrackingSession` = AppDutySession (`TrackingSessionID` = DutySessionID) |
| vw_AppTrackingAlert | spec `AppTrackingAlert` = AppAlert types 1,2,3,4,13,15 |
| vw_AppLiveLocation | active employees + last location + active duty + AgeSeconds (live map) |
| vw_AppDeviceSyncHealth | per device: diagnostics + `HasSyncProblem` |
| ufn_AppSettings_GetEffective(key, empId) / _GetInt / _GetDecimal | Employee → Department → Global precedence (same as SqlSettingsProvider) |
| ufn_Sha256_Long(nvarchar(max)) / ufn_AppAuditLog_ComputeHash(...) | 2014-safe hashing (see §6) |

## 4. Index rationale (real queries)

| Query | Index |
|---|---|
| Login by code | `UX_AppEmployee_EmployeeCode` INCLUDE (FullName, DepartmentID, IsActive, PreferredLanguage) |
| Device lookup / per-employee devices / pending approvals | PK DeviceID; `IX_AppDeviceRegistration_EmployeeID_Status`; filtered `…_Status_PendingApproval` (Status = 0); `…_HardwareId` |
| Refresh by token hash; family revoke; active tokens; purge | `UX_AppRefreshToken_TokenHash`; `IX_…_FamilyID`; filtered `IX_…_EmployeeID_Active` (RevokedUtc IS NULL); `IX_…_ExpiresUtc` |
| Attendance by employee + local date (duplicate rule, daily report) | `IX_AppAttendance_EmployeeID_AttendanceDateLocal` (EmployeeID, AttendanceDateLocal, AttendanceType) covering; `IX_AppAttendance_AttendanceDateLocal` for dashboard |
| Verification work queues | filtered `IX_<table>_VerificationQueue` WHERE VerificationStatus IN (0,1,3) on attendance/visit/fuel |
| Active duty session per employee | filtered `IX_AppDutySession_EmployeeID_Active` WHERE Status = 1 (not unique: `AllowConcurrentDutySessions`) |
| GPS idempotency | `UX_AppEmployeeGPSLog_GPSEventID` |
| GPS route / gaps | `IX_AppEmployeeGPSLog_EmployeeID_DeviceCaptureTimeUtc` INCLUDE (GPSEventID, EventType, Latitude, Longitude, AccuracyMeters, Speed, Heading, BatteryLevel, ChargingStatus, MockLocationSignal, DutySessionID) — no key lookups |
| Last location / live map | PK of AppEmployeeLastLocation (1 row per employee) |
| Visits by employee/date/status; open visits | `IX_AppVisitMaster_EmployeeID_VisitDateLocal_Status`; filtered `IX_AppVisitMaster_Open` (Status = 2) |
| Assignments by employee/planned date/status | `IX_AppVisitAssignment_AssignedEmployeeID_PlannedDateLocal_Status`; `…_PlannedDateLocal_Status`; `…_AssignedByEmployeeID_PlannedDateLocal` |
| Fuel by vehicle & time (odometer rollback, refill frequency, efficiency) | `IX_AppFuelTransaction_VehicleID_DeviceCaptureTimeUtc`; `…_VehicleNumberNormalized_DeviceCaptureTimeUtc` (unregistered vehicles) |
| Duplicate bill | filtered `IX_AppFuelTransaction_BillNumberNormalized` |
| Duplicate / reused images | `IX_AppEvidence_DeclaredSha256` and filtered `IX_AppEvidence_PerceptualHash` (INCLUDE OwnerType, OwnerID, EmployeeID, Kind) |
| Evidence of an owner; missing uploads | `IX_AppEvidence_OwnerType_OwnerID`; filtered `IX_AppEvidence_Missing` (ReceivedUtc IS NULL) |
| Open alert dedup | **filtered unique** `UX_AppAlert_DedupKey_Open` (DedupKey) WHERE Status IN (1,2) |
| Timeline | `IX_AppActivityTimeline_EmployeeID_ActivityDateLocal_OccurredUtc` covering; filtered UX on reference |
| Audit by entity / time / actor | `IX_AppAuditLog_EntityType_EntityID_OccurredUtc`, `…_OccurredUtc`, `…_ActorEmployeeID_OccurredUtc` |

Hot GUID tables are clustered on an ever-increasing `RowNo`/identity → no page splits from random GUIDs.
The GPS table carries only 2 nonclustered indexes to keep ingestion cheap.

## 5. Stored procedure contract

All procedures: `SET NOCOUNT ON; SET XACT_ABORT ON;` TRY/CATCH + `THROW`; they start their own transaction only when the
caller has none (so the API may wrap several calls in one transaction). Errors are raised with numbers ≥ 50000
(per area: 501xx common, 502xx audit, 503xx security, 504xx tracking, 505xx reports, 506xx retention).

| Procedure | Parameters | Result |
|---|---|---|
| usp_AppAuditLog_Insert | @ActorEmployeeId INT=NULL, @ActorType VARCHAR(20)='Employee', @Action VARCHAR(100), @EntityType VARCHAR(100), @EntityId NVARCHAR(100)=NULL, @OldValues NVARCHAR(MAX)=NULL, @NewValues NVARCHAR(MAX)=NULL, @IpAddress VARCHAR(45)=NULL, @CorrelationId VARCHAR(100)=NULL | AuditID, RowHash |
| usp_AppAuditLog_VerifyChain | @FromAuditID BIGINT=NULL, @ToAuditID BIGINT=NULL | 1 row: IsValid, RowsChecked, FirstBrokenAuditID, Problem (`PrevHashMismatch`/`RowHashMismatch`), FromAuditID, ToAuditID, HeadRowHash |
| usp_AppAuditLog_GetHead | — | AuditID, OccurredUtc, RowHashHex (for external anchoring) |
| usp_AppEmployeeGPSLog_InsertBatch | @EmployeeID INT, @DeviceID UNIQUEIDENTIFIER, @BatchID UNIQUEIDENTIFIER, @DeviceClockUtc DATETIME2(3)=NULL, @Points dbo.GpsPointTableType READONLY | RS1: BatchID, Received, Inserted, Duplicates, Rejected, ServerReceivedUtc, ClockSkewSeconds · RS2: GPSEventID (accepted = stored for this employee) · RS3: GPSEventID, Reason (rejected) |
| usp_AppAlert_Raise | @AlertType SMALLINT, @Severity TINYINT, @DedupKey NVARCHAR(200), @Title NVARCHAR(200), @Message NVARCHAR(2000)=NULL, @EmployeeID INT=NULL, @DeviceID UNIQUEIDENTIFIER=NULL, @DepartmentID INT=NULL, @ReferenceType TINYINT=NULL, @ReferenceID UNIQUEIDENTIFIER=NULL, @Latitude DECIMAL(9,6)=NULL, @Longitude DECIMAL(9,6)=NULL, @Details NVARCHAR(4000)=NULL, @OccurredUtc DATETIME2(3)=NULL | AlertID, IsNew, OccurrenceCount, Status |
| usp_AppActivityTimeline_Add | @EmployeeID INT, @ActivityType SMALLINT, @OccurredUtc DATETIME2(3), @ActivityDateLocal DATE, @Summary NVARCHAR(500), @DeviceID=NULL, @Latitude=NULL, @Longitude=NULL, @ReferenceType TINYINT=NULL, @ReferenceID UNIQUEIDENTIFIER=NULL, @VerificationStatus TINYINT=NULL, @EvidenceCount INT=NULL | ActivityID, IsNew |
| usp_AppSettings_Set | @SettingKey VARCHAR(100), @ScopeType VARCHAR(20)='Global', @ScopeID INT=NULL, @SettingValue NVARCHAR(1000) (NULL = remove override), @ChangedBy INT=NULL, @Reason NVARCHAR(500)=NULL | SettingsVersion, Changed, StoredValue |
| usp_AppLoginAudit_Insert | @EmployeeCodeEntered NVARCHAR(30), @Channel VARCHAR(10) (`mobile`/`portal`/`offline`), @Result TINYINT, @EmployeeID=NULL, @DeviceID=NULL, @IpAddress=NULL, @UserAgent NVARCHAR(400)=NULL, @AppVersion NVARCHAR(30)=NULL, @Details NVARCHAR(500)=NULL | — |
| usp_AppEmployee_RecordFailedLogin | @EmployeeID INT, @Channel VARCHAR(10)='mobile', @DeviceID=NULL, @IpAddress=NULL, @UserAgent=NULL, @AppVersion=NULL | FailedCount, IsLockedOut, LockoutEndUtc, MaxFailedLogins, RemainingAttempts |
| usp_AppEmployee_RecordSuccessfulLogin | same + @Result TINYINT=0 (0/7/8 logged) | MustChangePassword, PasswordExpiresUtc, SecurityStamp, LastLoginUtc |
| usp_AppRefreshToken_Issue | @EmployeeID INT, @TokenHash CHAR(64), @ExpiresUtc DATETIME2(3), @DeviceID=NULL, @FamilyID=NULL, @SessionID=NULL, @Client VARCHAR(10)='mobile', @IpAddress=NULL | RefreshTokenID, FamilyID, SessionID, ExpiresUtc |
| usp_AppRefreshToken_Rotate | @OldHash CHAR(64), @NewHash CHAR(64), @NewExpiresUtc DATETIME2(3), @DeviceID=NULL, @IpAddress=NULL | Status (0 Rotated, 1 NotFound, 2 Expired, 3 ReuseDetected → family revoked, 4 DeviceMismatch → family revoked, 5 EmployeeInactive → revoked, 6 DeviceNotAllowed → revoked), StatusName, EmployeeID, DeviceID, FamilyID, SessionID, NewRefreshTokenID, NewExpiresUtc |
| usp_AppRefreshToken_Revoke | @TokenHash CHAR(64), @Reason VARCHAR(30)='Logout', @RevokeFamily BIT=1 | RowsRevoked |
| usp_AppRefreshToken_RevokeAll | @EmployeeID INT, @DeviceID=NULL, @Reason VARCHAR(30)='AdminRevoked' | RowsRevoked |
| usp_Report_DailyAttendance | @DateLocal DATE, @DepartmentID INT=NULL | one row per employee, AttendanceStatus Present/CheckedInOnly/CheckOutOnly/Absent |
| usp_Report_MissingAttendance | @DateLocal DATE, @DepartmentID INT=NULL | employees without check-in + HasPendingDeviceData |
| usp_Report_FuelByVehicle | @FromLocal DATE, @ToLocal DATE, @VehicleID INT=NULL, @DepartmentID INT=NULL | per vehicle totals, odometer distance, efficiency, flags |
| usp_Report_VisitSummary | @FromLocal DATE, @ToLocal DATE, @EmployeeID INT=NULL, @DepartmentID INT=NULL | per employee planned vs actual |
| usp_Report_GpsGaps | @EmployeeID INT, @FromUtc DATETIME2(3), @ToUtc DATETIME2(3), @GapSeconds INT=NULL (default interval × GpsGapFactor) | FromUtc, ToUtc, GapSeconds, GapMinutes, from/to coords, DiagnosticEventType, Reason, ThresholdSeconds |
| usp_Report_SyncHealth | @OnlyProblems BIT=0, @DepartmentID INT=NULL | per device health + ApiErrors24h |
| usp_Dashboard_Kpis | @DateLocal DATE, @DepartmentID INT=NULL | 1 row: ActiveEmployees, FieldEmployees, EmployeesOnDuty, AttendancePresentToday, AttendanceMissingToday, GpsFreshCount, GpsStaleCount, GpsNoFixCount, VisitsCompletedToday, VisitsInProgressToday, VisitsPendingToday, VisitsMissedToday, FuelTransactionsToday, FuelCostToday, FuelQuantityToday, PendingVerification, FlaggedForReview, SuspiciousEntriesToday, OpenAlerts, HighOrCriticalOpenAlerts, DevicesWithSyncProblems, DevicesPendingApproval, EvidenceMissingOver1h |
| usp_Retention_ArchiveGps | @CutoffUtc=NULL (now − GPSDataRetentionDays; newer refused), @BatchSize INT=5000, @MaxBatches INT=NULL | RetentionRunID, RowsMoved, Batches, CutoffUtc |
| usp_Retention_PurgeGpsArchive | @CutoffUtc=NULL (now − RouteHistoryRetentionDays; newer refused), @BatchSize=10000, @MaxBatches=NULL | RetentionRunID, RowsDeleted, Batches, CutoffUtc |
| usp_Retention_MarkEvidenceForDeletion | @CutoffUtc=NULL (now − PhotoRetentionDays; newer than 365 d refused), @MaxRows=1000 | RS1 EvidenceID, StoragePath, OwnerType, OwnerID, Kind, CapturedUtc · RS2 RetentionRunID, RowsMarked |
| usp_Retention_ConfirmEvidenceDeleted | @EvidenceID UNIQUEIDENTIFIER | RowsAffected |
| usp_Retention_PurgeExpiredTokens | @OlderThanDays INT=30, @BatchSize=5000 | RetentionRunID, RowsDeleted |
| usp_Retention_PurgeOperationalLogs | @CutoffUtc=NULL (now − 180 d; newer than 90 d refused), @BatchSize=10000 | RetentionRunID, RowsDeleted |

GPS TVP `dbo.GpsPointTableType`: GPSEventID UNIQUEIDENTIFIER, DutySessionID UNIQUEIDENTIFIER NULL, EventType TINYINT,
Latitude/Longitude/AccuracyMeters/SpeedMps/HeadingDegrees/AltitudeMeters FLOAT NULL, DeviceCaptureTimeUtc DATETIME2(3),
FixTimeUtc DATETIME2(3) NULL, BatteryPercent SMALLINT NULL, IsCharging BIT NULL, Provider VARCHAR(20) NULL,
MockLocationSignal BIT, TrackingSettingsVersion BIGINT (column order matters when the API builds the `DataTable`).

Dapper hint: `QueryMultiple("dbo.usp_AppEmployeeGPSLog_InsertBatch", new { EmployeeID, DeviceID, BatchID, DeviceClockUtc, Points = table.AsTableValuedParameter("dbo.GpsPointTableType") }, commandType: StoredProcedure)`.

## 6. Key behaviours

* **Audit hash chain**: `RowHash = SHA256(PrevHash ‖ SHA256(fields) ‖ H(OldValues) ‖ H(NewValues))`, `H` = chunked SHA-256
  (`h0 = SHA256(DATALENGTH)`, `h = SHA256(h ‖ chunk)`, 3984-char chunks), NULL ≠ empty. Writers are serialised with
  `sp_getapplock` (transaction owner). `TR_AppAuditLog_BlockModify` (INSTEAD OF UPDATE, DELETE) + DENY to all roles.
  Tail truncation cannot be detected by a chain alone → anchor `usp_AppAuditLog_GetHead` daily (e-mail/log outside the DB).
* **GPS ingestion**: dedupe inside batch (ROW_NUMBER), validation (range, half coordinates, event type, location without
  coordinates, id owned by another employee) outside the transaction; short transaction: batch row (idempotent on BatchID,
  RepeatCount), `INSERT … WHERE NOT EXISTS (UPDLOCK, HOLDLOCK)`, last location only if the newest inserted Location point
  (not > 5 min in the future) is newer than the stored one, duty-session counters. Result returns all ids now stored.
* **Settings**: validation by DataType + Min/Max, bool normalisation, NULL removes an override, history + version bump in the same transaction; unchanged value = no version bump.
* **Lockout**: MaxFailedLogins/LockoutMinutes are read as *effective* settings for the employee; expired lockout restarts the counter.
* **Token rotation**: old token row locked (`UPDLOCK, HOLDLOCK`), reuse of a revoked/replaced token revokes the whole family and is committed (the caller must answer 401 `TOKEN_REUSE_DETECTED`).

## 7. GPS volume and archival

ARCHITECTURE §9: 100 employees ≈ 3.7 M rows/yr (≈ 0.8 GB), 1,000 employees ≈ 37 M rows/yr (≈ 8 GB) at 5-min interval;
×5 at 1-min. Measures:
* append-only identity clustered key; 2 narrow nonclustered indexes; live map reads only `AppEmployeeLastLocation`;
* ingestion in short TVP transactions; `READ_COMMITTED_SNAPSHOT ON` (set by `--create-db`) so dashboards never block ingestion;
* table partitioning is Enterprise-only on 2014 Standard → **batched archive**: nightly SQL Agent job (worker login)
  `EXEC dbo.usp_Retention_ArchiveGps @BatchSize = 5000;` (moves rows older than `GPSDataRetentionDays`, default 180 d, via
  `DELETE TOP … OUTPUT INTO archive…`, one short transaction per batch; `@MaxBatches` limits a run to a time window), then
  `EXEC dbo.usp_Retention_PurgeGpsArchive;` (older than `RouteHistoryRetentionDays`, default 365 d);
* evidence files: `usp_Retention_MarkEvidenceForDeletion` → worker deletes the files → `usp_Retention_ConfirmEvidenceDeleted`;
  only closed (Verified/Rejected), alert-free transactions older than `TransactionRetentionDays` (≥ 365) qualify;
  transaction rows themselves are never purged by the system;
* `usp_Retention_PurgeExpiredTokens` and `usp_Retention_PurgeOperationalLogs` weekly. Every run → `AppRetentionRun`.

## 8. Backup & restore (FULL recovery model)

| What | Schedule | Command (SQL Agent, 2014 syntax) |
|---|---|---|
| Recovery model | once | `ALTER DATABASE OrientFieldForce SET RECOVERY FULL;` (then take a FULL backup to start the log chain) |
| FULL | weekly (Sun 01:00) | `BACKUP DATABASE OrientFieldForce TO DISK = N'E:\Backup\OrientFieldForce_FULL_yyyymmdd.bak' WITH CHECKSUM, INIT;` |
| DIFF | daily (Mon–Sat 01:00) | `BACKUP DATABASE OrientFieldForce TO DISK = N'…_DIFF_yyyymmdd.bak' WITH DIFFERENTIAL, CHECKSUM, INIT;` |
| LOG | every 15 min | `BACKUP LOG OrientFieldForce TO DISK = N'…_LOG_yyyymmdd_hhmm.trn' WITH CHECKSUM, INIT;` |
| Copy off-server | after each backup | robocopy to a second machine / NAS; keep 5 weeks of FULL+DIFF+LOG |
| Evidence store | daily | file-level backup of the NTFS evidence folder (DB holds only paths + SHA-256) |

`BACKUP … WITH COMPRESSION` is available in 2014 Standard and recommended. Encryption at rest (TDE) is Enterprise-only on 2014 → protect backup files with NTFS ACLs / BitLocker.

**RPO** ≤ 15 minutes (log interval; phones also keep unsynced data in their outbox, so field data is re-sent).
**RTO** ≈ 1–2 hours for ≤ 50 GB (restore FULL + latest DIFF + logs). Restore drill (quarterly, on a test server):
1. `RESTORE DATABASE OrientFieldForce_Drill FROM DISK='…FULL.bak' WITH MOVE …, NORECOVERY;`
2. `RESTORE DATABASE OrientFieldForce_Drill FROM DISK='…DIFF.bak' WITH NORECOVERY;`
3. `RESTORE LOG OrientFieldForce_Drill FROM DISK='…trn' WITH NORECOVERY;` for each log in order (optionally `STOPAT`).
4. `RESTORE DATABASE OrientFieldForce_Drill WITH RECOVERY;`
5. `DBCC CHECKDB (OrientFieldForce_Drill) WITH NO_INFOMSGS;` then `EXEC dbo.usp_AppAuditLog_VerifyChain;` (must be IsValid = 1 and HeadRowHash = last anchored head).
6. Run `Orient.Database migrate --dry-run` against it (must report nothing to apply), record timings, drop the drill DB.

## 9. Index maintenance & integrity
`Scripts/manual/IndexMaintenance.sql` (weekly after the FULL backup): REORGANIZE 10–30 %, offline REBUILD > 30 % (Standard
edition has no ONLINE rebuild — run off-hours), `UPDATE STATISTICS` on the GPS table + `sp_updatestats`, `DBCC CHECKDB`.
Alternatively Ola Hallengren's `IndexOptimize`/`DatabaseIntegrityCheck`/`DatabaseBackup` (parameters in the script header).

## 10. Monitoring queries

```sql
-- GPS ingestion last hour (uses the small batch table, not the big GPS log)
SELECT COUNT(*) AS Batches1h, SUM(PointsInserted) AS Inserted, SUM(PointsDuplicate) AS Duplicates, MAX(ABS(ClockSkewSeconds)) AS MaxSkew FROM dbo.AppGPSUploadBatch WHERE ReceivedUtc > DATEADD(HOUR,-1,SYSUTCDATETIME());
-- Devices with sync problems / evidence not uploaded
EXEC dbo.usp_Report_SyncHealth @OnlyProblems = 1;
SELECT COUNT(*) FROM dbo.AppEvidence WHERE ReceivedUtc IS NULL AND DeclaredUtc < DATEADD(HOUR,-1,SYSUTCDATETIME());
-- Verification backlog
SELECT 'Attendance', VerificationStatus, COUNT(*) FROM dbo.AppAttendance WHERE VerificationStatus IN (0,1,3) GROUP BY VerificationStatus
UNION ALL SELECT 'Visit', VerificationStatus, COUNT(*) FROM dbo.AppVisitMaster WHERE VerificationStatus IN (0,1,3) GROUP BY VerificationStatus
UNION ALL SELECT 'Fuel', VerificationStatus, COUNT(*) FROM dbo.AppFuelTransaction WHERE VerificationStatus IN (0,1,3) GROUP BY VerificationStatus;
-- Retention job health
SELECT TOP (20) * FROM dbo.AppRetentionRun ORDER BY RetentionRunID DESC;
-- Audit chain (weekly; full scan)
EXEC dbo.usp_AppAuditLog_VerifyChain;
-- Table sizes
SELECT t.name, SUM(p.rows) AS Rows, SUM(a.total_pages) * 8 / 1024 AS MB FROM sys.tables t JOIN sys.partitions p ON p.object_id = t.object_id AND p.index_id IN (0,1) JOIN sys.allocation_units a ON a.container_id = p.partition_id GROUP BY t.name ORDER BY MB DESC;
-- Blocking / long-running requests
SELECT r.session_id, r.blocking_session_id, r.wait_type, r.wait_time, r.total_elapsed_time, t.text FROM sys.dm_exec_requests r CROSS APPLY sys.dm_exec_sql_text(r.sql_handle) t WHERE r.session_id <> @@SPID AND r.database_id = DB_ID();
-- Security: lockouts and token reuse last 24 h
SELECT EventType, COUNT(*) FROM dbo.AppSecurityEvent WHERE OccurredUtc > DATEADD(DAY,-1,SYSUTCDATETIME()) GROUP BY EventType;
```

## 11. Enterprise modules (0019–0026, design: `docs/ENTERPRISE_MODULES_DESIGN.md`)

Modules (functions/procs/triggers) in 0019–0024 are created once with the table script; a later change to any of
them needs a **new numbered migration** (drop + create), exactly like other table scripts.

### Tables
| Area | Table | Key / notes |
|---|---|---|
| Access | AppPermission (+DisplayName, Module, ActionName CK, IsSensitive, IsMobileFeature, SortOrder) | metadata = `Orient.Domain.PermissionRegistry.All` |
| Access | AppUnit; AppEmployee.UnitID (FK, filtered IX) | UnitCode UX |
| Access | AppUserDataScope | PK EmployeeID; DataScope NULL = role scope |
| Access | AppUserScopeAssignment | PK (EmployeeID, ScopeType 'D'/'U', ScopeID) — ScopeID polymorphic, no FK |
| Access | AppUserPermissionOverride | PK (EmployeeID, PermissionID); Effect 'G'/'D'; Reason NOT NULL; ExpiresUtc |
| Access | AppUserCredential.AccessVersion | INT NOT NULL DEFAULT 1 |
| Access | AppDevicePermissionSnapshot | PK (EmployeeID, DeviceID); PermissionsHash lower-hex CK |
| Audit | AppAuditEvent | IDENTITY PK, EventUUID UX, PrevHash/RowHash; IX (ServerReceivedTimeUtc), (EmployeeID, ServerReceivedTimeUtc), (ModuleName, ActionName, ServerReceivedTimeUtc) |
| Audit | AppAuditEventHead | single row: LastAuditEventID, LastRowHash (chain lock + tail-truncation detection) |
| Audit | archive.AppAuditEventArchive, AppAuditArchiveCheckpoint | archive (UPDATE/DELETE blocked); one checkpoint per archived range (FirstPrevHash, LastRowHash) |
| Device | AppConnectivityEvent / AppGPSIntegrityEvent / AppDeviceSecurityEvent | client EventID PK NONCLUSTERED + RowNo clustered; CK on EventType lists; GPS: Cause (enum member name), RiskLevel 1..5, Source D/S |
| Device | archive.App*EventArchive (3) | DELETE … OUTPUT INTO targets |
| Alerts | AppAlert CK_AppAlert_AlertType widened to 1..30; AppAlertResolution | append-only (trigger) |
| Leave | AppLeaveTypeMaster, AppLeavePurposeMaster, AppLeaveEligibility, AppLeavePolicy, AppHolidayCalendar | codes UX; holiday UX (date, dept, unit) |
| Leave | AppLeaveRequest | client GUID + RowNo; CK kind/status 2..6/dates/short-leave times/levels; ROWVERSION |
| Leave | AppLeaveApproval | DecisionIntentID UX (idempotent); filtered UX one final decision per (request, level); remarks required for 2–5 |
| Leave | AppLeaveApprovalHierarchy | employee / department / organisation default per level (filtered UX each) |
| Leave | AppLeaveBalance, AppLeaveBalanceLedger | ledger filtered UX (LeaveRequestID, EntryType, PeriodYear) ⇒ no double deduction; sign CK |
| Leave | AppLeaveAttachment, AppLeaveAudit | attachment: relative path, SHA-256 CK, Restricted; audit append-only (trigger) |
| Salary | AppEmployee.CardNumber (filtered UX), DateOfBirthLocal | written by portal only (column DENY to API/worker) |
| Salary | AppSalarySlip | UX (EmployeeID, SalaryYear, SalaryMonth); FileStatus 1..3 |
| Salary | AppSalarySlipFileVersion | FileReference relative path CK (no `:`, `..`, leading slash); filtered UX one current version |
| Salary | AppSalarySlipImportBatch / ImportItem / VerificationAudit / AccessGrant / AccessAudit | grant: TokenHash UX; verification audit never stores submitted values |
| Broadcast | AppBroadcastCategory, AppBroadcastMaster (client GUID + RowNo), AppBroadcastRecipient PK (BroadcastID, EmployeeID), AppBroadcastGroup(+Member), AppBroadcastDelivery, AppBroadcastReadReceipt, AppBroadcastAcknowledgment (AckID UX) | delivery/read/ack FK → recipient; filtered UX one DeliveredToApp per recipient |
| Device | AppDeviceRegistration.PushToken widened to NVARCHAR(512), + PushTokenUpdatedUtc | |

### Functions and procedures (C# contract)
| Object | Parameters | Result |
|---|---|---|
| fn_AppUserEffectiveDataScope (inline TVF) | @EmployeeID INT | 0/1 row: EmployeeID, DepartmentID, UnitID, DataScope (`all`/`dept`/`team`/`self`), ScopeSource (`User`/`Role`/`Default`) — no row for unknown/inactive |
| fn_AppAccessibleEmployees (inline TVF) | @ViewerEmployeeID INT | EmployeeID (distinct). all → everyone; dept → own dept ∪ assigned depts ∪ assigned units ∪ self; team → whole hierarchy below ∪ assigned depts/units ∪ self; self → self; inactive viewer → empty. Hierarchy depth ≤ 100 (MAXRECURSION cannot be set inside a function; the depth guard also stops manager cycles) |
| fn_AppEffectivePermissions (inline TVF) | @EmployeeID INT | PermissionID, PermissionCode = (active-role grants ∪ unexpired G) − unexpired D; empty for inactive employees |
| usp_AppAccess_GetEffective | @EmployeeID INT | RS1: PermissionID, PermissionCode (ordered) · RS2 (1 row): EmployeeID, IsActive BIT, DataScope, ScopeSource, AccessVersion (NULL = no credential) |
| usp_AppAccess_Touch | @EmployeeID INT = NULL, @RoleID INT = NULL (one required, else 50141) | RowsAffected — increments AccessVersion; joins a caller transaction |
| usp_AppAuditEvent_Insert | @EventUUID UNIQUEIDENTIFIER=NULL (NULL ⇒ NEWID), @EmployeeID INT=NULL, @EmployeeCode NVARCHAR(30)=NULL, @DeviceID=NULL, @SessionID=NULL, @ModuleName VARCHAR(30), @ActionName VARCHAR(60), @EntityType VARCHAR(50)=NULL, @EntityID NVARCHAR(100)=NULL, @EventCategory VARCHAR(20)='Business', @EventSeverity TINYINT=1, @EventResult VARCHAR(10)='Success', @OldValueJson/@NewValueJson NVARCHAR(MAX)=NULL, @DeviceEventTimeUtc DATETIME2(3)=NULL, @IPAddress VARCHAR(45)=NULL, @ApplicationVersion VARCHAR(30)=NULL, @OperatingSystemVersion VARCHAR(50)=NULL, @OfflineEventFlag BIT=0, @GpsLatitude DECIMAL(9,6)=NULL, @GpsLongitude DECIMAL(9,6)=NULL, @GpsAccuracy DECIMAL(9,2)=NULL, @AdditionalMetadata NVARCHAR(MAX)=NULL, @CorrelationID VARCHAR(100)=NULL | AuditEventID BIGINT, EventUUID, Duplicate BIT, RowHash BINARY(32), ServerReceivedTimeUtc. Errors 50220–50225 |
| usp_AppAuditEvent_Verify | @FromID BIGINT=NULL, @ToID BIGINT=NULL | IsValid, RowsChecked, FirstBrokenAuditEventID, Problem (`PrevHashMismatch`/`RowHashMismatch`/`HeadMismatch`), FromAuditEventID, ToAuditEventID, HeadAuditEventID, HeadRowHash, HeadMatches |
| usp_AppAuditEvent_GetHead | — | AuditEventID, UpdatedUtc, RowHashHex, RowsWritten |
| usp_Report_SalarySlipMissing | @SalaryYear SMALLINT, @SalaryMonth TINYINT, @DepartmentID INT=NULL | EmployeeID, EmployeeCode, FullName, DepartmentID, DepartmentName, SlipStatus (NULL none / 2 / 3) — no card number |
| usp_Retention_ArchiveAuditEvents | @CutoffUtc=NULL (now − AuditRetentionDays, ≥ 365; newer refused 50620), @BatchSize=5000, @MaxBatches=NULL | RetentionRunID, RowsMoved, Batches, CutoffUtc |
| usp_Retention_ArchiveDeviceEvents | same (50630) | RetentionRunID, RowsMoved, Batches, CutoffUtc |
| usp_Retention_PurgeBroadcasts | @CutoffUtc=NULL (now − BroadcastRetentionDays, ≥ 365; 50641), @MaxBroadcasts=500 | RS1 BroadcastID, AttachmentPath (files for the worker to delete) · RS2 RetentionRunID, BroadcastsDeleted, RowsDeleted, CutoffUtc |

Retention procedures refuse to run inside a transaction (50600) — this includes `INSERT … EXEC`.

### AppAuditEvent chain
`RowHash = SHA256(PrevHash ‖ SHA256(fields) ‖ H(OldValueJson) ‖ H(NewValueJson) ‖ H(AdditionalMetadata))`, `H` = `ufn_Sha256_Long`
(3984-char chunks). Writers lock the head row (`UPDLOCK, HOLDLOCK`); the duplicate check runs under that lock (live table and
archive). `TR_AppAuditEvent_BlockUpdate` (INSTEAD OF UPDATE) always throws 50230; `TR_AppAuditEvent_GuardDelete` (AFTER DELETE)
throws 50231 unless every deleted row already sits in `archive.AppAuditEventArchive` with the same RowHash **and** is older than
365 days — so only the retention procedure can remove rows. Retention archives only the contiguous ID prefix older than the cutoff and
writes a checkpoint per batch; Verify anchors the first live row on the archive/checkpoint.

### Seeds (0025)
Permission metadata is copied verbatim from `PermissionRegistry.All` (63 codes). Default grants (§1.1) are inserted **only for
codes created by that run** (an administrator's later removal is never undone by a re-apply); every role holding `mobile.use`
gets `Permissions.SelfService`. Result on a fresh DB: SuperAdmin 63, Admin 61 (no `role.manage`, no `app.release.manage` per 0018),
HRManager 22, Supervisor 16, FleetManager 11, Auditor 13, Employee 19. Settings §7 (47 keys) are inserted if missing, metadata
refreshed, settings version bumped when keys were added. Leave policies are neutral rows (no limits) — HR configures real limits.

### Follow-ups applied
* `usp_AppAlert_Raise` (0008, line 38) now accepts `@AlertType` 1..30 (was 1..18); smoke check 56 verifies it.
* `0027_SupervisorMobileAccess.sql`: the mobile login requires the effective `mobile.use`; Supervisor and HRManager
  receive `mobile.use` only (app gate, no self-service — field managers also hold the Employee role).

## 12. Security model
* Roles (0016): `orient_app_role` (API), `orient_portal_role` (portal), `orient_worker_role` (workers + retention),
  `orient_report_role` (SELECT without credential/token tables + report procs). All: DENY INSERT/UPDATE/DELETE on
  `AppAuditLog`, `AppSettings*`, GPS tables, `AppSchemaVersion`; retention procs denied to all but the worker;
  `usp_AppSettings_Set` portal only. Procedures work through ownership chaining (everything owned by `dbo`).
  Deviation from ARCHITECTURE "orient_report → db_datareader": the report role is stricter (no credential/token tables).
* Enterprise objects (0026, run-always after 0016): API/portal/worker get INSERT/UPDATE only where their endpoints write; everyone is denied
  INSERT/UPDATE/DELETE on AppAuditEvent / head / checkpoint and UPDATE/DELETE on all append-only tables (alert resolution, leave audit /
  approvals / ledger, salary verification + access audit, device events, read receipts, acks); new retention procs worker only;
  `DENY UPDATE (CardNumber, DateOfBirthLocal)` on AppEmployee for API/worker/report. Report role: DENY SELECT on salary verification audit,
  access grants, device permission snapshots and column-level DENY on AppEmployee.CardNumber/DateOfBirthLocal, AppSalarySlip.CardNumberRef,
  AppSalarySlipImportItem.FileName, AppSalarySlipFileVersion.FileReference. Consequence (verified): the report role can no longer use
  `SELECT *` / `COUNT(*)` on AppEmployee — reports must list columns (report procedures are unaffected: ownership chaining).
  The design calls the API role `orient_api_role`; the existing name `orient_app_role` is kept.
* Logins: `Scripts/manual/CreateLogins.sql` (placeholders `<<SET_STRONG_PASSWORD>>`, prefer Windows/gMSA logins).
* No secrets, no employees, no passwords in any migration. The first administrator is created with `bootstrap-admin`.
