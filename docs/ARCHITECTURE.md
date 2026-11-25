# Orient Smart Field Force — Architecture (authoritative)

> Owner: central architect. Every module MUST follow this document. Changes to naming, schema or API contracts are made here first.

## 1. System overview

```
 Android phone (Orient.Mobile, .NET MAUI)                    In-house server 172.16.26.105 (Windows Server / IIS)
 ┌───────────────────────────────────────┐   HTTPS/TLS     ┌───────────────────────────────────────────────────┐
 │ UI (MVVM)  ─ ViewModels ─ Services     │ ─────────────▶ │ Orient.API  (REST, JWT, idempotent ingestion)       │
 │ Encrypted SQLite (SQLCipher) = outbox  │                │ Orient.Admin (MVC portal, cookie auth, SignalR map) │
 │ Encrypted evidence files (AES-GCM)     │                │ Orient.Workers (Windows Service: OCR, fraud, alerts,│
 │ Foreground location service            │                │                 retention, stale-GPS detection)     │
 │ Sync engine (retry/backoff/idempotent) │                │ Evidence store (NTFS folder, outside wwwroot)       │
 └───────────────────────────────────────┘                │ Ollama (qwen2.5vl:7b vision OCR, qwen3:14b text)     │
                                                          └──────────────┬────────────────────────────────────┘
                                                                         │ SqlClient (least-privilege logins)
                                                          ┌──────────────▼──────────────┐
                                                          │ SQL Server 2014: OrientFieldForce │
                                                          │ (+ OrientFieldForceArchive)        │
                                                          └─────────────────────────────┘
```

SQL Server is never reachable from phones or the internet. Phones only talk to Orient.API over HTTPS.

## 2. Technology decisions

| Area | Decision | Reason |
|---|---|---|
| Runtime | .NET 10 (LTS, supported to Nov 2028) | Installed SDK 10.0.403; LTS; MAUI 10 support |
| Mobile | .NET MAUI, Android-first (`net10.0-android`, min API 26) | Same C# skills as backend, shares `Orient.Contracts` DTOs with API (no contract drift); iOS later by adding TFM. Flutter evaluated: better camera/ML Kit plugins, but would duplicate every DTO in Dart, add a second language/toolchain for an in-house team, and gives no capability we cannot reach via Android bindings. **Decision: stay on MAUI.** |
| Data access | Dapper + Microsoft.Data.SqlClient + stored procedures | Full control of SQL 2014-compatible T-SQL. EF Core 8+ emits `OPENJSON` for collection parameters unless forced to compat 120 — rejected to avoid accidental 2016+ syntax |
| Password hashing | Argon2id (Konscious.Security.Cryptography.Argon2), m=64 MiB, t=3, p=2, 16-byte salt, 32-byte hash; encoded `$argon2id$v=19$m=65536,t=3,p=2$salt$hash` | Required by spec; parameters stored with hash for future re-tuning |
| Tokens | JWT access token (HS256 key from secret config, 30 min) + opaque refresh token (256-bit random, SHA-256 hashed in DB, rotation + family revocation on reuse) | OIDC-compatible claim layout; can move to an external IdP later |
| Server images | SkiaSharp (MIT) — decode, strip metadata, re-encode, perceptual hash (dHash) | ImageSharp licence is not free for large companies |
| Exports | ClosedXML (MIT) for Excel, PDFsharp/MigraDoc (MIT) for PDF, CSV hand-written | Licence-safe |
| Maps | Leaflet 1.9 (BSD) with **configurable tile URL**; default in-house tile server URL; OSM public tiles allowed only for development | See §10 |
| AI / OCR | Device: Google ML Kit text recognition (on-device, free) when available. Server: Ollama `qwen2.5vl:7b` vision model at `http://172.16.26.105:11434` (free, in-house, no data leaves the network) | Spec: "AI Verification Free/Offline installed in-house" |
| Live updates | ASP.NET Core SignalR hub in Orient.Admin (authorised groups) + JSON polling fallback | |

## 3. Solution layout

