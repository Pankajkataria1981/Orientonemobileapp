# Enterprise Modules — Binding Design (v1, 2026-11-18)

Extends the existing Orient Smart Field Force system (same solution, same database, same authentication) with:
access control (M1), leave (M2), salary slips (M3), broadcasts (M4), central audit + security monitoring (M5).
**This document is the contract between the database, API/Workers, mobile and portal work.** Names below are
binding; when something is unclear, choose the safer option and record it in "Decisions" at the end.

Non-negotiable rules: SQL Server 2014 only (compat 120: no JSON functions, STRING_AGG/SPLIT, temporal, DROP IF
EXISTS, CREATE OR ALTER); no secrets in code; never trust a client EmployeeID/SalarySlipID/CardNumber; deny unless
explicitly permitted; every API enforces permission + scope + ownership server-side; never discard offline records;
never claim a cause (e.g. "mobile data switched off", "fake GPS app") without evidence; no invented data.

---------------------------------------------------------------------------------------------------------------------
## 1. Permission registry (M1)

Existing lowercase dotted codes stay valid (they are used in JWTs, policies `perm:{code}`, portal checks). New codes
follow the same style. `AppPermission` gets extra columns (migration 0019): `DisplayName VARCHAR(64)` (the spec
name, e.g. `Attendance.Mark`), `Module NVARCHAR(50)`, `ActionName VARCHAR(20)` (View/Create/Edit/Submit/Approve/
Reject/Download/Export/Delete/Configure/Administer), `IsSensitive BIT`, `IsMobileFeature BIT`, `SortOrder INT`.

