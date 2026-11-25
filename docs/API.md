# Orient Smart Field Force — REST API (`src/Orient.API`)

> Contract: `src/Orient.Contracts` (`ApiRoutes`, DTOs). This document describes the server behaviour behind every route.
> Base URL e.g. `https://172.16.26.105:5443/`. All routes are under `api/v1` except `health`.
> OpenAPI: `GET /openapi/v1.json`, Swagger UI: `/swagger` (Development, or `Api:EnableSwagger=true`).

## 1. Conventions

| Topic | Rule |
|---|---|
| JSON | camelCase, enums as **numbers**, `DateTime` always written as UTC `yyyy-MM-ddTHH:mm:ss.fffZ`; incoming times without offset are treated as UTC, with an offset they are converted to UTC. Local-date fields (`PlannedDateLocal`, `BillDateLocal`, `dateLocal`) are calendar dates — use the date part only. |
| Errors | RFC 7807 `application/problem+json`: `status`, `title`, `detail`, `extensions.code` (= `ErrorCodes.*`), `correlationId`; validation errors add `errors: { field: [messages] }`. No stack traces / SQL text ever. |
| Correlation | Send `X-Correlation-Id` (8–64 chars `[A-Za-z0-9._:-]`) or the server generates one; echoed in the response header and in every ProblemDetails. |
| Device headers | `X-Device-Clock-Utc` (ISO-8601 device clock at send time → `ClockSkewSeconds` + `AppSyncAudit`), `X-App-Version`. |
| Auth | `Authorization: Bearer <access token>` (HS256 JWT, 30 min default). Every authenticated route also enforces the **MobileDevice** policy: the token's `dev_id` must be an *Approved* device of the same *active* employee (checked with a 60-second cache). Revoked/blocked device ⇒ **401 `DEVICE_REVOKED`** (the app wipes its tokens); pending device ⇒ 403 `DEVICE_PENDING_APPROVAL`; inactive employee ⇒ 401 `ACCOUNT_INACTIVE`. |
| Restricted tokens | After login with a temporary/expired password the token carries `pwd_chg=1` and **no permissions**; only `auth/change-password`, `auth/me`, `auth/logout`, `auth/register-device` (and anonymous routes) work, everything else ⇒ 403 `MUST_CHANGE_PASSWORD`. |
| Permissions | Policy `perm:{code}[|{code}…]` (any-of), built on demand by `PermissionPolicyProvider`. Evaluated against the **current DB permissions** (`IPermissionResolver` → `usp_AppAccess_GetEffective`: active-role grants ∪ unexpired G overrides − unexpired D overrides; cache ≤ 30 s `Access:PermissionCacheSeconds`, evicted in-process on every change made through the API). The token's `perm` claims are only a hint. Denied ⇒ **403 `FORBIDDEN`** + `AppAuditEvent` (Result `Denied`). Restricted token ⇒ 403 `MUST_CHANGE_PASSWORD`. Per-endpoint codes: §9.1. |
| Data scope | Reads of **another** employee's data require the permission **and** the scope from `dbo.fn_AppAccessibleEmployees(caller)` (single source; `all` everyone, `dept` own + assigned departments/units, `team` the **whole reporting hierarchy** + assignments, `self` nobody). `tracking.view.all` ignores the scope for tracking reads. Own data is always readable. Reads of other employees' location/route/timeline/visits/leave and every report are written to `AppDataAccessLog`. |
| Rate limits | Fixed window per IP on auth routes (`RateLimiting:AuthPermitPerMinute`, default 10/min); token bucket per employee on ingestion routes (`IngestBurst`/`IngestTokensPerMinute`, default 120). Exceeded ⇒ **429 `RATE_LIMITED`** + `Retry-After`. |
| Size limits | 12 MB request body (`Api:MaxRequestBodyBytes`), evidence PUT raised to `Api:EvidenceMaxFileBytes` + 1 MB (default 21 MB); images additionally ≤ `EvidenceStorage:MaxFileBytes` (10 MB). |
| Database down | Any SQL outage (unreachable server, DB offline, pool exhausted, deadlock victim, timeouts) ⇒ **503 `DATABASE_UNAVAILABLE`** + `Retry-After: 30`. The app keeps the data in its outbox and retries; the API recovers by itself when SQL Server is back. |
| Other errors | 500 `SERVER_ERROR` (logged with the correlation id). |

### Idempotency (all offline transactions)
Every transaction id is a GUID generated on the phone. Re-sending the same id **never** creates a second row:
* same id, same employee ⇒ **200** `SubmitResult { alreadyExisted: true, status, missingEvidenceIds, warnings }` (current server state);
* same id belonging to another employee ⇒ **409 `CONFLICT`**;
* two identical requests racing each other: the unique-key violation of the loser is caught and answered as `alreadyExisted: true`.
Evidence ids are idempotent the same way (a declared id used by another record ⇒ 409).

### Verification status lifecycle
`Received (0)` metadata stored, evidence missing → `UnderVerification (1)` all declared evidence received (or none declared) → worker → `Verified (2)` / `Flagged (3)` (any failed rule; flags are review prompts, **never** a finding of fraud) → reviewer `Verified/Rejected (4)`.
Rules are evaluated synchronously on receipt (results in `AppVerificationResult`, risk score/level, `Flags`, and failed rule codes in `SubmitResult.warnings`) and again by the verification worker with server OCR/AI and image-reuse checks.

## 2. Authentication — `AuthController`

