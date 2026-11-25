# Orient Smart Field Force — Administrator Portal (`src/Orient.Admin`)

ASP.NET Core MVC (.NET 10) portal for administrators, HR, fleet managers, supervisors and auditors. It runs on the in-house
server next to Orient.API, talks to SQL Server 2014 through Dapper (parameterised SQL / stored procedures only) and never
exposes the database or evidence folder to browsers.

## 1. Architecture inside the project

| Folder | Content |
|---|---|
| `Program.cs` | DI, cookie auth, `perm:{code}` policies, localisation, SignalR, security headers, error pages |
| `Security/` | `CurrentUser`, `DataScope` + `ScopeResolver` (all / dept / team / self), `PasswordPolicy`, `TemporaryPassword` (CSPRNG), security-header middleware, must-change-password filter |
| `Data/` | Dapper repositories (SQL Server 2014 syntax only — no JSON functions, STRING_AGG, STRING_SPLIT…; aggregation via `FOR XML PATH('')`). `Db` (transactions), `PortalAudit` (audit in the same transaction), `DataAccessLogger` |
| `Services/` | business logic + transactions: Auth, Review (attendance/visit/fuel), Attendance corrections, Fuel corrections, Visit planning, Masters, Vehicles, Employees, Organisation (departments, locations, devices), Alerts, Roles, Settings, Branding/Company/App releases, Reports, Export (CSV/Excel/PDF), Live tracking, Route |
| `Hubs/` | `TrackingHub` (`/hubs/tracking`), `LiveConnectionRegistry`, `TrackingBroadcaster` (BackgroundService) |
| `Controllers/`, `Views/` | thin controllers, Razor views (Bootstrap 5, no inline script — CSP `script-src 'self'`) |
| `wwwroot/js` | `site.js`, `theme-init.js`, `map-common.js`, `live-tracking.js`, `route-map.js`, `route-history.js`, `daily-activity.js`, `point-map.js`, `location-picker.js`, `locations-map.js`, `dashboard.js` |
| `Resources/SharedResource.hi.resx` | Hindi UI strings (English text is the key) |

Shared code reused (not rewritten): `AddOrientCore` (IDbConnectionFactory, Argon2id IPasswordHasher, IEvidenceStorage,
IAuditWriter/SqlAuditWriter, ISettingsProvider, IClock), `ImageAnalyzer` (logo validation/re-encode, APK ZIP signature),
`RouteAnalyzer` + `LiveStatusCalculator` (routes and live status identical to the API), `GeoMath`, `VehicleNumber`.

## 2. Security model

* **Authentication**: cookie `__Host-OrientAdmin` (HttpOnly, Secure, SameSite=Strict, sliding `Portal:SessionMinutes`, default 30).
  Login = Employee Code + password against `AppUserCredential` with `IsPortalUser = 1`, Argon2id verify (constant time; a dummy
  hash is verified for unknown codes), lockout via `usp_AppEmployee_RecordFailedLogin` / `RecordSuccessfulLogin` (channel `portal`),
  unknown/locked/inactive attempts via `usp_AppLoginAudit_Insert`. Generic error message (no user enumeration).
* **Forced password change** when `MustChangePassword = 1` or `PasswordExpiresUtc` passed: every page redirects to *Change password*.
  Policy = mobile policy: `PasswordMinLength` setting (≥ 8), upper + lower + digit + special, no spaces, must not contain the employee
  code, not one of the last 5 hashes in `AppPasswordHistory`. Change rotates `SecurityStamp`, writes history, revokes refresh tokens.
* **Cookie re-validation** every 5 minutes: security stamp, `IsActive`, `IsPortalUser`; roles/permissions are reloaded, so role or
  permission changes reach signed-in users within 5 minutes; deactivation / password reset signs them out.
* **Authorisation**: one policy `perm:{code}` per `Permissions` constant (+ `any:leave`, `any:broadcast`, `any:salaryslip`); every
  controller/action carries `[Authorize(Policy=…)]`; fallback policy = authenticated. Menu items are hidden without the permission.
  **Since the enterprise modules (design §1.4) every check uses the CURRENT database permissions**: `PortalAccessMiddleware` loads the
  user's `EffectiveAccess` from `IPermissionResolver` (`usp_AppAccess_GetEffective`, cache ≤ 30 s, evicted in-process by every change
  made in this portal) once per request; `PermissionAuthorizationHandler` (policies), `ICurrentUser.Has/Permissions/DataScope` (services,
  views, menu) and `PortalActor` (enterprise services) all read it. The cookie claims are only a fallback outside an HTTP request. A
  deny override or role change therefore takes effect on the next request (changes made by the API / SQL within ≤ 30 s). Every 403 is
  written to `AppAuditEvent` (Module `Portal`, Action `AccessDenied`, result Denied).
* **Data scope** = the user's `AppUserDataScope` override, else the broadest of the active roles; single source of truth
  `dbo.fn_AppAccessibleEmployees(@viewer)` (design §1.3): `all`, `dept` (own department ∪ assigned departments/units ∪ self), `team`
  (the **whole** reporting hierarchy below the viewer ∪ assigned departments/units ∪ self — review item I-06 closed for the portal),
  `self`. `DataScope.Sql(col)` is `col IN (SELECT … FROM fn_AppAccessibleEmployees(@ScopeViewerId))`; a `dept` user with extra
  assignments is treated as an explicit employee set. Every employee-related list/detail/report/export/evidence/hub push is filtered;
  single records outside scope return 403/404.