| Spec name | Code | New? | Mobile feature | Sensitive |
|---|---|---|---|---|
| (app access) | `mobile.use` | existing | gate for login | |
| Attendance.View | `attendance.view` | existing (others' attendance, scoped) | | |
| Attendance.Mark | `attendance.mark` | new | ✔ | |
| Attendance.History | `attendance.history` | new (own history) | ✔ | |
| Attendance.Approve | `attendance.verify` | existing | | |
| Attendance.Admin | `attendance.correct` | existing | | |
| Duty.Start | `duty.start` | new | ✔ | |
| Duty.End | `duty.end` | new | ✔ | |
| Duty.ViewHistory | `duty.history` | new | ✔ | |
| Tracking.OwnRoute | `tracking.own` | new | ✔ | |
| Tracking.ViewTeam | `tracking.view.live` + `tracking.view.history` | existing (scoped) | ✔ (manager) | ✔ |
| Tracking.ViewAll | `tracking.view.all` | new (ignores data scope for tracking only) | | ✔ |
| Tracking.Settings | `tracking.settings` | new | | |
| Visit.View | `visit.own` | new (own visits) | ✔ | |
| Visit.Create | `visit.create` | new | ✔ | |
| Visit.CheckIn | `visit.checkin` | new | ✔ | |
| Visit.CheckOut | `visit.checkout` | new | ✔ | |
| Visit.Plan | `visit.plan` | existing | | |
| Visit.Approve | `visit.approve` | existing | | |
| Visit.ViewTeam | `visit.view` | existing (scoped) | | |
| Visit.Admin | `visit.admin` | new (masters) | | |
| Fuel.View | `fuel.own` | new (own fuel history) | ✔ | |
| Fuel.Create | `fuel.create` | new | ✔ | |
| Fuel.Verify | `fuel.verify` | existing | | |
| Fuel.Approve | `fuel.approve` | new | | |
| Fuel.Admin | `fuel.admin` | new (stations etc.) | | |
| (fuel team view) | `fuel.view` | existing (scoped) | | |
| Leave.Apply | `leave.apply` | new | ✔ | |
| Leave.ViewOwn | `leave.own` | new | ✔ | |
| Leave.Withdraw | `leave.withdraw` | new | ✔ | |
| Leave.ApproveTeam | `leave.approve.team` | new | ✔ | |
| Leave.ViewTeam | `leave.view.team` | new | ✔ | |
| Leave.Admin | `leave.admin` | new (HR override, masters, balances, holidays) | | ✔ |
| SalarySlip.ViewOwn | `salaryslip.own` | new | ✔ | ✔ |
| SalarySlip.DownloadOwn | `salaryslip.download` | new | ✔ | ✔ |
| SalarySlip.Upload | `salaryslip.upload` | new | | ✔ |
| SalarySlip.Import | `salaryslip.import` | new | | ✔ |
| SalarySlip.Admin | `salaryslip.admin` | new (mapping, card numbers, access audit) | | ✔ |
| Broadcast.View | `broadcast.view` | new (inbox) | ✔ | |
| Broadcast.CreateTeam | `broadcast.create.team` | new | ✔ | |
| Broadcast.CreateDepartment | `broadcast.create.dept` | new | ✔ | |
| Broadcast.CreateAll | `broadcast.create.all` | new | ✔ | |
| Broadcast.Schedule | `broadcast.schedule` | new | ✔ | |
| Broadcast.ViewReports | `broadcast.reports` | new | ✔ | |
| Broadcast.Admin | `broadcast.admin` | new (categories, all broadcasts, delete) | | |
| Users.View | `employee.view` | existing | | |
| Users.Create | `employee.create` | new | | |
| Users.Edit | `employee.manage` | existing | | |
| Users.AssignPermissions | `access.manage` | new | | ✔ |
| Roles.Manage | `role.manage` | existing | | ✔ |
| Settings.Manage | `settings.manage` | existing | | ✔ |
| Audit.View | `audit.view` | existing | | ✔ |
| Security.ViewAlerts | `security.alerts` | new (Security dashboard) | | ✔ |

All other existing codes keep their meaning. `Orient.Domain.Permissions` gets constants for every new code and a
`PermissionRegistry` (code, display name, module, action, sensitive, mobile, sort) used to seed, to render the portal
matrix and to build the mobile menu.

### 1.1 Default role grants (migration 0019 — preserves today's behaviour)
- Every role that holds `mobile.use` today (seed: Employee, Supervisor, FleetManager, HRManager, Admin, SuperAdmin as
  applicable) gets the self-service set: `attendance.mark attendance.history duty.start duty.end duty.history
  tracking.own visit.own visit.create visit.checkin visit.checkout fuel.own fuel.create leave.apply leave.own
  leave.withdraw salaryslip.own salaryslip.download broadcast.view`.
- Supervisor: + `leave.approve.team leave.view.team broadcast.create.team broadcast.reports`.
- HRManager: + `leave.approve.team leave.view.team leave.admin salaryslip.upload salaryslip.import salaryslip.admin
  broadcast.create.dept broadcast.create.all broadcast.schedule broadcast.reports employee.create`.
- Admin: every new code except `role.manage` (unchanged) and `access.manage`… **Admin does get `access.manage`** but
  H-01 rules apply (cannot grant what it does not hold, cannot touch SuperAdmin).
- SuperAdmin: every code. Auditor: `audit.view security.alerts broadcast.reports`.
- FleetManager: + `fuel.approve fuel.admin`.

### 1.2 User overrides and precedence
`AppUserPermissionOverride(EmployeeID, PermissionID, Effect CHAR(1) 'G'|'D', ExpiresUtc NULL, Reason NVARCHAR(500)
NOT NULL, CreatedByEmployeeID, CreatedUtc)` PK (EmployeeID, PermissionID).

Effective permissions = (grants of the user's **active** roles ∪ unexpired 'G' overrides) − unexpired 'D' overrides.
**An explicit deny always wins** (also over SuperAdmin role grants). Nothing is granted by default. The portal must
refuse to deny `access.manage`/`role.manage` to the last remaining active SuperAdmin and to oneself.
The grantor may only grant codes it holds itself (H-01 subset rule; SuperAdmin exempt) and may only manage employees
in its scope.

### 1.3 Data scope (department / unit / reporting hierarchy)
- New `AppUnit(UnitID, UnitCode, UnitName, IsActive, …)`; `AppEmployee.UnitID INT NULL` FK.
- `AppUserDataScope(EmployeeID PK, DataScope VARCHAR(10) NULL /* overrides the role scope when set */, …)` and
  `AppUserScopeAssignment(EmployeeID, ScopeType CHAR(1) 'D'|'U', ScopeID INT, …)` PK (EmployeeID, ScopeType, ScopeID):
  extra departments/units the user may see.
- **Single source of truth:** inline TVF `dbo.fn_AppAccessibleEmployees(@ViewerEmployeeID INT)` returns
  `EmployeeID` of every employee the viewer may see:
  - scope `all` → everyone;
  - `dept` → own department ∪ assigned departments ∪ employees of assigned units ∪ self;
  - `team` → the full reporting hierarchy below the viewer (recursive CTE on ManagerEmployeeID) ∪ assigned
    departments/units ∪ self;
  - `self` → self.
  Effective scope = `AppUserDataScope.DataScope` if set, else the broadest scope of the active roles.
  API (`DataScopeRules`/`EmployeeDirectory.EnsureCanAccessAsync`) and portal (`DataScope`) both switch to this
  function (fixes review item I-06: "team" now means the whole hierarchy everywhere).
- `tracking.view.all` lets tracking endpoints/pages ignore the data scope (tracking only).

### 1.4 Access version, snapshot and enforcement
- `AppAccessVersion`: column `AppUserCredential.AccessVersion INT NOT NULL DEFAULT 1`. `dbo.usp_AppAccess_Touch
  @EmployeeID INT = NULL, @RoleID INT = NULL` increments it for that employee or every holder of the role. Called by
  every change of roles, role permissions, overrides, scope, department/unit/manager, IsActive.
- `AppDevicePermissionSnapshot(EmployeeID, DeviceID, AccessVersion, PermissionsHash CHAR(64), MenuJson NVARCHAR(MAX),
  DownloadedUtc)` PK (EmployeeID, DeviceID): what each phone last received (investigation aid).
- **Server enforcement uses current DB permissions, not token claims:** `IPermissionResolver` (Infrastructure)
  resolves effective permissions + scope per employee, cached ≤ 30 s (`PermissionCacheSeconds` config) and evicted
  in-process on change. API policies `perm:{code}` and all service checks go through it. Token claims remain only as
  a hint. Portal cookie revalidation already runs every 5 min; portal permission checks must also use the resolver.
- Every mobile ingestion/read endpoint gets an explicit permission (table §6). `mobile.use` stays the login gate.

### 1.5 Mobile menu
`GET api/v1/access/me` → `MyAccessResponse { AccessVersion, Permissions[], DataScope, Menu[] (MenuItemDto: Key,
TitleEn, TitleHi, Icon, Route, Order, Badge?), ValidUntilUtc (= now + OfflinePermissionValidityHours), ServerTimeUtc }`.
Menu keys (binding): `attendance`, `my_attendance`, `duty`, `my_route`, `new_visit`, `visits`, `fuel`,
`fuel_history`, `leave_apply`, `leave_mine`, `leave_approvals`, `salary_slips`, `inbox`, `broadcast_create`,
`broadcast_reports`, `team_tracking` (opens list of team members' live status), `pending_uploads`, `settings`
(the last two always shown). Heartbeat/sync responses carry `AccessVersion`; when it differs the app re-downloads.
The app stores the snapshot encrypted (existing SQLCipher DB); offline it uses it until ValidUntilUtc, after which
only Pending Uploads/Settings/Inbox (cached) remain.

---------------------------------------------------------------------------------------------------------------------
## 2. Central audit (M5)

`AppAuditEvent` (append-only, tamper-evident): `AuditEventID BIGINT IDENTITY PK, EventUUID UNIQUEIDENTIFIER NOT NULL
UNIQUE, EmployeeID INT NULL, EmployeeCode NVARCHAR(30) NULL, DeviceID UNIQUEIDENTIFIER NULL, SessionID
UNIQUEIDENTIFIER NULL, ModuleName VARCHAR(30) NOT NULL, ActionName VARCHAR(60) NOT NULL, EntityType VARCHAR(50)
NULL, EntityID NVARCHAR(100) NULL, EventCategory VARCHAR(20) NOT NULL /* Business|Security|Admin|Device|Access */,
EventSeverity TINYINT NOT NULL /* 1 Info 2 Warning 3 High 4 Critical */, EventResult VARCHAR(10) NOT NULL /* Success|
Failure|Denied */, OldValueJson NVARCHAR(MAX) NULL, NewValueJson NVARCHAR(MAX) NULL, DeviceEventTimeUtc DATETIME2(3)
NULL, ServerReceivedTimeUtc DATETIME2(3) NOT NULL DEFAULT SYSUTCDATETIME(), IPAddress VARCHAR(45) NULL,
ApplicationVersion VARCHAR(30) NULL, OperatingSystemVersion VARCHAR(50) NULL, OfflineEventFlag BIT NOT NULL DEFAULT 0,
GpsLatitude DECIMAL(9,6) NULL, GpsLongitude DECIMAL(9,6) NULL, GpsAccuracy DECIMAL(9,2) NULL, AdditionalMetadata
NVARCHAR(MAX) NULL, CorrelationID VARCHAR(100) NULL, PrevHash BINARY(32) NOT NULL, RowHash BINARY(32) NOT NULL)`.
- Inserted only through `dbo.usp_AppAuditEvent_Insert` (all columns as params; duplicates by EventUUID return the
  existing id with `Duplicate=1`; chain computed like `usp_AppAuditLog_Insert`, 3984-char chunks, lock on a head row
  `AppAuditEventHead`). `usp_AppAuditEvent_Verify @FromID, @ToID` recomputes the chain.
- Trigger blocks UPDATE/DELETE; `DENY UPDATE, DELETE` for app DB roles; retention moves rows to
  `archive.AppAuditEventArchive` only via the retention procedure under `AuditRetentionDays` (≥ 365, default 730),
  writing the chain head of the archived range to `AppAuditArchiveCheckpoint`.
- Index: (ServerReceivedTimeUtc), (EmployeeID, ServerReceivedTimeUtc), (ModuleName, ActionName, ServerReceivedTimeUtc).
- **Never stored:** passwords, tokens, PINs, biometric data, salary slip contents, medical document contents, DOB/DOJ/
  card number submitted for salary verification. `AuditRedactor` (Infrastructure) removes keys matching
  password|token|secret|pin|dob|dateofbirth|doj|card|otp from JSON before writing.
- `IAuditEventWriter` (Infrastructure) used by API, Workers and portal. Coverage:
  - API: `[AuditEvent(module, action, entityRouteKey?)]` action filter on every controller action that changes state
    or reads sensitive data — writes Success/Failure/Denied (403 ⇒ Denied) with EntityID; services add specific
    events (verified, flagged, fraud alert created…).
  - Portal: `PortalAudit.WriteAsync` additionally writes an AppAuditEvent (category Admin).
  - Mobile: device-side events (attendance initiated, selfie captured, saved locally, OCR corrected, offline unlock,
    GPS/connectivity events…) queued in the outbox and uploaded via `POST api/v1/security/audit-events` with
    `OfflineEventFlag`, device time and EventUUID (idempotent).
  - Existing AppAuditLog / AppLoginAudit / AppSecurityEvent stay; the dashboard reads all of them.

## 3. Device security, connectivity, GPS integrity (M5)

Tables (all with client `EventID UNIQUEIDENTIFIER` UNIQUE for idempotency, EmployeeID, DeviceID, DutySessionID NULL,
DeviceTimeUtc, ServerReceivedUtc, BatteryPercent NULL, AppVersion NULL):
- `AppConnectivityEvent(EventType VARCHAR(40) /* MobileDataLost, MobileDataRestored, WifiDisconnected, WifiConnected,
  InternetUnavailable, InternetRestored, ApiConnectionFailed, ServerUnreachable, SyncDelayed */, NetworkType
  VARCHAR(20), InternetAvailable BIT, SyncPendingCount INT NULL, Diagnostic NVARCHAR(500))`.
  **Display text for any loss event: "Connectivity interrupted — reason not confirmed".** Never "data switched off".
- `AppGPSIntegrityEvent(EventType VARCHAR(40) /* PermissionDenied, PermissionRevoked, LocationServiceOff, FixUnavailable,
  AccuracyLow, UpdateDelayed, BackgroundRestricted, LocationRestored, MockLocationFlag, ImpossibleSpeed,
  SuspiciousJump, RepeatedIdenticalFix, TimestampInconsistent, EvidenceDisagreement */, Cause VARCHAR(20) /*
  UserPermission, DeviceSetting, SignalLoss, BackgroundRestriction, Unknown */, Latitude/Longitude/Accuracy NULL
  (only if a real fix exists), RiskLevel TINYINT /* 1 Normal 2 Uncertain 3 Suspicious 4 HighRisk 5 RequiresManualReview
  */, ReasonCodes VARCHAR(200), Source CHAR(1) 'D' device-reported | 'S' server-derived)`.
- `AppDeviceSecurityEvent(EventType VARCHAR(40) /* RootIndicator, DebuggerAttached, AppTampered, IntegrityCheckFailed,
  IntegrityCheckPassed, DeveloperOptionsOn, ClockChanged, PermissionChanged */, Details NVARCHAR(1000), Severity)`.
- Server-side location integrity (`LocationIntegrityAnalyzer`, Application layer, pure + unit-tested): per GPS batch
  checks implied speed > `GPSJumpSpeedThresholdKmh` (default 180), jump distance with poor accuracy, ≥ N identical
  coordinates with non-zero accuracy, timestamps in the future/out of order, mock flag. Risk combines signals; a
  single mock flag ⇒ at most **Suspicious**, never conclusive. Results written as Source 'S' events; ≥ Suspicious
  raises an AppAlert (deduplicated).
- Play Integrity: **not implemented** (needs a Google Cloud project, Play Console linkage and server credentials).
  The app reports root/tamper *indicators* only; `DeviceIntegrityRequired` setting makes such indicators raise alerts.
- Alerts reuse `AppAlert` (no duplicate table): new AlertType values 19 ConnectivityGap, 20 GpsGapDuringDuty,
  21 LocationPermissionRevoked, 22 SuspiciousLocationJump, 23 SalarySlipAccessFailure, 24 PermissionEscalation,
  25 LeavePendingTooLong (CK widened to 1..30). New `AppAlertResolution` (append-only history of status changes:
  AlertID, FromStatus, ToStatus, ByEmployeeID, Remarks, ChangedUtc). **Documented mapping: spec "AppSecurityAlert" ≡
  AppAlert with security types; "AppSecurityAlertResolution" ≡ AppAlertResolution.** Each alert carries
  `Details` stating which of: "Server-observed communication gap" / "Device-reported permission change" /
  "Device-reported location failure" / "Suspected manipulation" it is.
- Workers `MonitoringService`: extend with ConnectivityGap (open duty, no request from the device for
  `ConnectivityGapAlertMinutes`, server-observed; existing DeviceOfflineTooLong may be reused/renamed — do not
  double-alert), GpsGapDuringDuty (`GPSGapAlertMinutes`), permission revoked, suspicious jump. Recipients: in-app
  notification to the employee's manager chain holding `security.alerts` or `tracking.view.live` when
  `TrackingAlertEnabled`; e-mail list `TrackingAlertRecipients`.

## 4. Leave (M2)

Masters: `AppLeaveTypeMaster` (entitlement categories: CL Casual, SL Sick, EL Earned, CO Compensatory, LWP Leave
without pay, SHL Short leave; `TracksBalance BIT`, `IsActive`), `AppLeavePurposeMaster` (Medical, Personal Work,
Marriage, Maternity, Other; `DefaultLeaveTypeID`, `RequiresEligibility BIT`, `AllowsAttachment BIT`,
`AttachmentRestricted BIT` (medical), `ShowMarriageFor BIT`, NameHindi, SortOrder), `AppLeaveEligibility(EmployeeID,
PurposeID, IsEligible, SetByEmployeeID, SetUtc, Remarks)` (HR-maintained; maternity shown only when eligible),
`AppLeavePolicy` (per LeaveTypeID: MaxDaysPerRequest, MinAdvanceDays, AllowBackdated, BackdatedMaxDays,
RequiresAttachmentAfterDays, AllowNegativeBalance), `AppHolidayCalendar(HolidayID, HolidayDate, Name, NameHindi,
DepartmentID NULL, UnitID NULL)`.
`AppLeaveRequest(LeaveRequestID UNIQUEIDENTIFIER PK NONCLUSTERED /* client-generated */, RowNo IDENTITY clustered,
EmployeeID, LeaveKind TINYINT 1 Short 2 FullDay, LeaveTypeID, PurposeID, MarriageFor TINYINT NULL 1 Self 2 Brother
3 Sister, FromDateLocal DATE, ToDateLocal DATE, FromTimeLocal TIME(0) NULL, ToTimeLocal TIME(0) NULL, DurationMinutes
INT NULL, DayCount DECIMAL(5,1) NULL, WorkingDayCount DECIMAL(5,1) NULL, Remarks NVARCHAR(1000), Status TINYINT
/* 2 PendingApproval 3 Approved 4 Rejected 5 Cancelled 6 ClarificationRequired */, CurrentLevel TINYINT,
RequiredLevels TINYINT, ApplicationDateLocal DATE, DeviceCreatedUtc, ServerReceivedUtc, DeviceID, ManagerAtSubmit
INT NULL, DepartmentAtSubmit INT NULL, DecidedUtc NULL, RowVer ROWVERSION)`.
`AppLeaveApproval(LeaveApprovalID IDENTITY, LeaveRequestID, Level, ApproverEmployeeID, Decision TINYINT 1 Approve
2 Reject 3 Clarify 4 HrOverrideApprove 5 HrOverrideReject, Remarks, DecisionIntentID UNIQUEIDENTIFIER UNIQUE /* client
id ⇒ idempotent */, DeviceDecisionUtc NULL, DecidedUtc, DeviceID NULL, IpAddress)`.
`AppLeaveApprovalHierarchy(ID, EmployeeID NULL, DepartmentID NULL, Level, ApproverEmployeeID)` explicit approvers;
otherwise level n = n-th manager up the ManagerEmployeeID chain. `LeaveApprovalLevels` setting (1–3).
`AppLeaveBalance(EmployeeID, LeaveTypeID, PeriodYear, OpeningDays, Source VARCHAR(10) 'HR'|'ERP', UpdatedUtc)` and
`AppLeaveBalanceLedger(EntryID, EmployeeID, LeaveTypeID, PeriodYear, Days DECIMAL(6,2), EntryType VARCHAR(20)
/* Opening, Debit, Reversal, Adjustment */, LeaveRequestID NULL, Reason, CreatedBy, CreatedUtc)` with filtered unique
index (LeaveRequestID, EntryType) WHERE LeaveRequestID IS NOT NULL ⇒ **no double deduction**. Available = opening +
ledger. **No fictitious balances:** when no AppLeaveBalance row exists the API returns `Available = null`
("not maintained"); validation only when `LeaveBalanceValidationEnabled` and a balance exists.
`AppLeaveAttachment` (evidence-store reference, Sha256, ContentType, Restricted BIT; medical ⇒ visible only to
`leave.admin` and the employee), `AppLeaveAudit` (status transitions, append-only).

Rules (server authoritative; app mirrors for UX): short leave same-day by default (`AllowBackdatedShortLeave`,
`ShortLeaveMinAdvanceMinutes`), `ShortLeaveMaximumHours` (default 2), `ShortLeaveMaxPerMonth` (default 2),
within `ShiftStartTime`/`ShiftEndTime`; ToTime > FromTime; full day: DayCount ≥ 1, To = From + N working or calendar
days per `LeaveHolidayCalculationMode` (`WorkingDays`|`CalendarDays`, weekly off `WeeklyOffDays` default `Sun`,
holidays); `AllowBackdatedLeave`, `LeaveMaxBackdatedDays`, `AllowChangeFromDate`; no overlap with own
PendingApproval/Approved/ClarificationRequired requests (also short vs full day); identity fields from server.
Approver check at decision time: caller must be the required approver for CurrentLevel (hierarchy/explicit) **and**
hold `leave.approve.team` and the employee must be in `fn_AppAccessibleEmployees(caller)`; or hold `leave.admin`
(HR override, audited as such). No self-approval. UPDLOCK + status/level check ⇒ no double approval. Rejection and
clarification need remarks. Withdraw: employee, while PendingApproval/ClarificationRequired, or Approved and
FromDate in the future (`AllowWithdrawApproved`), with ledger Reversal.

## 5. Salary slips (M3)

`AppEmployee` + `CardNumber NVARCHAR(30) NULL` (filtered unique), `DateOfBirthLocal DATE NULL` (HR data;
`DateOfJoiningLocal` exists). Only `salaryslip.admin`/`employee.manage` can set them (portal), audited without values.
`AppSalarySlip(SalarySlipID INT IDENTITY PK, EmployeeID FK, CardNumberRef NVARCHAR(30), SalaryYear SMALLINT,
SalaryMonth TINYINT, CurrentVersionID INT NULL, FileStatus TINYINT /* 1 Available 2 Withdrawn 3 Damaged */, CreatedUtc,
UploadedByEmployeeID)` unique (EmployeeID, SalaryYear, SalaryMonth). `AppSalarySlipFileVersion(VersionID, SalarySlipID,
FileReference NVARCHAR(400) /* relative path under SalarySlipStorage:RootPath, never a URL */, FileSha256 CHAR(64),
SizeBytes, ImportBatchID NULL, IsCurrent, CreatedUtc, CreatedBy)`. `AppSalarySlipImportBatch(BatchID, StartedUtc,
FinishedUtc, ByEmployeeID, SourceDescription, Total, Imported, Duplicates, Invalid, Unmapped, Replaced)` +
`AppSalarySlipImportItem(ItemID, BatchID, FileName, Outcome VARCHAR(20) /* Imported, Replaced, DuplicateFile,
DuplicateMonth, InvalidPdf, Damaged, UnmappedCard, BadName */, EmployeeID NULL, Details)`.
`AppSalarySlipSettings` ≡ AppSettings keys (§7) — documented mapping, no separate table.
`AppSalarySlipVerificationAudit(ID, EmployeeID, DeviceID, SessionID, AttemptUtc, Result VARCHAR(10), FailureReason
VARCHAR(30) /* internal only: CardMismatch, DobMismatch, DojMismatch, NoHrData, Locked */, IpAddress)` — **never the
submitted values**. `AppSalarySlipAccessGrant(GrantID UNIQUEIDENTIFIER, EmployeeID, DeviceID, SessionID, TokenHash
CHAR(64), IssuedUtc, ExpiresUtc, RevokedUtc)`. `AppSalarySlipAccessAudit(ID, EmployeeID, SalarySlipID NULL,
RequestedSlipID NULL, Action VARCHAR(20) /* List, View, Download, Denied */, Result, DeviceID, IpAddress, AtUtc)`.

Flow: `POST api/v1/salary-slips/verify {CardNumber, DateOfBirth, DateOfJoining}` — employee from token only; lockout
after `SalarySlipMaxVerificationAttempts` (5) failures in `SalarySlipLockoutMinutes` (30) per employee; one generic
failure message ("The details do not match our records."); success ⇒ random 256-bit grant (hash stored) bound to
employee+device+session, `SalarySlipVerificationExpiryMinutes` (10). `GET api/v1/salary-slips` (header
`X-SalarySlip-Grant` when `SalarySlipVerificationRequired`), last `SalarySlipHistoryMonths` months, newest first,
only Available slips. `GET api/v1/salary-slips/{id}/pdf?disposition=inline|attachment`: permission
(`salaryslip.own` / `salaryslip.download` for attachment), grant valid for caller's employee+device+session, slip
EmployeeID == caller (else **404** + Denied audit + AlertType 23 after repeated attempts), file exists under root
(path canonicalised, no traversal), SHA-256 matches (else 409 + status Damaged + alert), stream
`application/pdf`, `Cache-Control: no-store`. Every step audited. Offline copy only if
`SalarySlipOfflineCacheEnabled` (default false), then AES-GCM encrypted in app storage and wiped on logout.
Import (portal, `salaryslip.import`): zip upload or server folder `SalarySlipStorage:ImportPath`; names
`<CardNumber>_<YYYY>-<MM>.pdf` (also `_YYYYMM`); validate `%PDF` magic + `ImageAnalyzer.IsPdfSafe` + size; hash
duplicates; same month ⇒ new version (old kept, `Replaced`); unknown card ⇒ `UnmappedCard`. Report "missing slips"
(active employees with card number but no slip for a month).

## 6. Broadcast (M4)

`AppBroadcastCategory(CategoryID, Code, NameEn, NameHi, DefaultPriority, IsEmergency, IsActive)` seeded: General
Announcement, Important Notice, HR Notice, Field Duty Instruction, Attendance Notice, Safety Notice, Emergency Alert,
Management Message. `AppBroadcastMaster(BroadcastID UNIQUEIDENTIFIER PK /* client id for idempotent mobile create */,
SenderEmployeeID, Title NVARCHAR(200), Body NVARCHAR(4000), CategoryID, Priority TINYINT 1 Normal 2 Important
3 Emergency, RequireAck BIT, ScheduledUtc NULL, ExpiresUtc NULL, Status TINYINT 1 Scheduled 2 Sending 3 Sent
4 Cancelled 5 Expired, TargetJson NVARCHAR(MAX) /* what the sender chose */, AttachmentPath NULL, AttachmentSha256,
AttachmentContentType, CreatedUtc, SentUtc, DeletedUtc, DeletedBy)`. `AppBroadcastSchedule` ≡ ScheduledUtc column
(documented). `AppBroadcastRecipient(BroadcastID, EmployeeID, ResolvedUtc)` PK both — resolved server-side at send
time from targets (All, Units, Departments, Roles, Employees; "employee groups" = saved recipient lists
`AppBroadcastGroup`/`AppBroadcastGroupMember`), intersected with the sender's scope: `broadcast.create.all` ⇒ any;
`broadcast.create.dept` ⇒ own + assigned departments/units; `broadcast.create.team` ⇒
`fn_AppAccessibleEmployees(sender)` limited to team. Targets outside scope ⇒ 403 (never silently widened or narrowed
without telling the sender: the response lists resolved count). `AppBroadcastDelivery(DeliveryID, BroadcastID,
EmployeeID, DeviceID NULL, Channel VARCHAR(10) 'push'|'inbox', Attempt INT, ProviderResponse NVARCHAR(500),
Status TINYINT 1 Pending 2 AcceptedByProvider 3 Failed 4 DeliveredToApp, AttemptUtc, DeliveredUtc NULL, RetryCount)`;
**"Delivered" only when the app fetched the message (`DeliveredToApp`); provider acceptance is not delivery, not
read.** `AppBroadcastReadReceipt(BroadcastID, EmployeeID, ReadUtc device, ServerReceivedUtc)` and
`AppBroadcastAcknowledgment(BroadcastID, EmployeeID, AckUtc device, ServerReceivedUtc, AckID UNIQUEIDENTIFIER
UNIQUE)`. `AppBroadcastSettings` ≡ AppSettings keys (documented).
Push: `IPushSender` in Infrastructure — `FcmPushSender` (FCM HTTP v1; service-account JSON file path in config
`Push:Fcm:ServiceAccountPath`, project id `Push:Fcm:ProjectId`; OAuth2 JWT-bearer token signed RS256) and
`NoPushSender` (default when not configured ⇒ app pulls the inbox on sync/heartbeat/WorkManager). Device push token
stored in `AppDeviceRegistration.PushToken NVARCHAR(512) NULL` via `POST api/v1/devices/push-token`.
Workers `BroadcastJob`: sends due scheduled broadcasts, resolves recipients, pushes data messages (title/body never
contain more than the inbox would show), retries failed with backoff up to `BroadcastMaxRetries`, expires.
Android channels: `orient_normal` (default sound), `orient_important` (high importance, distinct tone),
`orient_emergency` (max importance, distinct tone, in-app banner + ack required by default). DND/silent are respected;
no claim of guaranteed sound.

## 7. Settings (AppSettings keys, seeded by migration; mobile-visible flag as noted)
Leave: ShortLeaveMaximumHours 2 (m), ShortLeaveMaxPerMonth 2 (m), AllowBackdatedShortLeave false (m),
ShortLeaveMinAdvanceMinutes 0 (m), ShiftStartTime "09:30" (m), ShiftEndTime "18:30" (m), LeaveApprovalLevels 1,
AllowBackdatedLeave false (m), LeaveMaxBackdatedDays 3 (m), AllowChangeFromDate true (m), LeaveBalanceValidationEnabled
false (m), LeaveHolidayCalculationMode "WorkingDays" (m), WeeklyOffDays "Sun" (m), AllowWithdrawApproved true (m),
LeavePendingAlertHours 48.
Salary: SalarySlipHistoryMonths 3 (m; allowed 1,3,6,12 or custom 1–36), SalarySlipVerificationRequired true (m),
SalarySlipOfflineCacheEnabled false (m), SalarySlipVerificationExpiryMinutes 10 (m), SalarySlipDownloadEnabled true
(m), SalarySlipMaxVerificationAttempts 5, SalarySlipLockoutMinutes 30.
Broadcast: BroadcastEnabled true (m), BroadcastDefaultPriority 1 (m), BroadcastAcknowledgmentRequired false (m),
BroadcastAlertCategory "EMERGENCY" (m), BroadcastRetentionDays 365, BroadcastAllowScheduling true (m),
BroadcastMaxRetries 5.
Permissions: PermissionCacheExpiryMinutes 15 (m: app re-check interval), OfflinePermissionValidityHours 72 (m),
DynamicMenuEnabled true (m), RequirePermissionRefreshAtLogin true (m).
Security: GPSIntegrityCheckEnabled true (m), DetectMockLocation true (m), DetectConnectivityLoss true (m),
GPSGapAlertMinutes 15, ConnectivityGapAlertMinutes 30, LocationAccuracyThreshold 100 (m), MockLocationRiskThreshold 3,
GPSJumpSpeedThresholdKmh 180, DeviceIntegrityCheckEnabled true (m), DeviceIntegrityRequired false,
TrackingAlertEnabled true, TrackingAlertRecipients "" (e-mails), AuditRetentionDays 730, SecurityAlertEnabled true.
All changes go through `usp_AppSettings_Set` (versioned + history, existing).

## 8. API routes (add to `Orient.Contracts.ApiRoutes`; DTOs in new files `Access.cs`, `Leave.cs`, `SalarySlips.cs`,
`Broadcasts.cs`, `DeviceSecurity.cs`)
- Access: `GET api/v1/access/me`; admin (`access.manage`): `GET api/v1/access/users/{employeeId}`,
  `PUT api/v1/access/users/{employeeId}` (overrides + scope + roles, Reason required), `GET api/v1/access/roles`,
  `PUT api/v1/access/roles/{roleId}/permissions` (`role.manage`), `GET api/v1/access/audit?employeeId=&from=&to=`.
- Leave: `GET api/v1/leave/masters` (types, purposes filtered by eligibility, holidays next 400 days, policy settings,
  identity block: name, code, department, reporting manager), `POST api/v1/leave` (idempotent by LeaveRequestId),
  `GET api/v1/leave/mine`, `GET api/v1/leave/{id}`, `POST api/v1/leave/{id}/withdraw`, `POST api/v1/leave/{id}/respond`
  (clarification reply), `POST api/v1/leave/{id}/attachments` (multipart, medical restricted),
  `GET api/v1/leave/approvals` (pending for caller), `POST api/v1/leave/{id}/decision {DecisionIntentId, Decision,
  Remarks, DeviceDecisionUtc}`, `GET api/v1/leave/balance`, `GET api/v1/leave/team?from=&to=` (`leave.view.team`).
- Salary: `POST api/v1/salary-slips/verify`, `GET api/v1/salary-slips`, `GET api/v1/salary-slips/{id}/pdf`.
- Broadcast: `GET api/v1/broadcasts/meta` (categories, allowed target kinds, selectable departments/units/roles/
  groups/employees within scope), `POST api/v1/broadcasts` (idempotent by BroadcastId), `GET api/v1/broadcasts/inbox
  ?since=` (marks DeliveredToApp), `POST api/v1/broadcasts/{id}/read`, `POST api/v1/broadcasts/{id}/ack {AckId,
  AckUtc}`, `GET api/v1/broadcasts/{id}/attachment`, `GET api/v1/broadcasts/sent` and `GET api/v1/broadcasts/{id}/report`
  (`broadcast.reports`; own broadcasts unless `broadcast.admin`), `POST api/v1/devices/push-token`.
- Device security: `POST api/v1/security/device-events {Connectivity[], GpsIntegrity[], Device[]}`,
  `POST api/v1/security/audit-events {Events[]}` (both idempotent, return per-id accepted/duplicate/rejected),
  `GET api/v1/security/status` (own device: integrity requirements, settings), `GET api/v1/security/alerts`,
  `POST api/v1/security/alerts/{id}/resolve` (`security.alerts`).
- Existing endpoints: add explicit permissions — attendance POST ⇒ `attendance.mark`; attendance mine ⇒
  `attendance.history|attendance.mark`; duty start/end ⇒ `duty.start`/`duty.end`; duty current ⇒ `duty.start|duty.end|
  duty.history`; gps-batch ⇒ `duty.start` (tracking happens only on duty); route own ⇒ `tracking.own` (others ⇒
  existing scoped `tracking.view.history` or `tracking.view.all`); visits create/check-in/activity/check-out ⇒
  `visit.create`/`visit.checkin`/`visit.checkin`/`visit.checkout`; visits mine/assigned/details-own ⇒ `visit.own|
  visit.create`; fuel create/receipt ⇒ `fuel.create`; fuel mine/vehicles/last-odometer ⇒ `fuel.own|fuel.create`;
  evidence upload ⇒ permission of the owner module. Denied ⇒ 403 `FORBIDDEN` + AppAuditEvent Denied.

## 9. Mobile (net10.0-android)
Dynamic home from `MyAccessResponse.Menu`; every page also checks the permission on open (deep links). New pages:
LeaveApplyPage, MyLeavePage (+detail/withdraw/clarification reply), LeaveApprovalsPage (+decision with remarks),
SalarySlipVerifyPage, SalarySlipListPage (view in-app via Android PDF viewer intent from app-private temp file deleted
after viewing / download to Downloads via MediaStore only with `salaryslip.download`), InboxPage (search, filter,
unread, ack), BroadcastCreatePage, BroadcastReportsPage, TeamTrackingPage (optional, list). Outbox operations for
leave create/withdraw/respond, leave decision intents ("Pending — not final until the server confirms"), broadcast
read/ack, device/connectivity/GPS/audit events. Connectivity monitor (`Connectivity.ConnectivityChanged` +
`NetworkCallback`) records events while on duty; GPS monitor extends existing diagnostics (permission revoked vs
location off vs no fix vs background restricted via `ActivityManager.isBackgroundRestricted`), local notification to
the employee when location is lost. Notification channels + 3 distinct tones (generated sine-tone WAVs, no third-party
audio). Root indicators (su binaries, test-keys, ro.debuggable, dev options) reported as indicators only. Strings EN +
HI for everything new.

## 10. Portal
Pages: EmployeeAccessManagement (search, roles, checkbox matrix grouped by module with inherited/granted/denied
state, scope, history with who/when/IP/browser/reason), Roles (existing; extend matrix with new codes), Leave
(requests with filters, HR override, masters: purposes/types/policies/holidays/eligibility/balances import CSV,
approval hierarchy), SalarySlips (employee card/DOB mapping, import zip/folder with batch report, list, missing
slips, access & verification audit), Broadcasts (create with targets incl. groups, scheduling, list, report: sent/
delivered/read/acknowledged/failed/pending per broadcast, cancel/expire), SecurityAuditDashboard (counts + filters
employee/device/department/date/type/severity; investigation view merging AppAuditEvent, login audit, security
events, connectivity/GPS integrity events, alerts on a timeline; access to the dashboard is itself audited; needs
`security.alerts`; audit chain verify button needs `audit.view`). All menus permission-driven; Hindi for new labels.

## 11. Migrations
`0019_AccessControl.sql`, `0020_AuditEvents.sql`, `0021_DeviceSecurity.sql`, `0022_Leave.sql`,
`0023_SalarySlips.sql`, `0024_Broadcast.sql`, `0025_EnterpriseSeed.sql` (permissions with metadata, default role
grants §1.1, settings §7, masters), `0026_EnterpriseDbPermissions.sql` (GRANT/DENY for orient_api_role,
orient_portal_role, orient_worker_role, orient_report_role — report role must not read verification audit, grants,
card/DOB columns). All idempotent (IF OBJECT_ID / COL_LENGTH guards), SQL 2014, `GO`-separated, header comment like
existing scripts. Retention procedure extended for AppAuditEvent/AppConnectivityEvent/AppGPSIntegrityEvent/broadcasts.

## Decisions log
- Spec table names AppRoleMaster/AppPermissionMaster map to existing AppRole/AppPermission (extended, not duplicated).
- AppSecurityAlert(+Resolution) map to AppAlert(+AppAlertResolution); AppBroadcastSchedule to a column;
  AppSalarySlipSettings/AppBroadcastSettings to AppSettings keys.