| Method & route | Auth | Request → Response | Notes / errors |
|---|---|---|---|
| POST `auth/login` | anonymous, auth rate limit | `LoginRequest` → `LoginResponse` | See §2.1. Errors (ProblemDetails, `extensions.loginResult` = `LoginResultCode`): 401 `INVALID_CREDENTIALS` (unknown code, wrong password *or* locked account — identical, constant-time; security review L-01), 403 `ACCOUNT_INACTIVE` (inactive or not a mobile user), 403 `DEVICE_REVOKED`, 403 `DEVICE_PENDING_APPROVAL`, 403 `DEVICE_LIMIT_REACHED` (device registered as pending), 403 `FORBIDDEN` (device belongs to another employee). |
| POST `auth/refresh` | anonymous | `RefreshRequest` → `LoginResponse` (new access + refresh token, expiries, `OfflineUntilUtc`, `SettingsVersion`, `ServerTimeUtc`, `Employee`) | Rotation via `usp_AppRefreshToken_Rotate`. 401 `TOKEN_INVALID` (unknown/expired/device mismatch), 401 **`TOKEN_REUSE_DETECTED`** (an already-rotated token was presented ⇒ the whole token family is revoked; sign in again), 401 `DEVICE_REVOKED`, 401 `ACCOUNT_INACTIVE`. The app serialises refresh calls (required for correct reuse detection). |
| POST `auth/logout` | anonymous or bearer | `LogoutRequest` → 204 | Revokes the refresh token's family; with a bearer token also every token of the current session. Timeline `Logout`. |
| POST `auth/change-password` | bearer (allowed with restricted token) | `ChangePasswordRequest` → 204 | Refuses with 423 `ACCOUNT_LOCKED` while the account is locked (no guessing, L-02); otherwise verifies the current password (wrong ⇒ 400 `INVALID_CREDENTIALS`, counts towards lockout). Rate limit per employee. Policy: `PasswordMinLength` (≥ 8), upper, lower, digit, special, must not contain the employee code, must not equal the current or any of the last 5 passwords (`AppPasswordHistory`) ⇒ 400 `PASSWORD_POLICY` with `errors.newPassword[]`. On success: Argon2id rehash, `MustChangePassword=0`, `PasswordExpiresUtc` from `PasswordExpiryDays`, new `SecurityStamp`, history row, **all other sessions revoked**, audit log. The current session continues: call `auth/refresh` to obtain an unrestricted access token. |
| POST `auth/forgot-password` | anonymous, auth rate limit | `ForgotPasswordRequest` → **202** `{ "message": "…" }` | Always the same 202 body (no account enumeration). Creates `AppPasswordResetRequest` (Pending, max one per code per 24 h; unknown codes are stored with `EmployeeID NULL`) + `AppSecurityEvent PASSWORD_RESET_REQUESTED`. An administrator resets the password in the portal. |
| POST `auth/register-device` | bearer (allowed with restricted token) | `RegisterDeviceRequest` → `RegisterDeviceResponse` | Applies the same device rules as login to `Device.DeviceId` for the caller; updates hardware/app info/push token of an existing device. |
| GET `auth/me` | bearer (allowed with restricted token) | → `EmployeeProfileDto` | Roles, permissions, reporting locations (geofences), allowed attendance categories (none configured ⇒ all categories), `HasReferencePhoto`. |

### 2.1 Login algorithm (ARCHITECTURE §7)
1. Unknown code / no credential ⇒ an Argon2 verification against a dummy hash is still performed (same timing), `usp_AppLoginAudit_Insert(Result 1)`, 401.
2. Locked (`LockoutEndUtc > now`) ⇒ audit (2, with the lock end), dummy hash, **401 `INVALID_CREDENTIALS`** (the lock is not revealed).
3. Wrong password ⇒ `usp_AppEmployee_RecordFailedLogin` (counts, locks at `MaxFailedLogins` for `LockoutMinutes`, writes audit + `ACCOUNT_LOCKED` event) ⇒ 401.
4. Inactive / not `IsMobileUser` ⇒ audit (3), 403.
5. Device rules (`DevicePolicy`): a `DeviceID` is bound to one employee. First device ever + `AutoApproveFirstDevice` ⇒ Approved. With `SingleDeviceRestriction`, once `MaxDevicesPerEmployee` approved devices exist a new device is stored as **PendingApproval** and login answers `DEVICE_LIMIT_REACHED`; replacement devices after a revocation also wait for approval. Without restriction any device is approved. Registrations are audited.
6. `usp_AppEmployee_RecordSuccessfulLogin` with Result 0 / 7 (PasswordExpired) / 8 (MustChangePassword); Argon2 parameters are upgraded transparently when outdated.
7. Refresh token: 256-bit random, only the **lower-case hex SHA-256** (`CHAR(64)`) is stored via `usp_AppRefreshToken_Issue` (`RefreshTokenDays`). Access token claims: `sub, emp_id, emp_code, name, dev_id, sid, scope_data (broadest role scope), dept_id, role[], perm[]` (+ `pwd_chg`).
8. `OfflineUntilUtc = now + OfflineLoginExpiryHours` (a temporary/expired password grants **no** offline window: `OfflineUntilUtc = now`). Timeline `Login`.

## 3. Ingestion (idempotent, rate-limited, every call recorded in `AppSyncAudit`)