* **Privilege escalation guards**: only SuperAdmin grants SuperAdmin; non-SuperAdmins can only grant roles/permissions they hold
  and no wider data scope; nobody edits their own roles, deactivates or resets themselves, or reviews/corrects their own records.
* **CSRF**: global `AutoValidateAntiforgeryToken` (all POSTs). **Headers**: CSP (`default-src 'self'; script-src 'self';
  img-src 'self' data: blob: <tile host>; connect-src 'self' wss: ws:; frame-ancestors 'none'; form-action 'self'`),
  X-Content-Type-Options, X-Frame-Options DENY, Referrer-Policy, Permissions-Policy, `Cache-Control: no-store` on pages; HSTS outside
  Development; friendly error pages with a reference id, never stack traces.
* **Audit**: every mutation writes `AppAuditLog` through the shared `SqlAuditWriter` *inside the same transaction* as the change
  (old/new values as JSON) — a change cannot commit without its audit row. Login/logout/export use `IAuditWriter` directly.
  `PortalAudit.WriteAsync` additionally writes the central, tamper-evident **`AppAuditEvent`** (category `Admin`, module derived from
  the entity, values passed through `AuditRedactor`, user agent in metadata) in the same transaction. Enterprise services write their
  own richer AppAuditEvents (access changes, leave decisions, broadcasts, slip views, dashboard views).
* **Access version**: role/department/manager/active changes in Employee Management, role scope changes, unit assignments and every
  access change call `usp_AppAccess_Touch` (phones re-download their permissions) and evict the resolver cache.
* **Data access log** (`AppDataAccessLog`): live map, route history, daily activity, attendance/visit/fuel detail, every evidence
  file, every report view and export.
* **Evidence** is streamed by `EvidenceController` from `IEvidenceStorage` after permission + scope checks, with
  `Content-Disposition: inline`, `Cache-Control: no-store`, `X-Content-Type-Options: nosniff` and a sandbox CSP — never static files.

## 3. Pages and permissions