```
OrientSmartFieldForce.sln
src/Orient.Domain          enums, constants (Roles, Permissions, SettingKeys), pure helpers (GeoMath, FuelMath, VehicleNumber)
src/Orient.Contracts       API DTOs + ApiRoutes  (shared by API and Mobile — the API contract)
src/Orient.Application     service interfaces, validation, business rules (fraud rules, verification rules) — no I/O
src/Orient.Infrastructure  Dapper repositories, SQL, password hashing, tokens, evidence storage, Ollama client, image analysis
src/Orient.API             ASP.NET Core Web API (mobile + integration), Swagger
src/Orient.Admin           ASP.NET Core MVC admin portal, SignalR live map, reports/exports
src/Orient.Workers         Worker service (Windows Service): server OCR, fraud scoring, alerts, retention
src/Orient.Database        SQL scripts (Scripts/NNNN_*.sql) + console migration runner
src/Orient.Mobile          .NET MAUI Android app
tests/Orient.Tests.Unit | Orient.Tests.Integration | Orient.Tests.E2E
docs/                      architecture, API, DB, deployment, manuals, SOP, security review
```

## 4. Conventions

* **Tables**: `App` prefix, PascalCase, singular (`AppEmployee`). Columns PascalCase. IDs: `<Entity>ID`.
* **All timestamps UTC**, suffix `Utc`, type `DATETIME2(3)`. Local business dates (IST) are `DATE` columns suffixed `Local` (e.g. `AttendanceDateLocal`), derived server-side from `TimeZoneId` setting.
* **Offline transaction tables** (attendance, duty, visit, fuel, evidence, GPS): primary key is a **client-generated `UNIQUEIDENTIFIER`** (idempotency key), declared `PRIMARY KEY NONCLUSTERED`, plus `RowNo BIGINT IDENTITY` with a `UNIQUE CLUSTERED` index (avoids GUID fragmentation). GPS log: clustered on `GPSLogRowID BIGINT IDENTITY`, unique nonclustered on `GPSEventID`.
* **Masters**: `INT IDENTITY` PK.
* Coordinates `DECIMAL(9,6)`; accuracy/speed/heading `DECIMAL(8,2)`; money `DECIMAL(12,2)`; fuel rate `DECIMAL(9,2)`; quantity `DECIMAL(9,3)`.
* Enum columns `TINYINT`/`SMALLINT` with values from `Orient.Domain/Enums.cs` (never renumber).
* Strings `NVARCHAR` (Hindi support). Hashes `CHAR(64)` lower-case hex, or `BINARY(32)`.
* Stored procedures: `usp_<Table>_<Action>`; views `vw_<Name>`; indexes `IX_<Table>_<Cols>`, unique `UX_`, FKs `FK_<Child>_<Parent>`, defaults `DF_`, checks `CK_`.
* **SQL Server 2014 only**: no `JSON_VALUE/OPENJSON/FOR JSON/STRING_AGG/STRING_SPLIT/CONCAT_WS/TRIM/TRANSLATE/DROP IF EXISTS/CREATE OR ALTER/temporal tables/APPROX_COUNT_DISTINCT`, no `HASHBYTES` input over 8000 bytes. Use `IF OBJECT_ID(...) IS NULL`, `FOR XML PATH('')` for aggregation, table-valued parameters for batches. Scripts are verified on a database set to `COMPATIBILITY_LEVEL = 120` and with a forbidden-keyword lint.
* API: REST under `api/v1`, JSON camelCase, enums as numbers, errors as RFC 7807 ProblemDetails with `extensions.code` = `ErrorCodes.*`.
* C#: file-scoped namespaces, nullable enabled, async all the way, `CancellationToken` on every I/O method.

## 5. Database schema (database `OrientFieldForce`)

Detailed DDL lives in `src/Orient.Database/Scripts`. Summary of tables (★ = high volume):