| Method & route | Policy | Request → Response | Behaviour |
|---|---|---|---|
| POST `attendance` | bearer | `AttendanceSubmitRequest` → `SubmitResult` | Validation (enums, times within −120 days…+24 h, coordinates valid and ≠ (0,0), accuracy/speed/heading ranges, evidence kinds = AttendanceSelfie, SHA-256 hex, sizes). Category must be one of the employee's allowed categories (if configured); reporting location must exist. `BlockMockLocation` + fix marked mock ⇒ **422 `MOCK_LOCATION_BLOCKED`** (security event + alert); `BlockRootedDevices` + root ⇒ 403. Stores `AttendanceDateLocal` (TimeZoneId), GeoFix, signals, clock skew, geofence distance/inside, declared evidence (`AppEvidence`, `ReceivedUtc NULL`), rule results, timeline. |
| POST `duty/start` | bearer | `DutyStartRequest` → `SubmitResult` | Optional `Evidence` (DutyStartSelfie, owner DutySession). `RequireDutyStartSelfie=true` without selfie ⇒ accepted with `SELFIE_MISSING` flag. **Overlap**: with `AllowConcurrentDutySessions=false` another active session ⇒ **409 `DUTY_ALREADY_ACTIVE`** (`extensions.activeDutySessionId`) — unless that session started on an earlier local date: it is closed server-side (`ServerForced`) and the new start is accepted (warning `PREVIOUS_DUTY_AUTO_CLOSED`). |
| POST `duty/end` | bearer | `DutyEndRequest` → `SubmitResult` | Unknown session ⇒ **409 `NO_ACTIVE_DUTY`**: the start record has not reached the server yet — the app keeps the end in its outbox and retries after the start was uploaded (outbox order). Already ended / auto-closed ⇒ 200 `alreadyExisted: true` (device end details are filled in if the server had auto-closed it). End before start ⇒ 400. |
| POST `tracking/gps-batch` | bearer | `GpsBatchRequest` (≤ 1000 points) → `GpsBatchResponse` | TVP → `usp_AppEmployeeGPSLog_InsertBatch` (`DeviceClockUtc` from `X-Device-Clock-Utc`). Duplicates are skipped, **older points never overwrite a newer last location**, `AcceptedIds` = every id the server now holds (mark synced), `RejectedIds` = invalid points (absurd time, NaN, (0,0), location without coordinates, id of another employee). Batch id used by another employee ⇒ 409; device not registered to the employee ⇒ 403. |
| POST `visits` | bearer | `VisitCreateRequest` → `SubmitResult` | Visit type/purpose must be active; `AssignmentId` must be the caller's assignment (linked to the visit). Status Pending. |
| POST `visits/{visitId}/check-in` | bearer | `VisitCheckInRequest` → `SubmitResult` | Unknown visit ⇒ 404 (upload the create first); repeat ⇒ `alreadyExisted`. Mock blocking as attendance. Status InProgress, assignment InProgress, distance to planned/assignment/party location, preliminary rule pass, timeline. |
| POST `visits/{visitId}/activity` | bearer | `VisitActivityRequest` → `SubmitResult` (Id = ActivityId) | Idempotent on ActivityId; checklist rows (unique item text), extra evidence. |
| POST `visits/{visitId}/check-out` | bearer | `VisitCheckOutRequest` → `SubmitResult` | Requires check-in (else 409). Completed, follow-up row when `FollowUpRequired`, full `VisitRules` pass; `UnderVerification` once all visit evidence is uploaded. |
| POST `fuel` | bearer | `FuelSubmitRequest` → `SubmitResult` | Final values parsed strictly (odometer whole km, rate 2 dp, quantity 3 dp, amount 2 dp, all > 0). Corrections need a reason when `RequireCorrectionReason`. Stores **detected and final** values per field, device OCR rows (`AppFuelOCRResult`, Source Device, agreement flag), every correction (`AppFuelCorrectionAudit`, stage Device), vehicle resolution (normalised registration, else `VehicleId`), previous accepted refill, distance since last, efficiency (km per unit of the previous fill), computed amount/difference, nearest known station; hours since last refill in the `REFILL_INTERVAL` result. Rules: `FuelFraudRules` (rate×qty, duplicate bill — any employee, odometer rollback, refuel frequency, capacity, efficiency, unauthorized/unknown vehicle, fuel type, image reuse, station distance, manual corrections). |
| POST `fuel/{id}/receipt` | bearer | `FuelReceiptAttachRequest` → `SubmitResult` | Deferred receipt (FuelReceiptPhoto / FuelReceiptPdf). Same employee only; idempotent on evidence ids. Updates bill number (detected/final, correction audit), station, bill date; re-runs all fuel rules (duplicate receipt with the new bill number). **Late receipts are accepted** (data is never lost) but flagged `RECEIPT_LATE` when attached after `AllowDelayedReceiptHours`. Re-opens the transaction for verification unless a reviewer already decided. |
| PUT `evidence/{evidenceId}` | bearer | multipart → `EvidenceUploadResult` | See §4. |
| POST `evidence/status` | bearer | `EvidenceStatusRequest` (≤ 500 ids) → `EvidenceStatusResponse` | Ids of the caller's evidence the server already holds. |
| POST `sync/heartbeat` | bearer | `DeviceHeartbeatRequest` → `DeviceHeartbeatResponse` | `DeviceId` must be the token's device. Stores diagnostics (pending counts, storage, last sync/error, permissions, battery-optimisation, signals, clock skew). `ForceLogout` when the session has no live refresh token (revoked by admin/password change) or the device is not approved; `UpdateAvailable` when a published release has a higher version code than the device's `AppBuild`. |

### Supervisor / reviewer actions
| Method & route | Policy | Request → Response | Behaviour |
|---|---|---|---|
| POST `visits/plan` | `perm:visit.plan` + scope | `VisitPlanRequest` → `SubmitResult` | Assigned employee must be in the caller's scope and active; idempotent on AssignmentId; notification to the employee; audit. `PlannedTimeLocal` "HH:mm". |
| POST `visits/{visitId}/approve` | `perm:visit.approve` + scope | `ReviewDecisionRequest` → `SubmitResult` | Decision 2/3/4, remark ≥ 3 chars. Own records cannot be reviewed (403). `AppVisitApproval` + `AppApprovalHistory` + audit + notification. |
| POST `attendance/{id}/verify` | `perm:attendance.verify` + scope | same | as above |
| POST `fuel/{id}/verify` | `perm:fuel.verify` + scope | same | + open `AppFuelFraudAlert`s resolved on Verified/Rejected; Verified updates the vehicle's `LastAcceptedOdometerKm` (never backwards). |