| # | Page (controller) | Permission(s) | What it does |
|---|---|---|---|
| 1 | Dashboard (`Dashboard`) | report.view (+ alert.view for the alert list) | KPIs from `usp_Dashboard_Kpis` (scope all/dept, no employee/location filter); otherwise the same KPI definitions over the scoped employee set (shown as "Source"). Filters date/department/employee/location/vehicle; open alerts; Chart.js charts; 7-day trend |
| 2 | Live Employee Tracking (`EmployeeLiveTracking`) | tracking.view.live | Leaflet + markercluster map, status per `LiveStatusCalculator`, popups (code, department, duty, last GPS time + "x min ago", accuracy circle, battery, last contact/sync), search/department/status filter, list panel; SignalR push, JSON polling fallback (`/EmployeeLiveTracking/Data`) |
| 3 | Employee Route History (`EmployeeRouteHistory`) | tracking.view.history (+ report.export) | `RouteAnalyzer` segments (no line across gaps), dashed grey gap lines with duration, start/end, direction arrows, points with accuracy, stops, attendance/visit/fuel markers, playback slider, missing-interval list, "GPS-estimated distance (not odometer)", CSV/Excel/PDF export |
| 4 | Employee Daily Activity (`EmployeeDailyActivity`) | tracking.view.history | `AppActivityTimeline` with references, evidence thumbnails, verification status; click centres the map; the day's route drawn alongside |
| 5 | Attendance Management (`Attendance`) | attendance.view / .verify / .correct, evidence.view | Daily list with filters, details with selfie, geofence distance, rules (`AppVerificationResult`), device signals, verify/reject/re-flag (`AppApprovalHistory`), audited corrections (`AppAttendanceCorrection`: Category, ReportingLocation with geofence recalculation; pending requests approve/reject) |
| 6 | Visit Dashboard / History / Details (`Visit`) | visit.view / visit.approve | `usp_Report_VisitSummary` totals + employee-wise; paged history with filters; details with check-in/out map vs planned/party location, photos, activities/checklist, follow-ups, rules, approve/reject (`AppVisitApproval` + `AppApprovalHistory`) |
| 7 | Visit Planning (`VisitPlanning`), Visit Masters (`VisitMasters`) | visit.plan | Create/edit/reschedule (new linked assignment, old = Rescheduled)/cancel `AppVisitAssignment` for employees in scope, map picker; visit types, purposes, party master (deactivate, no deletes) |
| 8 | Fuel Management (`Fuel`) | fuel.view / fuel.verify | List; detail with evidence side by side, device OCR vs server OCR vs final values, correction audit, rule alerts with explanations, rules, review, reviewer corrections (Source = Manual, recompute rate × qty) |
| 9 | Vehicle Management (`Vehicle`) | vehicle.manage | Vehicle master (normalised registration unique), assignments, odometer history |
| 10 | Employee Management (`Employee`, `Department`, `ReportingLocation`, `Device`, `PasswordReset`) | employee.view / employee.manage / role.manage / device.manage | Create (CSPRNG temporary password shown once, MustChangePassword), edit, roles, department, manager, reporting locations (primary) + allowed categories, deactivate/reactivate (tokens revoked), reset password; departments; reporting locations with map picker + radius; devices approve / revoke / block (`usp_AppRefreshToken_RevokeAll`, security event) with heartbeat diagnostics; forgot-password queue |
| 11 | Fraud & Exception Alerts (`Alerts`) | alert.view / alert.manage / fuel.verify | `AppAlert` + `AppFuelFraudAlert` with filters; acknowledge / resolve / dismiss with remarks. Wording: flags for review, not proof |
| 12 | Pending Synchronisation (`SyncHealth`) | device.manage | `usp_Report_SyncHealth` (scope-filtered), evidence declared but not received |
| 13 | Reports & Analytics (`Reports`) | report.view / report.export | 27 reports (see §4); CSV / Excel / PDF exports audited |
| 14 | User Roles & Permissions (`Roles`) | role.manage | Roles CRUD (system roles cannot be renamed/deactivated; SuperAdmin always all permissions + scope all), permission matrix, data scope |
| 15 | Settings (`Settings`), Company Profile (`Company`), App Releases (`AppRelease`) | settings.manage, company.manage, app.release.manage | Settings by category with typed inputs + min/max, department/employee overrides, history; saved **only** via `usp_AppSettings_Set` (+ audit). Company profile + logo (ImageAnalyzer PNG/JPEG signature, decode + re-encode to JPEG, `SaveNamedAsync("branding", …)`, LogoPath/LogoSha256). Signed APK upload (.apk + ZIP signature + AndroidManifest.xml + size cap, SHA-256, `releases/<versionCode>.apk`), publish/withdraw |
| 16 | Security Audit (`SecurityAudit`) | audit.view | `AppAuditLog` viewer with filters, hash-chain verification (`usp_AppAuditLog_VerifyChain`, result + head hash; the verification itself is audited), login audit, security events, data-access log; link to the Security Dashboard |
| 17 | Employee Access (`Access`: Index, Edit, History) | access.manage | Search employees in scope; roles; matrix of every `PermissionRegistry` code grouped by module showing *inherited* (role) / override (grant / deny, *valid until*) / *effective*; scope override + extra departments/units; mandatory reason; revoke one override; history (who / when / IP / browser / reason / old / new) from `AppAuditEvent` Module `Access`. Saved only through `AccessControlService.UpdateUserAccessAsync` (H-01: scope, subset rule, SuperAdmin protection, last SuperAdmin, `expectedAccessVersion`) — its refusals are shown verbatim (e.g. *Not grantable by you: role.manage*) |
| 18 | User Roles & Permissions (`Roles`) — extended | role.manage | Matrix now covers all 63 registry codes grouped by module (sensitive / app badges); saved per changed role through `AccessControlService.UpdateRolePermissionsAsync` with a mandatory reason (subset rule, SuperAdmin role keeps access.manage/role.manage, holders' AccessVersion touched) |
| 19 | Units (`Unit`: Index, Edit, Members) | employee.manage | `AppUnit` master (code, name EN/HI, department, active — deactivated, never deleted); assign / remove employees' `UnitID` (employees in scope; AccessVersion touched) |
| 20 | Leave Requests (`Leave`: Index, Details, Decide, Attachment) | leave.admin / leave.approve.team / leave.view.team | Scoped list with filters status / date / department / employee / search; details with approval steps and attachments; decisions through `LeaveService.DecideAsync` (approver of the current level, or **HR override** with leave.admin; each rendered page carries a new `DecisionIntentId`, a double submit is idempotent); attachment download streams from the evidence store after scope + SHA-256 checks — **restricted (medical) files only for leave.admin**; every opening audited (AppAuditEvent `LeaveAttachmentViewed`, denied ones as Denied) + data-access log (closes E-07) |
| 21 | Leave Masters (`LeaveMasters`: tabs Types, Purposes, Policies, Holidays, Eligibility, Approval hierarchy) | leave.admin | Leave types (tracks balance), purposes (eligibility flag, attachment / restricted flags, marriage-for, Hindi names), per-type policies (empty = no limit), holiday calendar (everyone / one department / one unit), employee eligibility (e.g. maternity), explicit approvers per employee / department / organisation default and level 1–3 (replaces the active entry; removal = deactivate) |
| 22 | Leave Balances (`LeaveMasters/Balances`) | leave.admin | Balances maintained for a year (opening, adjustments, used, available) + ledger per employee; set opening (`AppLeaveBalance`, Source HR, ledger row `Opening`), ± adjustment (ledger `Adjustment`, only where a balance exists), CSV import `EmployeeCode,LeaveTypeCode,Year,OpeningDays[,Reason]` with a per-line result. Balances are never invented |
| 23 | Salary Slips (`SalarySlip`: Index, ImportZip, ImportFolder, Batch, Missing, Pdf) | salaryslip.import / .admin / .upload | Zip upload (≤ 200 MB, PK signature checked) or server folder import through `SalarySlipImportService` with a per-file batch report (Imported / Replaced / DuplicateFile / DuplicateMonth / InvalidPdf / Damaged / UnmappedCard / BadName); recent batches; slip list per employee / month (never the content); **admin view / download only with salaryslip.admin**, scope + SHA-256 checked, audited in `AppSalarySlipAccessAudit` (admin as requester) and `AppAuditEvent` (`AdminSlipViewed` / `AdminSlipDownloaded`); missing-slips report |
| 24 | Salary Slip Mapping (`SalarySlip/Mapping`), Audits (`SalarySlip/Audit?kind=access\|verification`) | salaryslip.admin | Card number + date of birth per employee (DOB is never listed — only *recorded / missing*; DOJ status shown, maintained in Employee Management); audited **without values**; access and verification audits (no submitted values exist) |
| 25 | Broadcasts (`Broadcast`: Index, Create, Report, ReportCsv, Cancel, Expire, Groups) | broadcast.create.* / .reports / .admin | Create (title, body, category, priority, ack, schedule, expiry, attachment JPEG/PNG/PDF ≤ 10 MB; target kinds exactly as `BroadcastService.MetaAsync` allows: All, Units, Departments, Roles, Employees, Groups); targets outside the sender's scope are refused (403, Denied audit), never narrowed; sent list and report (Sent / Delivered = fetched by the app / Read / Acknowledged / Failed / Pending, provider acceptance separate) with per-recipient table and CSV export (formula-injection safe); cancel scheduled / expire sent (sender or broadcast.admin, reason, audited); saved recipient groups (own, shared, organisation groups with broadcast.admin; members must be addressable by the owner) |
| 26 | Security Dashboard (`SecurityDashboard`: Index, Investigate, ResolveAlert, VerifyChain) | security.alerts (+ audit.view for the chain) | KPI tiles for the period: login failures, lockouts, revoked/blocked devices, unauthorized requests (AppAuditEvent Denied), GPS gaps during duty (+ device-reported location failures), connectivity gaps (+ server-observed gap alerts), suspected mock / suspicious locations, permission changes, salary-slip access (+ verification) failures, attendance anomalies, fuel verification exceptions, sync failures; filters employee / device / department / dates / event type / min. severity (scoped); open security alerts with acknowledge / resolve / dismiss (`DeviceSecurityService.ResolveAlertAsync`, never about oneself); merged event list; investigation timeline for one employee merging AppAuditEvent, AppLoginAudit, AppSecurityEvent, AppConnectivityEvent (*Connectivity interrupted — reason not confirmed*), AppGPSIntegrityEvent (risk, reason codes, device-reported / server-derived) , AppDeviceSecurityEvent (indicators) and AppAlert with server and device time; **every dashboard / investigation view is audited** (`SecurityDashboardViewed`, `SecurityInvestigationViewed` + data-access log); *Verify central audit chain* → `usp_AppAuditEvent_Verify` (audited) |
| — | Settings — enterprise keys | settings.manage | The 47 keys of design §7 appear in their categories (Leave, SalarySlip, Broadcast, Permissions, Security, Retention) and are saved through the existing `usp_AppSettings_Set` (validation, history, version bump) |

Evidence viewing additionally requires **evidence.view**.

## 4. Reports

Attendance: daily (`usp_Report_DailyAttendance`), employee-wise, location-wise, missing (`usp_Report_MissingAttendance`), flagged/high-risk.
Tracking: last known location (`vw_AppLiveLocation`), stoppage (RouteAnalyzer), GPS gaps (`usp_Report_GpsGaps`).
Visits: employee-wise (`usp_Report_VisitSummary`), party-wise, purpose-wise, planned vs completed (daily), duration, outcome, pending follow-ups.
Fuel: vehicle cost (`usp_Report_FuelByVehicle`; team/self scope uses an equivalent scoped query), employee transactions, quantity by
fuel type, odometer history, consumption anomalies (rule alerts), duplicate receipts, pending verification.
Management: consolidated daily activity, department indicators, field expense summary (fuel — the only expense recorded today),
exception report, sync health (`usp_Report_SyncHealth`).
Procedures that accept only a department are given the viewer's department for `dept` scope and are row-filtered for `team`/`self`.
UTC columns are shown in local time. Screen shows max 1,000 rows; exports contain all rows (max period 366 days).

## 5. Configuration

`appsettings.json` contains placeholders only. Production values come from environment variables (IIS: application pool
environment or `web.config` `<environmentVariables>` managed by operations, never committed):

| Key | Example / default | Notes |
|---|---|---|
| `Database__ConnectionString` | `Server=SQLHOST;Database=OrientFieldForce;User ID=orient_admin;Password=…;Encrypt=True;TrustServerCertificate=False` | login mapped to `orient_portal_role` (see DATABASE.md) |
| `EvidenceStorage__RootPath` | `D:\OrientEvidence` | same folder as the API; app-pool identity needs Modify; outside any web root |
| `EvidenceStorage__MaxApkBytes` | `209715200` | APK size cap |
| `Organisation__TimeZoneId` | `India Standard Time` | business dates |
| `Map__TileUrl` | **production: self-hosted tile server**, e.g. `https://tiles.orient.local/styles/basic/{z}/{x}/{y}.png` | CSP `img-src` is built from this host automatically. Development uses `https://tile.openstreetmap.org/{z}/{x}/{y}.png` (low volume only, OSMF tile policy) |
| `Map__Attribution`, `Map__MaxZoom`, `Map__DefaultLatitude/Longitude/Zoom` | | |
| `Tracking__PushIntervalSeconds` | `15` (5–300) | broadcaster polling interval; polling fallback = 2 × this (min 15 s) |
| `Portal__SessionMinutes` | `30` | sliding cookie lifetime |
| `Portal__LogoMaxBytes` | `2097152` | |

Self-hosted tiles: e.g. tileserver-gl with an India `.mbtiles` extract behind IIS/HTTPS on the LAN; set `Map__TileUrl` and
`Map__Attribution` ("© OpenStreetMap contributors"). Google/Mapbox would require a licence and a CSP change.

SignalR: hub `/hubs/tracking`, cookie-authenticated, policy `perm:tracking.view.live`. Groups: `scope:all`, `scope:dept:{id}`;
team/self connections receive per-connection pushes. Only changed rows (status, position, fix time, contact, battery, duty…) are sent.
If WebSockets are unavailable the client falls back to SSE/long polling, and finally to JSON polling.

## 6. Deployment (IIS, Windows Server)

1. Install the **.NET 10 ASP.NET Core Hosting Bundle**; enable the IIS feature **WebSocket Protocol** (Server Manager → Web Server →
   Application Development → WebSocket Protocol) — required for SignalR.
2. `dotnet publish src/Orient.Admin -c Release -o D:\Sites\OrientAdmin`; the included `web.config` enables `webSocket`, raises
   `maxAllowedContentLength` to 220 MB for APK uploads and removes server headers.
3. Site with HTTPS binding only (company certificate), app pool "No Managed Code", identity = gMSA / dedicated account with
   Modify on the evidence folder. Set the environment variables above on the app pool.
4. Use **one** worker process (default) — the live-map broadcaster and SignalR groups are in-process. For a web farm add a SignalR
   backplane and sticky sessions, and a shared Data Protection key ring (`PersistKeysToFileSystem` on a protected share).
5. Data Protection keys: IIS profile-loaded app pool (`loadUserProfile=true`) so keys persist across restarts (otherwise users are
   signed out on recycle).
6. Run `Orient.Database migrate` first; create the first SuperAdmin with `bootstrap-admin` (see DATABASE.md); sign in and change the password.

## 7. Front-end libraries (served from `wwwroot/lib`, no CDN at runtime)

| Library | Version | Licence | Path |
|---|---|---|---|
| Bootstrap (CSS + bundle JS) | 5.3.3 | MIT | `lib/bootstrap` |
| Bootstrap Icons | 1.11.3 | MIT | `lib/bootstrap-icons` |
| Leaflet | 1.9.4 | BSD-2 | `lib/leaflet` |
| Leaflet.markercluster | 1.5.3 | MIT | `lib/leaflet.markercluster` |
| Leaflet.PolylineDecorator (direction arrows) | 1.6.0 | MIT | `lib/leaflet-polylinedecorator` |
| @microsoft/signalr (browser) | 8.0.7 | MIT | `lib/signalr` |
| Chart.js | 4.4.4 | MIT | `lib/chart.js` |
| jQuery / jquery-validation (scaffold, unobtrusive validation partial) | as scaffolded | MIT | `lib/jquery*` |

Server packages: ClosedXML 0.105.1 (MIT; transitive DocumentFormat.OpenXml MIT, SixLabors.Fonts 1.0.0 Apache-2.0),
**PDFsharp-MigraDoc 6.2.4 (MIT)** — pinned deliberately: PDFsharp-MigraDoc **6.5.0 is AGPL-3.0** and throws a licence exception at
runtime; do not upgrade without a licence review.

## 8. Localisation

Culture switcher (EN / हिं) in the header and on the login page (cookie, en-IN / hi-IN). `Resources/SharedResource.hi.resx`
translates navigation, dashboard, common labels and buttons, and every label of the enterprise pages (≈ 635 strings, +424 in the
enterprise release, also the previously untranslated labels of Roles / Settings / Security Audit); untranslated strings fall back to
English. Resource names are case-insensitive: do not add a key that differs from an existing one only by case. Company,
employee, department, location, visit master and release-note fields have Hindi variants. PDF export uses Arial (Devanagari text
in PDFs is not shaped — use Excel/CSV for Hindi data).

## 9. Administrator SOP

**Daily review (start of day, ~15 min)**
1. Dashboard: check *Open alerts (high/critical)*, *Flagged for review*, *Pending verification*, *Devices with sync problems*,
   *Field employees without check-in*.
2. Fraud & Exception Alerts: open each High/Critical alert, look at the referenced record and the employee's Daily Activity,
   then Resolve or Dismiss **with remarks**. Alerts are indicators, never proof — contact the employee/supervisor before conclusions.
3. Attendance (status = Flagged) and Fuel (min. risk = High): compare evidence and rule explanations; Verify / Reject with remarks;
   correct values only with a reason (all corrections are audited).
4. Pending Synchronisation: phones with backlog or missing evidence > 1 h — call the employee (network, battery optimisation,
   permissions). Do **not** mark absent while *Data pending on phone* = Yes.
5. Missing attendance report for the previous day; export if HR needs it.

**Onboarding an employee + device**
1. Employee Management → New employee: code, name (EN/HI), department, manager, reporting location(s) (primary), allowed categories,
   roles (Employee by default), mobile user (and portal user only if needed).
2. Copy the temporary password shown once and hand it over personally; it must be changed at first sign-in.
3. Employee installs the app (current release) and signs in; the device registers (auto-approved if `AutoApproveFirstDevice`,
   otherwise Devices → status *Pending approval* → Approve). Assign a vehicle if the employee claims fuel.

**Revoking a lost/stolen device**
Devices → open the device → Revoke (or Block) with the reason. Refresh tokens of that device are revoked immediately; the app is
signed out at its next server contact (an offline phone cannot be reached until then — consider also resetting the password).
After the employee gets a new phone, approve the new device.

**Releasing a new app version**
1. Build and sign the APK with the production keystore; VersionCode must be higher than the current release.
2. App Releases → upload with version name/code, minimum supported version code (forces older builds to update), Mandatory flag,
   notes EN/HI. Leave *Publish immediately* off, test on one phone (download from the API), then Publish.
3. Withdraw a faulty release immediately (phones stop being offered it).

**Changing the tracking interval**
Settings → Tracking → `GPSUpdateIntervalSeconds` (30–3600) with a reason, or an override for one department/employee
(Settings → Overrides). The settings version increases; phones apply it at their next settings sync. Consider battery impact and GPS
volume (ARCHITECTURE §9); `StaleLocationFactor` and `GpsGapFactor` interpret freshness and route gaps relative to the interval.

**Granting or removing access (Employee Access)**
1. Employee Access → search the employee → *Manage access*. Check the roles first; prefer roles over individual overrides.
2. For an exception set the permission's override to *Grant* or *Deny*, optionally *Valid until* (inclusive date — use it for temporary
   rights), and write the reason (who asked, ticket number). A deny always wins, also over roles. Use *Revoke* on a single override to
   return it to the roles.