**Organisation & security**
`AppCompanyProfile` (single row: name, Hindi name, tagline, address, phone, email, website, support contact, logo path/hash) ·
`AppDepartment` · `AppReportingLocation` (lat/lon/radius, type Office/ReportingPlace/Site) · `AppEmployee` (code unique, names EN/HI, department, designation, mobile, email, manager, language, IsFieldEmployee, IsActive, reference photo evidence path) ·
`AppEmployeeLocation` (employee↔reporting location, IsPrimary) · `AppEmployeeAttendanceCategory` ·
`AppUserCredential` (Argon2id hash, MustChangePassword, PasswordChangedUtc, PasswordExpiresUtc, FailedCount, LockoutEndUtc, IsPortalUser) · `AppPasswordHistory` · `AppPasswordResetRequest` ·
`AppRole` (DataScope: all/dept/team/self) · `AppPermission` · `AppRolePermission` · `AppUserRole` ·
`AppDeviceRegistration` (DeviceID GUID PK, status, hardware, app version, last heartbeat diagnostics: pending counts, permissions, battery, last sync) ·
`AppRefreshToken` (hash, family, rotation chain, revocation) · `AppLoginAudit` · `AppSecurityEvent` · `AppDataAccessLog` (who viewed whose location/evidence).

**Attendance & duty**
`AppAttendance` · `AppAttendanceCorrection` · `AppDutySession` (= tracking session; spec's `AppTrackingSession` is a view over it) ·
`AppEvidence` (single table for all photographic/document evidence: OwnerType+OwnerID, Kind, DeclaredSha256, StoredSha256, size, path, ReceivedUtc NULL until binary arrives, quality scores, FacesDetected, PerceptualHash for reuse detection). Views `vw_AppAttendanceEvidence`, `vw_AppVisitEvidence`, `vw_AppFuelEvidence` give the per-module names from the spec. ·
`AppVerificationResult` (rule-level result for any OwnerType: RuleCode, Passed, ScoreContribution, Details, Source Server/AI/Reviewer). View `vw_AppAttendanceVerification`.

**Tracking**
★`AppEmployeeGPSLog` (all spec fields: GPSEventID, EmployeeID, DeviceID, DutySessionID, EventType, Latitude, Longitude, AccuracyMeters, Speed, Heading, Altitude, DeviceCaptureTimeUTC, FixTimeUtc, ServerReceivedTimeUTC, BatteryLevel, ChargingStatus, LocationProvider, MockLocationSignal, SyncStatus, TrackingSettingsVersion, UploadBatchID) ·
`AppEmployeeLastLocation` (one row per employee, upserted only when newer — live map reads this) · `AppGPSUploadBatch` · `AppGeoEvent`.

**Visits**
`AppVisitTypeMaster` · `AppVisitPurposeMaster` · `AppPartyMaster` (customer/vendor/site with optional coordinates) · `AppVisitAssignment` (supervisor planning) · `AppVisitMaster` (visit + check-in/out) · `AppVisitActivity` · `AppVisitChecklistResult` · `AppVisitFollowUp` · `AppVisitApproval`.

**Fuel**
`AppVehicleMaster` (RegistrationNormalized unique, fuel type, tank capacity, expected efficiency, last accepted odometer) · `AppVehicleAssignment` · `AppFuelStationMaster` · `AppFuelTransaction` (detected vs final values for every OCR field, computed distance/efficiency, risk) · `AppFuelOCRResult` (per field, per source Device/Server) · `AppFuelCorrectionAudit` · `AppFuelFraudAlert` (one row per triggered rule with explanation).

**Common**
`AppSettings` (key, ScopeType Global/Department/Employee, ScopeID, value, datatype, min/max, IsEmployeeVisible) · `AppSettingsVersion` (single row, BIGINT) · `AppSettingsHistory` ·
`AppSyncAudit` (per upload call: device clock vs server clock skew, counts, errors) · `AppActivityTimeline` (one row per business event, indexed by employee + local date) ·
`AppNotification` · `AppAlert` (all operational alerts incl. tracking alerts — the spec's `AppTrackingAlert` is a view; DedupKey with filtered unique index for open alerts; OccurrenceCount) · `AppApprovalHistory` · `AppAuditLog` (tamper-evident hash chain, UPDATE/DELETE blocked by trigger + DENY) ·
`AppAppRelease` (APK releases for in-app update) · `AppEmailOutbox` · `AppRetentionRun` · `AppSchemaVersion`.

Archive: schema `archive` in the same database (`archive.AppEmployeeGPSLogArchive`), placeable on a separate filegroup; can be moved to a separate database later. (Table partitioning is Enterprise-only on SQL Server 2014, so archival uses batched move-then-delete procedures.)

### Database logins (least privilege)
* `orient_api` → role `orient_app_role`: EXECUTE on schema dbo procs, SELECT/INSERT/UPDATE on operational tables, **no** DELETE except outbox/token cleanup, DENY UPDATE/DELETE on `AppAuditLog`.
* `orient_admin` → role `orient_portal_role`: like app role + settings/master maintenance.
* `orient_worker` → role `orient_worker_role`: app role + retention procs.
* `orient_report` → `orient_report_role`: read-only, no access to credential/token tables.
No login is `sysadmin`/`db_owner` at runtime.

## 6. Offline-first synchronisation protocol

1. Every business action is written to the **encrypted SQLite outbox first** with a device-generated GUID, then the UI shows *"Saved on device — pending office synchronisation"*.
2. Evidence files are written to app-private storage **encrypted with AES-256-GCM** (key in Android Keystore via SecureStorage); SHA-256 is computed over the *plain* JPEG bytes that will be uploaded, and recorded in the transaction.
3. The sync engine runs on: app start, resume, network-restored, successful login, manual "Sync Now", and a periodic timer (`SyncRetryIntervalMinutes`, default 15) — plus Android WorkManager-style periodic job where the OS permits.
4. Order per transaction: **metadata POST** (idempotent on GUID) → **evidence PUT** for each id in `MissingEvidenceIds` (idempotent on EvidenceID, server re-hashes and rejects mismatch) → status `ReceivedByServer` only when the server returns an empty `MissingEvidenceIds` / `OwnerComplete = true`.
5. GPS points are uploaded in batches (`GpsBatchSize`, default 200, oldest first). Server inserts with `WHERE NOT EXISTS` on `GPSEventID` (TVP + stored proc) and returns all accepted ids; client marks them synced. Original device timestamps are preserved; `ServerReceivedTimeUtc` is recorded separately.
6. Retries use exponential backoff with jitter (30 s → 15 min cap). HTTP 4xx validation failures are kept with an error message for the user/admin; they are **never deleted**. 5xx / timeouts / DB-unavailable (503) are retried.
7. `POST sync/status` periodically pulls server verification state (UnderVerification / Verified / Flagged / Rejected) for local records.
8. Local records are pruned only after (a) server confirmed receipt **and** (b) local retention window passed. Unsynchronised records are never deleted, even if storage is near `MaximumOfflineStorageMB` (the user is warned instead).
9. API uses `AppSyncAudit` to record each call with device clock vs server clock (clock-tamper signal).

## 7. Authentication & device trust

* First login: admin creates employee with temporary password (`MustChangePassword=1`). App logs in → server registers device (`AutoApproveFirstDevice` or pending approval; `SingleDeviceRestriction`/`MaxDevicesPerEmployee`) → forced password change → optional biometric/PIN unlock → settings + masters downloaded.
* Access JWT claims: `sub`, `emp_id`, `emp_code`, `dev_id`, `sid`, `role`, `perm`, `dept_id`, `scope_data`.
* Every authenticated mobile request is checked against device status (cached 60 s) — revoked device ⇒ 401 `DEVICE_REVOKED` and app wipes its tokens.
* **Offline unlock**: the app stores (encrypted) a PBKDF2-SHA256 verifier of the password (210k iterations, never the password) and/or uses OS biometrics (AndroidX BiometricPrompt, no templates stored by us) to release the session. Allowed until `OfflineUntilUtc` granted by the server at last online login. Revocation **cannot be enforced while the phone is offline**; it takes effect at the next server contact or when the offline window expires.
* Admin portal: separate cookie authentication using the same `AppUserCredential` (only `IsPortalUser=1`), anti-forgery, lockout, audit.

## 8. Verification & fraud engine (server)

Rules produce `AppVerificationResult` rows with a score contribution and human-readable explanation; total score → `RiskLevel` (0–19 None, 20–39 Low, 40–59 Medium, 60–79 High, ≥80 RequiresManualReview; thresholds configurable). **Flags never assert fraud**; reviewers decide (`AppApprovalHistory`).
* Attendance: GPS accuracy, geofence, mock/root/emulator signals, duplicate (same employee/type/local date), clock skew, selfie present + face count = 1, selfie reuse (SHA-256 / dHash).
* Visit: location vs planned/party coords, accuracy, short duration, missing check-out, overlap with other visit, selfie reuse.
* Fuel: odometer rollback, unrealistic distance/day, refuel frequency, quantity > tank capacity, rate×qty≠amount, efficiency deviation vs vehicle history, duplicate bill number, duplicate/identical images (hash & dHash), location far from known station, fuel type mismatch vs vehicle, unauthorized vehicle (not assigned), server OCR disagreement with submitted values.

## 9. GPS volume estimate (5-min interval, 10 h duty, 26 days/month)

| Employees | Points/day | Rows/year (312 days) | Approx size/year (row+indexes ≈ 220 B) |
|---|---|---|---|
| 100 | 12,000 | 3.7 M | ≈ 0.8 GB |
| 500 | 60,000 | 18.7 M | ≈ 4.1 GB |
| 1,000 | 120,000 | 37.4 M | ≈ 8.2 GB |

At a 1-minute interval multiply by 5. Peak ingest for 1,000 employees at 1 min ≈ 17 rows/s — trivial for batched TVP inserts. Mitigations: append-only identity clustered key, narrow covering index `(EmployeeID, DeviceCaptureTimeUtc)`, live map reads `AppEmployeeLastLocation` only, GPS ingestion in its own short transactions, monthly archival to `OrientFieldForceArchive`, `GPSDataRetentionDays` purge.

## 10. Map provider evaluation

| | Google Maps | Mapbox | OpenStreetMap |
|---|---|---|---|
| Licence/cost | Paid per load after free credit; ToS forbids caching/offline | Paid per map load after free tier | Data ODbL (free). Public tile servers **not** for production load (OSMF tile policy) |
| India coverage | Best (POIs, addresses) | Good | Good roads, weaker addresses |
| Geocoding | Excellent (paid) | Good (paid) | Nominatim (self-host or rate-limited public) |
| In-house/offline | No | No | **Yes** (self-host tiles: e.g. tileserver-gl with India extract) |

**Decision**: Leaflet + configurable `Map:TileUrl`/`Map:Attribution`/`Map:GeocoderUrl` in appsettings. Production default = self-hosted tile server on the LAN (fits "offline/in-house"); Google/Mapbox can be switched in by config + licence key. Development may use public OSM tiles at low volume.

## 11. Security summary
HTTPS only (HSTS), Kestrel/IIS request size limits, rate limiting (fixed window on auth, token bucket on ingestion), strict CORS (portal origin only), ProblemDetails without stack traces, parameterised SQL only, file-signature validation (JPEG/PNG/PDF magic bytes), image decode + re-encode (strips EXIF/payloads), size caps, stored outside web root with GUID file names, SHA-256 integrity, optional AV scan hook (Windows Defender `MpCmdRun.exe -Scan -ScanType 3 -File`), audit hash chain, data-access logging for location/evidence views.

## 12. App update & branding
* `AppCompanyProfile` + logo served at `api/v1/settings/company[/logo]`; app caches it for offline display; portal shows it in the header.
* `AppAppRelease`: admin uploads signed APK in the portal → stored in evidence store `releases/` with SHA-256 → app calls `api/v1/app/latest` on start/heartbeat → prompts (or forces if below `MinSupportedVersionCode`) → downloads, verifies SHA-256, launches Android package installer (`REQUEST_INSTALL_PACKAGES`). Android itself verifies the APK signature matches the installed app.