## 4. Evidence upload — `PUT api/v1/evidence/{evidenceId}`
`multipart/form-data`, file field **`file`**, fields **`ownerType`, `ownerId`, `kind`, `sha256`, `capturedUtc`** (camelCase; matched case-insensitively; enums as numbers or names).
1. The id must have been **declared by a transaction of the same employee** (else 404 `EVIDENCE_NOT_DECLARED`); ownerType/ownerId/kind must match the declaration (400) and `sha256` must equal the declared hash (400 `EVIDENCE_HASH_MISMATCH`).
2. Already received ⇒ 200 `alreadyExisted: true` (idempotent).
3. Body read with a hard cap ⇒ 413 `EVIDENCE_TOO_LARGE`.
4. SHA-256 of the **received bytes** must equal the declared hash ⇒ else 400 `EVIDENCE_HASH_MISMATCH` (`extensions.receivedSha256`), attempt + error recorded on the evidence row.
5. Real type from magic bytes (never extension/Content-Type): photos/selfies JPEG/PNG only; `FuelReceiptPdf` PDF only and **no JavaScript/launch/embedded files**; `VisitDocument` image or safe PDF; `VisitVoiceNote` m4a. Images are fully decoded (`ImageAnalyzer.Inspect`, undecodable/too small/too large ⇒ rejected) to compute dHash, width/height, sharpness/brightness. Violations ⇒ 400 `EVIDENCE_INVALID_FILE` + `AppSecurityEvent EVIDENCE_REJECTED`.
6. Optional antivirus (`Api:AvScannerPath` = `MpCmdRun.exe`): infected ⇒ 400 + critical security event; scanner error ⇒ accepted with `AvScanStatus=3` (or 503 when `Api:AvScanFailClosed`).
7. The **original bytes** are preserved (they are what the hash refers to) under `{root}\yyyy\MM\{Kind}\{evidenceId}.{ext}` (GUID names, outside wwwroot); the write is re-hashed and verified.
8. `AppEvidence` gets `ReceivedUtc, StoredSha256, StoredSizeBytes, StoragePath, ContentType, ImageWidth/Height, PerceptualHash, AvScanStatus, DuplicateOfEvidenceID` (byte-identical evidence of another owner). Fuel receipts set `ReceiptReceivedUtc`.
9. `ownerComplete` = no declared evidence of the owner is missing; the owner moves **Received → UnderVerification** (visits only after check-out) and the verification worker picks it up.

## 5. Reads
| Method & route | Policy | Response | Notes |
|---|---|---|---|
| GET `attendance/mine?fromUtc&toUtc` | bearer | `AttendanceDto[]` (plain array) | default last 31 days, max 92 |
| GET `duty/current` | bearer | `DutySessionDto` or **204** | 204 = not on duty |
| GET `tracking/status` | bearer | `LiveLocationDto` (self) | `LiveStatusCalculator` with interval, `StaleLocationFactor`, `OfflineAfterMinutes` |
| GET `tracking/latest?departmentId&onDutyOnly` | `perm:tracking.view.live` + scope | `LiveLocationDto[]` | from `vw_AppLiveLocation`; access logged |
| GET `tracking/route?employeeId&fromUtc&toUtc` | own: bearer; others: `tracking.view.history` + scope | `RouteResponse` | `RouteAnalyzer`, gap threshold = `GPSUpdateIntervalSeconds × GpsGapFactor`, never extended into the future, max 31 days; access logged |
| GET `visits/mine?fromUtc&toUtc` | bearer | `VisitDto[]` | |
| GET `visits/assigned` | bearer | `VisitAssignmentDto[]` | open assignments from the last 7 days + all future ones |
| GET `visits/{visitId}` | owner, or `visit.view` + scope | `VisitDto` | access logged for others |
| GET `visits/masters` | bearer | `VisitMastersDto` | active types and purposes |
| GET `fuel/mine?fromUtc&toUtc` | bearer | `FuelTransactionDto[]` | incl. `ReceiptPending` (deferred and no receipt received) and `ReceiptDueUtc` (capture + `AllowDelayedReceiptHours`) |
| GET `fuel/vehicles` | bearer | `VehicleDto[]` | vehicles currently assigned to the caller |
| GET `fuel/vehicles/{vehicleId}/last-odometer` | assigned (last 30 days) or `fuel.view` | **plain JSON number** or **204** | latest non-rejected entry, else `LastAcceptedOdometerKm` |
| GET `fuel/alerts?openOnly=true&take=200` | `perm:fuel.view` + scope | `FraudAlertDto[]` | |
| POST `sync/status` | bearer | `SyncStatusResponse` | ≤ 500 items; records of other employees are reported as `exists: false` |
| GET `settings?knownVersion=` | bearer | `SettingsResponse` | effective Global→Department→Employee values of **employee-visible** settings; `notModified: true` (no values) when `knownVersion` is current |
| GET `settings/company` | anonymous | `CompanyProfileDto` | `Cache-Control: public, max-age=300` |
| GET `settings/company/logo` | anonymous | image | from evidence store (`AppCompanyProfile.LogoPath`), ETag = SHA-256, 1 day cache; 404 when none |
| GET `app/latest?platform=android&versionCode=` | bearer (anonymous if `AppUpdate:AllowAnonymousDownload`) | `LatestAppResponse` | `UpdateRequired` when below `MinSupportedVersionCode` or mandatory; `Release.DownloadPath` is the **API route** `api/v1/app/download/{releaseId}` (never a storage path) |
| GET `app/download/{releaseId}` | same | `application/vnd.android.package-archive` | streamed, range requests, `ETag`/`X-Content-SHA256` = SHA-256 the app must verify |
| GET `activity?employeeId&dateLocal` | own, or `tracking.view.history` + scope | `ActivityEventDto[]` | one local day of `AppActivityTimeline` |
| GET `notifications?unreadOnly&take` | bearer | `NotificationDto[]` | |
| POST `notifications/{id}/read` | bearer | 204 / 404 | own notifications only |
| GET `reports/{reportCode}?format=json|csv&…` | `perm:report.view` (csv: `report.export`) | JSON `{ reportCode, generatedUtc, columns, rows }` or CSV (UTF-8 BOM, formula-injection safe) | codes: `daily-attendance` (dateLocal, departmentId), `missing-attendance`, `dashboard-kpis`, `fuel-by-vehicle` (fromLocal, toLocal, vehicleId, departmentId), `visit-summary` (+employeeId), `gps-gaps` (employeeId, fromUtc, toUtc, gapSeconds), `sync-health` (onlyProblems, departmentId). Row keys are the SQL column names (PascalCase). Non-`all` scopes are forced to the caller's department; `team`/`self` rows with `EmployeeID` are filtered. **Excel/PDF exports are provided by the Admin portal** (`format=xlsx|pdf` ⇒ 400). |
| GET `/health` | anonymous | `{ status, checks: { database, evidence-store, ollama } }` | database/evidence failures ⇒ Unhealthy (503); Ollama unreachable ⇒ **Degraded** (200) |