3. Data scope override / extra departments or units only when the role scope does not fit (extra departments/units need the `all`
   scope yourself). Save. The portal applies the change immediately, the API within 30 s, phones at their next sync.
4. If the portal refuses (*Not grantable by you*, *Only a SuperAdmin…*, *changed by someone else*), do not work around it: ask a
   SuperAdmin, or reload and repeat. Sensitive grants raise a *Permission escalation* alert — the security reviewer confirms it.
5. Monthly: Employee Access → *Access change history* (last 30 days) — check every change has a reason and was intended.

**Leave administration**
1. Daily: Leave Requests, status *Pending approval* / *Clarification required*. Approvers decide their own level; HR (leave.admin)
   decides only when the approver is absent or no approver exists (*HR override*, remarks mandatory — it is audited as such).
2. Medical documents open only for HR; every opening is audited. Never forward them by e-mail.
3. Masters (start of year / when policy changes): Leave Masters → Holidays for the year (organisation-wide, then department / unit
   specific), Policies (limits per type), Purposes (Hindi names, attachment flags), Eligibility (e.g. maternity), Approval hierarchy
   (explicit approvers only where the manager chain is wrong). Global rules are in Settings → Leave.
4. Balances: import opening balances once per year from payroll (CSV `EmployeeCode,LeaveTypeCode,Year,OpeningDays[,Reason]`), check
   the per-line result, fix errors and re-import only the failed lines. Corrections during the year as *Adjustment* (± days, reason).
   Do not enter balances that payroll does not maintain — the app then shows "not maintained".