## 6. Mobile-app assumptions honoured (coordinated with the MAUI team)
* `auth/refresh` returns a full `LoginResponse` (tokens, expiries, `OfflineUntilUtc`, `SettingsVersion`, `ServerTimeUtc`, `Employee`).
* `fuel/vehicles/{id}/last-odometer` returns a plain number (or 204).
* `visits/mine`, `visits/assigned`, `attendance/mine`, `fuel/mine`, `fuel/vehicles`, `notifications` return plain JSON arrays (not `PagedResult`).
* Evidence form fields are camelCase and bound case-insensitively; enums as numbers.
* The app serialises refresh calls, so a parallel refresh never triggers reuse detection.

## 7. Examples
```http
POST /api/v1/attendance
Authorization: Bearer eyJ…
X-Device-Clock-Utc: 2026-11-18T04:31:07.120Z
Content-Type: application/json

{ "attendanceId": "0b6c…", "attendanceType": 1, "category": 1, "reportingLocationId": 3,
  "deviceCaptureTimeUtc": "2026-11-18T04:31:05Z",
  "location": { "latitude": 28.6139, "longitude": 77.209, "accuracyMeters": 9.5, "fixTimeUtc": "2026-11-18T04:31:04Z", "provider": "fused", "isMock": false },
  "signals": { "autoTimeEnabled": true, "batteryPercent": 81 }, "capturedOffline": false, "settingsVersion": 7,
  "evidence": [ { "evidenceId": "5d1e…", "kind": 1, "sha256": "9f86d0…", "sizeBytes": 183422, "contentType": "image/jpeg", "capturedUtc": "2026-11-18T04:31:02Z", "facesDetected": 1 } ] }

200 OK
{ "id": "0b6c…", "alreadyExisted": false, "status": 0, "serverReceivedUtc": "2026-11-18T04:31:07.410Z",
  "missingEvidenceIds": [ "5d1e…" ], "warnings": [] }
```
```http
PUT /api/v1/evidence/5d1e…   (multipart: ownerType=1, ownerId=0b6c…, kind=1, sha256=9f86d0…, capturedUtc=…, file=@selfie.jpg)
200 OK  { "evidenceId": "5d1e…", "alreadyExisted": false, "sha256": "9f86d0…", "ownerComplete": true }
```
```json
503 Service Unavailable   Retry-After: 30
{ "type": "https://httpstatuses.io/503", "title": "Service unavailable", "status": 503,
  "detail": "The database is temporarily unavailable. Your data is safe on the device; it will be sent again automatically.",
  "code": "DATABASE_UNAVAILABLE", "correlationId": "9c0d…" }
```

## 8. Configuration & IIS deployment
`appsettings.json` contains **no secrets** (empty placeholders). Provide values with environment variables (IIS: application pool / `web.config` `<environmentVariables>`, or machine-level) — `__` separates sections:

| Variable | Meaning |
|---|---|
| `Database__ConnectionString` | e.g. `Server=SQLHOST;Database=OrientFieldForce;User ID=orient_api;Password=…;Encrypt=true;TrustServerCertificate=false` (or Integrated Security with the app-pool identity / gMSA mapped to `orient_app_role`) |
| `Jwt__SigningKey` | Base64 of ≥ 32 random bytes (PowerShell: `$b = New-Object byte[] 32; [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($b); [Convert]::ToBase64String($b)`); same key on every API node |
| `EvidenceStorage__RootPath` | e.g. `D:\OrientData\Evidence` (outside wwwroot; app-pool identity needs Modify) |
| `Ollama__BaseUrl`, `Ollama__Enabled` | in-house vision server (used by health and, mainly, by Workers) |
| `Api__AvScannerPath` | `C:\Program Files\Windows Defender\MpCmdRun.exe` to enable AV scanning |
| `Api__EnableSwagger` | `true` to expose Swagger in production (default off) |
| `AppUpdate__AllowAnonymousDownload` | `true` to allow update checks/downloads without sign-in |
| `RateLimiting__AuthPermitPerMinute`, `RateLimiting__IngestBurst`, `RateLimiting__IngestTokensPerMinute` | limits |
| `Cors__AllowedOrigins__0` | only if a browser client must call the API (the mobile app needs none) |
| `ForwardedHeaders__KnownProxies__0` | IP of a reverse proxy in front of IIS (IIS in-process needs none) |
| `Logging__File__Path` | e.g. `D:\OrientData\Logs\Api` (JSON lines, daily rolling, 31 files) |
| `Organisation__TimeZoneId` | default `India Standard Time` |

IIS: install the .NET 10 Hosting Bundle, app pool *No Managed Code*, publish with `dotnet publish src/Orient.API -c Release`, HTTPS binding with the company certificate (HSTS + HTTPS redirection are on outside Development). Set `<requestLimits maxAllowedContentLength="23068672" />` in `web.config` (`system.webServer/security/requestFiltering`) so IIS lets evidence uploads (21 MB) through; the API itself still enforces 12 MB elsewhere. Development: `dotnet user-secrets set Jwt:SigningKey <base64>` in `src/Orient.API`; dev DB `OrientFieldForce_ApiDev` on `(localdb)\OrientSql2014`, evidence root `C:\OrientData\Evidence-dev` (appsettings.Development.json).

## 9. Enterprise modules (docs/ENTERPRISE_MODULES_DESIGN.md)

All routes under `api/v1`, bearer + approved device. Every action carries `[RequirePermission]` (current DB permissions) and, where it changes state or reads sensitive data, `[AuditEvent]` (AppAuditEvent Success / Failure / Denied; services write the richer business events). Errors: RFC 7807 as in §1.

### 9.1 Permissions on the existing mobile endpoints (design §8)
| Endpoint | Permission (any of) |
|---|---|
| POST `attendance` | `attendance.mark` |
| GET `attendance/mine` | `attendance.history`, `attendance.mark` |
| POST `duty/start` / `duty/end` | `duty.start` / `duty.end` |
| GET `duty/current` | `duty.start`, `duty.end`, `duty.history` |
| POST `tracking/gps-batch` | `duty.start` (tracking happens only on duty) |
| GET `tracking/status` | `tracking.own`, `duty.start`, `duty.end` |
| GET `tracking/route` | own: `tracking.own`; others: `tracking.view.history` + scope, or `tracking.view.all` |
| GET `tracking/latest` | `tracking.view.live` (+ scope) or `tracking.view.all` |
| POST `visits` / `check-in` / `activity` / `check-out` | `visit.create` / `visit.checkin` / `visit.checkin` / `visit.checkout` |
| GET `visits/mine`, `visits/assigned` | `visit.own`, `visit.create` |
| GET `visits/{id}` | `visit.own`, `visit.create`, `visit.view` (others: `visit.view` + scope) |
| GET `visits/masters` | `visit.own`, `visit.create`, `visit.plan` |
| POST `fuel`, `fuel/{id}/receipt` | `fuel.create` |
| GET `fuel/mine`, `fuel/vehicles` | `fuel.own`, `fuel.create` |
| GET `fuel/vehicles/{id}/last-odometer` | `fuel.own`, `fuel.create`, `fuel.view` |
| PUT `evidence/{id}` | permission of the owner module: Attendance `attendance.mark`; DutySession `duty.start`/`duty.end`; Visit `visit.create`/`visit.checkin`/`visit.checkout`; Fuel `fuel.create` (checked after the form is read ⇒ 403 + Denied audit) |
| unchanged | verify/approve/plan/alerts/reports keep their existing codes; settings, notifications, sync, evidence/status, auth/* need only a signed-in device |
`sync/heartbeat` and `sync/status` responses carry `accessVersion`; when it differs from the app's snapshot the app re-downloads `access/me`.

### 9.2 Access control
| Method & route | Permission | Request → Response | Notes / errors |
|---|---|---|---|
| GET `access/me` | signed-in device | → `MyAccessResponse` | Current permissions, data scope, menu (`MenuMap`; badges for `inbox` unread and `leave_approvals` pending), `validUntilUtc = now + OfflinePermissionValidityHours`, `permissionsHash`. Upserts `AppDevicePermissionSnapshot`. |
| GET `access/users/{employeeId}` | `access.manage` + target in scope | → `UserAccessDto` | roles, overrides (incl. expired), scope override + assignments, per-code matrix (inherited / override / effective). 403 outside scope, 404 unknown. |
| PUT `access/users/{employeeId}` | `access.manage` | `UpdateUserAccessRequest` → `UpdateUserAccessResult` | `reason` mandatory (3–500). Null collection = unchanged. **H-01:** target in scope; only a SuperAdmin changes a SuperAdmin or (un)assigns the SuperAdmin role; grants (G overrides and newly assigned roles) only of codes the caller holds (403, `extensions.notGrantable`); no deny of `access.manage`/`role.manage` to oneself (403) or to the last active SuperAdmin (409); scope override not broader than the caller's; extra departments/units only by `all`-scope callers; `expectedAccessVersion` mismatch ⇒ 409 (`extensions.accessVersion`). Effects: `usp_AppAccess_Touch`, cache evicted, AppAuditEvent `Access/UserAccessChanged` (old/new permission sets, roles, overrides, scope; metadata: reason, user agent, gained/lost), AlertType 24 when sensitive codes are gained. |
| GET `access/roles` | `access.manage` or `role.manage` | → `AccessRolesResponse` | roles with permissions + catalogue (`PermissionRegistry`). |
| PUT `access/roles/{roleId}/permissions` | `role.manage` | `UpdateRolePermissionsRequest` → `RoleDto` | replaces the set; reason mandatory; only codes the caller holds may be added (SuperAdmin exempt); SuperAdmin role only by a SuperAdmin and never without `access.manage`/`role.manage` (409); no removal of `role.manage` from a role the caller holds. `usp_AppAccess_Touch @RoleID`, whole cache evicted, audited. |
| GET `access/audit?employeeId=&from=&to=` | `access.manage` | → `AccessAuditEntryDto[]` | Successful changes (latest 500, default last 90 days). **"AppPermissionAudit" ≡ AppAuditEvent (Module `Access`)** — no separate table exists. |

### 9.3 Leave
| Method & route | Permission | Request → Response | Notes / errors |
|---|---|---|---|
| GET `leave/masters` | `leave.apply`/`leave.own` | → `LeaveMastersResponse` | identity from the server; purposes with `RequiresEligibility` only when `AppLeaveEligibility.IsEligible`; holidays (dept/unit) next 400 days; policies; settings. |
| POST `leave` | `leave.apply` | `LeaveSubmitRequest` → `LeaveSubmitResult` | Idempotent by `leaveRequestId` (other employee's id ⇒ 409). Server re-validation (`LeaveRules`/`LeaveCalculator`) against the DB (overlaps with own Pending/Approved/Clarification, monthly short-leave limit, holidays, type policy, backdating); per-employee app lock. Balance checked only when `LeaveBalanceValidationEnabled` and an `AppLeaveBalance` row exists (`LEAVE_INSUFFICIENT_BALANCE`). Validation ⇒ **400 `VALIDATION_FAILED`** with `errors` keyed by leave code (e.g. `SHORT_LEAVE_TOO_LONG`, `LEAVE_OVERLAP`) and `extensions.leaveErrors[{code,message}]`. Manager/department at submit stored; `RequiredLevels` = `LeaveApprovalLevels` limited to levels with a resolvable approver; level-1 approver notified (AppNotification + push). Warning `NO_APPROVER_CONFIGURED` ⇒ only `leave.admin` can decide. |
| GET `leave/mine?from=&to=` | `leave.own`/`leave.apply` | → `LeaveRequestDto[]` (plain array) | |
| GET `leave/{id}` | owner; or `leave.view.team`/`leave.approve.team`/`leave.admin` + scope | → `LeaveRequestDto` | others ⇒ 404. Restricted (medical) attachments listed only to the owner and `leave.admin`. Access logged. |
| POST `leave/{id}/withdraw` | `leave.withdraw`, owner | `LeaveWithdrawRequest` → `LeaveActionResult` | Pending/Clarification, or Approved with From in the future and `AllowWithdrawApproved` (ledger `Reversal`). Already cancelled ⇒ `alreadyProcessed`. Else 409. |
| POST `leave/{id}/respond` | `leave.apply`/`leave.own`, owner | `LeaveRespondRequest` → `LeaveActionResult` | remarks 3–1000; back to PendingApproval at the same level; approver notified; replay ⇒ `alreadyProcessed`. |
| POST `leave/{id}/attachments` | `leave.apply`, owner | multipart: `file` + `attachmentId`, `fileName`, `contentType`, `sha256`, `sizeBytes` → `LeaveAttachmentDto` | ≤ 10 MB; SHA-256 of received bytes must match (400 `EVIDENCE_HASH_MISMATCH`); real type by magic bytes: JPEG/PNG (decoded) or PDF without active content (400 `EVIDENCE_INVALID_FILE` + security event); AV as evidence; purpose must allow attachments; medical ⇒ `Restricted`. Idempotent by `attachmentId`. Stored under the evidence root `leave/yyyy/MM/`. Audit never contains content (nor the file name). |
| GET `leave/approvals` | `leave.approve.team` or `leave.admin` | → `LeaveRequestDto[]` (plain array) | approver of the current level (explicit `AppLeaveApprovalHierarchy` employee → department → default, else n-th manager above `ManagerAtSubmit`) and in scope; `leave.admin`: all pending in scope. |
| POST `leave/{id}/decision` | `leave.approve.team` or `leave.admin` | `LeaveDecisionRequest` → `LeaveActionResult` | Idempotent by `decisionIntentId` (other request/approver ⇒ 409). Approver of the current level + `leave.approve.team` + in scope, or `leave.admin` (Approve/Reject mapped to HR override, audited as such). Own request ⇒ 403; out of scope ⇒ 404; not the current approver ⇒ 403; not pending ⇒ 409; second decision on the same level ⇒ 409. Reject/Clarify/override need remarks (400). UPDLOCK on the request. Final approval debits the ledger once per year (filtered unique index) for balance-tracking types. AppLeaveApproval + AppLeaveAudit + AppAuditEvent + notifications. |
| GET `leave/balance?year=` | `leave.own`/`leave.apply` | → `LeaveBalanceResponse` | balance-tracking types; no `AppLeaveBalance` row ⇒ `opening`/`used`/`available` **null** (never invented). |
| GET `leave/team?from=&to=` | `leave.view.team` | → `LeaveRequestDto[]` | active requests of employees in scope (no attachments); access logged. |

### 9.4 Salary slips
| Method & route | Permission | Request → Response | Notes / errors |
|---|---|---|---|
| POST `salary-slips/verify` | `salaryslip.own` | `SalarySlipVerifyRequest` → `SalarySlipVerifyResponse` (`Cache-Control: no-store`) | Employee from the token only. Card number (case/separator-insensitive, constant-time), DOB, DOJ vs `AppEmployee`. **Failures and lockout are HTTP 200** `{verified:false, message:"The details do not match our records.", lockedUntilUtc}`; lockout after `SalarySlipMaxVerificationAttempts` failures within `SalarySlipLockoutMinutes` (AlertType 23 when reached). Every attempt in `AppSalarySlipVerificationAudit` + AppAuditEvent **without any submitted value**. Success ⇒ 256-bit grant (base64url, 43 chars), only SHA-256 stored, bound to employee + device + session, `SalarySlipVerificationExpiryMinutes`; older grants of the device revoked. Per-employee rate limit. 400 when fields are missing. |
| GET `salary-slips` | `salaryslip.own` | header `X-SalarySlip-Grant` → `SalarySlipListResponse` | Missing/expired/foreign grant (when `SalarySlipVerificationRequired`) ⇒ **403 `SALARYSLIP_GRANT_REQUIRED`** (never 401). Available slips of the current month and the previous `SalarySlipHistoryMonths` months, newest first. `AppSalarySlipAccessAudit` List. |
| GET `salary-slips/{id}/pdf?disposition=inline\|attachment` | `salaryslip.own` (+ `salaryslip.download` and `SalarySlipDownloadEnabled` for attachment, else 403 / 403 `DOWNLOAD_DISABLED`) | grant header → `application/pdf` | Not the caller's slip (or unknown) ⇒ **404** + access audit `Denied` + AppAuditEvent `PdfDenied`; ≥ 3 denials in 24 h ⇒ AlertType 23. Path canonicalised under `SalarySlipStorage:RootPath`; missing file or SHA-256 mismatch ⇒ **409 `FILE_DAMAGED`**, `FileStatus = 3`, AlertType 23. `Cache-Control: no-store`, `X-Content-SHA256`. |
`SalarySlipStorage:RootPath` empty ⇒ list/pdf answer **503 `FEATURE_UNAVAILABLE`** (verify still works). Import and the missing-slips report are portal functions (`SalarySlipImportService`).

### 9.5 Broadcasts
| Method & route | Permission | Request → Response | Notes / errors |
|---|---|---|---|
| GET `broadcasts/meta` | any `broadcast.create.*` | → `BroadcastMetaResponse` | categories; allowed target kinds (`create.all`: all kinds; `create.dept`: Departments, Units, Employees, Groups; `create.team`: Employees, Groups); selectable items within the sender's scope; `canSchedule`. |
| POST `broadcasts` | any `broadcast.create.*` | `BroadcastCreateRequest` (JSON, or multipart with field `request` + optional `file`) → `BroadcastCreateResult` | Idempotent by `broadcastId` (another sender ⇒ 409). Recipients resolved server-side (active employees, sender excluded): `create.all` everyone; `create.dept` own + assigned departments/units; `create.team` reporting hierarchy. **Any target outside ⇒ 403** (`extensions.outsideScope`, Denied audit), nothing stored. Unknown/inactive employee ids ⇒ 400. `scheduledUtc` > now + 1 min needs `broadcast.schedule` and `BroadcastAllowScheduling` (403); ≤ 90 days. Emergency ⇒ ack required. Attachment (portal): JPEG/PNG/safe PDF ≤ 10 MB. Immediate ⇒ Status Sent + recipients; push via the Workers. |
| GET `broadcasts/inbox?since=` | `broadcast.view` | → `BroadcastInboxResponse` | returned items are marked `DeliveredToApp` (one row per recipient). |
| POST `broadcasts/{id}/read` | `broadcast.view`, recipient | `BroadcastReadRequest` → 204 | idempotent (one receipt); non-recipient ⇒ 404. |
| POST `broadcasts/{id}/ack` | `broadcast.view`, recipient | `BroadcastAckRequest` → 204 | idempotent by recipient and by `ackId` (an `ackId` used by someone else ⇒ 409). Device time kept as reported (delayed/offline acks accepted, also after expiry); server time stored separately. |
| GET `broadcasts/{id}/attachment` | recipient with `broadcast.view`, the sender, or `broadcast.admin` | file | others ⇒ 404. |
| GET `broadcasts/sent?take=` | `broadcast.reports` | → `BroadcastSentItemDto[]` (plain array) | own broadcasts (all with `broadcast.admin`). Counts: recipients, acceptedByProvider (**not** delivery), delivered (fetched by the app), read, acknowledged, failed (push retries exhausted / invalid token, not delivered), pending. |
| GET `broadcasts/{id}/report` | `broadcast.reports` | → `BroadcastReportResponse` | sender or `broadcast.admin`, else 404. |
| POST `devices/push-token` | signed-in device | `PushTokenRequest` → 204 | FCM token ≤ 512 chars for the session's device. |

### 9.6 Device security and central audit
| Method & route | Permission | Request → Response | Notes |
|---|---|---|---|
| POST `security/device-events` | `mobile.use` | `DeviceEventsRequest` (≤ 500 items) → `EventIngestResponse` | per item `accepted` / `duplicate` / `rejected` (code + message); idempotent on `eventId`; another employee's id ⇒ rejected `CONFLICT`; unknown type, absurd time (> now+1 d or < now−120 d), invalid coordinates ⇒ rejected. Employee/device from the token. `DeviceIntegrityRequired` + root/tamper/debugger/integrity-failed indicator ⇒ AlertType 18 (indicator, not proof). |
| POST `security/audit-events` | `mobile.use` | `AuditEventsRequest` (≤ 500) → `EventIngestResponse` | `usp_AppAuditEvent_Insert` with EventUUID = `eventId` (idempotent), `offlineEventFlag`, device time, server receipt time; metadata redacted (`AuditRedactor`); categories Device/Business/Security only. |
| GET `security/status` | signed-in device | → `SecurityStatusResponse` | settings, device status, current `accessVersion`. |
| GET `security/alerts?openOnly=&employeeId=&take=` | `security.alerts` | → `SecurityAlertDto[]` | AppAlert types 2, 4, 15, 18–24 of employees in scope, **never about the caller** (M-04). |
| POST `security/alerts/{id}/resolve` | `security.alerts` | `ResolveAlertRequest` → `SecurityAlertDto` | to Acknowledged/Resolved/Dismissed; remarks required except for Acknowledged; alert about oneself ⇒ 403; out of scope ⇒ 404; closed ⇒ 409. `AppAlertResolution` row + AppAuditEvent. |
GPS batches are analysed server-side (`LocationIntegrityAnalyzer`): findings ⇒ `AppGPSIntegrityEvent` Source `S` (deterministic ids, re-sent batches never duplicate), risk ≥ max(Suspicious, `MockLocationRiskThreshold`) ⇒ AlertType 22 (dedup per employee/day) + in-app notice to the manager chain holding `security.alerts`/`tracking.view.live`. A single mock flag is never more than Suspicious.

Central audit coverage: `[AuditEvent]` on every state-changing/sensitive action; Denied from permission policies written by the authorization result handler; service events: login success/failure/lockout/during-lockout, device-of-other-employee/revoked/pending at login, refresh-token reuse, logout, password changed/failed/reset requested, device registered, verified/flagged (+ fuel fraud alert count), leave transitions, salary verification/denied/damaged, broadcasts, access changes, alert resolution. High-volume ingestion (attendance, duty, gps-batch, visits, fuel, evidence, device-events) audits failures/denials only (every call is in `AppSyncAudit`).

### 9.7 Configuration (additions)
| Key | Meaning |
|---|---|
| `Access__PermissionCacheSeconds` | ≤ 30 (default 30); 0 disables the cache |
| `SalarySlipStorage__RootPath` / `__ImportPath` / `__MaxFileBytes` | PDF root (outside wwwroot; empty ⇒ feature unavailable), server import folder (portal), max file size |
| `Push__Fcm__ServiceAccountPath`, `Push__Fcm__ProjectId` | FCM HTTP v1; both set **and** the file present ⇒ `FcmPushSender`, else `NoPushSender` (app pulls). Keep the JSON outside the repository, readable only by the service account. |