**Salary slip import — monthly procedure**
1. Before the first import and for every new joiner: Salary Slip Mapping → *Only employees with missing data*; set card number (as in
   the payroll file names) and date of birth; the date of joining is set in Employee Management.
2. Payroll delivers `<CardNumber>_<YYYY>-<MM>.pdf` (or `_YYYYMM`). Either zip them (≤ 200 MB) and use *Import a zip file*, or copy them
   to the server import folder (`SalarySlipStorage:ImportPath`, one sub-folder per month) and use *Import from the server folder*.
3. Open the batch report: *UnmappedCard* → fix the mapping and import those files again; *InvalidPdf* / *BadName* → ask payroll for a
   correct file; *DuplicateFile* → nothing to do; *Replaced* → a corrected slip replaced the previous one (old version kept).
4. Salary Slips → *Missing slips* for the month: every listed employee lacks a slip — follow up with payroll.
5. Weekly: Access audit (Denied rows = attempts on other people's slips) and Verification audit (*Locked*); the Security Dashboard
   shows the same counts. Open a slip as admin only when necessary — it is audited.

**Broadcasting**
1. Broadcasts → *New broadcast*: title, message, category, priority (Emergency always requires acknowledgment), optional schedule /
   expiry / attachment, and the recipients your permission allows (team senders: employees / own groups only).
2. If the portal refuses a target as *outside your scope*, nothing was sent — choose recipients within your scope.
3. Follow-up: Broadcasts → *Report*: Delivered means the app fetched the message (phones offline are *Pending*); for mandatory
   acknowledgments contact the employees still pending; export CSV if needed. A wrong scheduled message → *Cancel*; a wrong sent
   message → *Expire now* and send a correction.

**Security investigation**
1. Daily: Security Dashboard (yesterday / last 7 days). Look at lockouts, unauthorized requests, suspected mock locations, salary-slip
   failures and open security alerts. Opening the dashboard is itself audited.
2. For an employee: *Investigate* (or click the name) → timeline with server and device time. Read carefully: connectivity losses are
   *reason not confirmed*; device / GPS indicators and alerts are **not proof**. Compare with Daily Activity and contact the employee /
   supervisor before any conclusion.
3. Close alerts with Acknowledge / Resolve / Dismiss and remarks (alerts about yourself must be handled by someone else).
4. Monthly (audit.view): *Verify central audit chain* (and Security Audit → *Verify hash chain*). Record both head hashes outside
   the database. If BROKEN, follow *Monthly audit-chain verification* below.

**Monthly audit-chain verification**
Security Audit → *Verify hash chain*. Expect *Chain is VALID*. Record the head row hash and date in the security register / e-mail
to the auditor (tail truncation is only detectable against such an external anchor). If BROKEN: do not modify anything, note the
first broken AuditID, inform IT security and restore-test the latest backup (DATABASE.md §8).

## 10. Verification performed

Environment: Windows 11, .NET SDK 10.0.403, SQL Server 2014 LocalDB engine `(localdb)\OrientSql2014` (12.0.2000.8).
All rows below were created in the private dev database **OrientFieldForce_AdminDev** only.

1. `sqllocaldb start OrientSql2014`; `Orient.Database migrate --create-db OrientFieldForce_AdminDev --compat 120` → 16 scripts applied.
2. `bootstrap-admin --code ADMIN01 --name "Portal Administrator" --department HO` with a randomly generated
   `ORIENT_BOOTSTRAP_PASSWORD`; credentials kept only in the git-ignored `src/Orient.Admin/.dev-admin-credentials.txt`.
3. Build: `dotnet build src/Orient.Admin` → **0 errors, 0 warnings** (final build, including dependencies).
4. Ran `dotnet run --project src/Orient.Admin --urls https://localhost:7443` and drove it with curl (cookie jar + antiforgery tokens):
   * login ADMIN01 with the bootstrap password → 302 to `/Account/ChangePassword` (forced); every other page redirected there;
   * changed the password via the form → 302 to dashboard; `AppPasswordHistory` has `Bootstrap` + `Change`;
     `AppLoginAudit` shows portal results 8 (MustChangePassword) and 0 (Success);
   * wrong password → "Invalid employee code or password." and login audit result 1; non-portal user → same generic message;
   * created department **FLDSALES** "Field Sales" (302, listed on `/Department`);
   * created reporting location **NOIDA-HO** (28.627981, 77.375234, radius 150 m) (302, listed, map circle rendered);
   * created employee **FS1001** "Rahul Verma" (dept FLDSALES, manager ADMIN01, location NOIDA-HO primary, categories Office + Field
     duty, role Employee, mobile user) → page "Temporary password issued" with a 12-character CSPRNG password; DB: Argon2id hash
     (`$argon2id$v=19$m=65536,t=3,p=2…`), `MustChangePassword = 1`, `IsPortalUser = 0`, history row `Initial`; later edited the
     designation (audit `EmployeeUpdated` with old/new JSON);
   * created vehicle **UP 16 CK 4521** → stored normalised `UP16CK4521`; a second vehicle `up16ck-4521` was rejected
     ("already exists"); assigned it to FS1001 from 2026-11-18;
   * created visit assignment for FS1001 on 2026-11-19 11:30, party "Shree Ganesh Traders", priority High (Status 1, AssignedBy 1);
   * settings: `GPSUpdateIntervalSeconds = 10` rejected ("Value must be between 30 and 3600"), version stayed 1;
     `GPSUpdateIntervalSeconds 300 → 240` → **version 1 → 2**, history row (old 300, new 240, version 2, reason);
     department override `StaleLocationFactor = 3` for FLDSALES → **version 3**, history row; both visible on Settings/History;
   * company logo: a generated 256×96 PNG uploaded → validated, re-encoded and stored as `branding/logo-….jpg` (served by
     `/Branding/Logo` as `image/jpeg` with `nosniff`); a text file named `.apk` was rejected ("signature check failed") — no release row;
   * exports of *Missing attendance*: CSV (UTF-8 BOM, 200), Excel (200, ZIP/PK header), PDF (200, `%PDF-1.7`) — each audited
     `ReportExported` and logged in `AppDataAccessLog` (Export). PDFsharp-MigraDoc 6.5.0 failed here with
     `PdfSharpLicenseException` (it is AGPL); the package was pinned to MIT 6.2.4 and the PDF export then succeeded;
   * all 27 reports executed with HTTP 200 (`/Reports/Run?...&run=1`) against the real schema;
   * POST without antiforgery token → 400; SignalR `/hubs/tracking/negotiate` with cookie → 200 (WebSockets offered), without → 401
     (initially 400 because the re-executed status page validated antiforgery; fixed with `[IgnoreAntiforgeryToken]` on HomeController);
   * logout → 302 to login, audit `PortalLogout`; subsequent `/Dashboard` → login redirect;
   * Security Audit → *Verify hash chain*: **Chain is VALID**, 12 rows, head hash shown; final check via
     `EXEC usp_AppAuditLog_VerifyChain` after all tests: **IsValid = 1, 24 rows**.
5. HTTP 200 was confirmed for all 45 page URLs (dashboard incl. employee filter, live map + JSON feed, route history, daily activity,
   attendance, visit dashboard/history, planning list/create/edit, masters (3 tabs + edit forms), fuel, vehicles + edit, employees
   list/edit/create, departments, reporting locations, devices, reset requests, alerts (2 tabs), sync health, reports, roles + edit,
   settings (+ category, history), company, app releases, security audit (4 tabs), change password).
6. Built-in browser (desktop app pane) on https://localhost:7443: login, live map showed **"Live (SignalR)"** with OSM tiles,
   dashboard Chart.js canvases rendered, route history and location map picker rendered (marker + radius circle); **no console
   errors** (CSP with no inline scripts).
7. Mutation SQL that could not be exercised without mobile-originated data (review of attendance/visit/fuel, fuel/attendance
   corrections, alert/fuel-alert status changes, device approve/revoke + `usp_AppRefreshToken_RevokeAll`, reset-request handling,
   release publish/withdraw) was executed against the real schema inside a transaction that was rolled back (WHERE clauses matched
   no rows) — all statements compiled and ran; nothing persisted.
8. Note: the first Hindi names posted from Git Bash/curl arrived as `?` (Windows command-line code page); re-posting
   percent-encoded UTF-8 stored them correctly (U+0930…), and the UI now renders Devanagari as characters
   (`WebEncoderOptions` allows all Unicode ranges).


**Enterprise modules (portal, 2026-11-18)**
* `dotnet test --project tests/Orient.Tests.Admin` → **11/11 passed** (4 existing + 7 new in `EnterprisePortalTests`, real controllers /
  services wired like Program.cs on a throwaway SQL 2014 LocalDB database migrated with 0001–0027): access management refuses granting
  `role.manage` by an Admin and refuses changing a SuperAdmin (DB and audit unchanged); deny override persists with reason, expiry,
  creator, is audited (`UserAccessChanged`, reason in metadata) and is enforced at once by `ICurrentUser` and
  `PermissionAuthorizationHandler`; leave decision by HR (not the approver) stored as `HrOverrideApprove` (approval row, AppLeaveAudit,
  AppAuditEvent `LeaveHrOverride`; remarks enforced; replay idempotent); salary-slip zip import outcomes Imported, UnmappedCard,
  InvalidPdf, BadName, DuplicateFile, Replaced (2 versions kept), mapping audit without values, admin slip view audited; team-scoped
  Supervisor: outsider / All targets refused and nothing stored, Denied audited, team member only recipient, group cannot be widened;
  dashboard + investigation views audited, loss text, central chain verify audited; PortalAudit writes AppAuditEvent; team scope =
  whole hierarchy.
* `dotnet build OrientSmartFieldForce.sln --no-incremental` → 0 warnings, 0 errors.
* Live run on `OrientFieldForce_AdminDev` (`dotnet run --project src/Orient.Admin`, https://localhost:7443, `SalarySlipStorage__RootPath`
  set to a temp folder): scripted login of ADMIN01 with antiforgery tokens; **HTTP 200** for all 36 new/extended GET pages (Access
  index/edit/history, Roles, Units, Leave, 6 Leave Masters tabs, Balances, Salary Slips index/mapping/missing/2 audits, Broadcasts
  index/create/groups, Security Dashboard (+ filtered) / Investigate, Security Audit, Settings categories Leave / SalarySlip /
  Broadcast / Permissions / Security / Retention, Dashboard, Employees); POSTs: unit created (302 → members 200), broadcast to one
  employee (302 → report 200, CSV 200), central chain verify (VALID), POST without antiforgery → 400; Hindi culture renders the new
  pages in Devanagari; setting `ShortLeaveMaxPerMonth` 2 → 3 → 2 through `usp_AppSettings_Set` (version 4 → 5 → 6, two history rows).
  No errors or exceptions in the portal log. Afterwards `usp_AppAuditEvent_Verify` IsValid = 1 (15 rows), `usp_AppAuditLog_VerifyChain`
  IsValid = 1 (32 rows). Process stopped.
* Not verified: real mobile data (leave attachments, salary-slip verification by phones, broadcast delivery / read receipts), CSV
  balance import and folder import against the dev DB (covered by code review only), browser rendering by screenshot.

**Not verified** (no data from the mobile app in the dev DB): screens with real attendance/visit/fuel/GPS rows, evidence images,
live marker movement through SignalR pushes, review/correction flows end-to-end, APK upload of a real signed package.

## 11. Known limitations

* Data scope uses `fn_AppAccessibleEmployees` in SQL (no parameter limit); in-memory checks (`DataScope.Allows`, live-map pushes) load
  the visible employee ids once per request.
* `ICurrentUser.IsSuperAdmin` still comes from the role claims (refreshed every 5 minutes); the enterprise services check the SuperAdmin
  role in the database themselves.
* Leave balance 'Opening' ledger rows carry 0 days (the value is `AppLeaveBalance.OpeningDays`; Available = opening + Σ ledger) — they
  document who changed the opening and why.
* Salary-slip import is not limited to the importer's data scope (salaryslip.import is an HR function); slip lists, mapping, missing
  report and admin views are scoped.
* Broadcaster/SignalR state is per process (single IIS worker; see §6 for a farm).
* Hindi translation covers the main UI; page-specific long texts remain English. PDF exports do not shape Devanagari.
* Unit tests for the pure portal logic (password policy, temporary password, scope rules) were not added: `tests/Orient.Tests.Unit`
  does not reference `Orient.Admin`, and editing its `.csproj` is outside this module's ownership.
