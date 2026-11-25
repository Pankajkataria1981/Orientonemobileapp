# DEVELOPMENT_PROGRESS — Orient Smart Field Force

Last updated: 2026-11-18 · Status: **feature-complete build incl. enterprise modules (access control, leave, salary slips, broadcasts, security audit), verified on dev; NOT yet field-tested on phones or deployed to production**

## 1. Environment (verified)
- .NET SDK 10.0.403 (LTS) with MAUI Android workload; Android SDK; OpenJDK 17.
- **Genuine SQL Server 2014 engine** for testing: SqlLocalDB 2014 instance `(localdb)\OrientSql2014` (12.0.2000.8 RTM). Also checked on LocalDB 17 at compatibility level 120.
- Ollama at http://172.16.26.105:11434 — `qwen2.5vl:7b` used for server OCR (live tests pass).
- SQL port 1433 on 172.16.26.105 was not reachable from the dev PC; production DB install is still to be done.
- The project folder was empty at start (no existing code / SOP document to reuse).

## 2. Phase status
| Phase | Status |
|---|---|
| 1 Inspection & architecture | Done — docs/ARCHITECTURE.md |
| 2 Core foundation (solution, DB, auth, roles, devices, settings, encrypted offline DB, sync) | Done |
| 3 Attendance & duty | Done |
| 4 Tracking & maps (foreground service, GPS queue, batch upload, live map, route playback) | Done (device behaviour untested) |
| 5 Visits (create, check-in/out, activity, planning, approvals, reports) | Done |
| 6 Fuel (plate/odometer/pump/receipt OCR, auto-selfie, verification, fraud alerts) | Done |
| 7 Management portal | Done |
| 8 Advanced (AI verification via Ollama, risk scoring, voice guidance, notifications, timeline) | Done (face *matching* not implemented — see §7) |
| 9 Testing & deployment | Automated tests done; deployment docs done; **physical-device testing and UAT pending** |

## 3. Deliverables (§31 of the requirements)
| # | Deliverable | Where | State |
|---|---|---|---|
| 1 | Visual Studio solution | `OrientSmartFieldForce.sln` (13 projects) | Builds: 0 warnings, 0 errors (incl. Android) |
| 2 | Android app | `src/Orient.Mobile` | Builds Debug + Release; **not run on a device yet** |
| 3 | Web API | `src/Orient.API` | Built, integration-tested, run live over HTTPS |
| 4 | Admin portal | `src/Orient.Admin` | Built, run and exercised against dev DB |
| 5–7 | DB scripts, migrations, relationship docs | `src/Orient.Database`, docs/DATABASE.md | Verified on SQL 2014 engine |
| 8 | API specification | docs/API.md + Swagger (Development) | Done |
| 9 | Offline sync architecture | docs/ARCHITECTURE.md §6, docs/MOBILE.md §5 | Done |
| 10–18 | Auth, attendance, duty, tracking, live map, route history, visits, planning, fuel | API + app + portal | Done |
| 19 | OCR verification | device ML Kit + server Ollama | Done; field accuracy unmeasured |
| 20 | Fraud & exception alerts | rule engine + Workers + portal | Done |
| 21 | Daily activity timeline | portal EmployeeDailyActivity | Done |
| 22 | Settings management | portal + `usp_AppSettings_Set` (versioned, history) | Done |
| 23 | Reporting & exports | portal (Excel/CSV/PDF), API (JSON/CSV) | Done |
| 24 | English/Hindi | app 456 strings each; portal ~210 main strings | App complete; portal partial |
| 25 | Automated tests + actual results | §5 below | Done |
| 26 | Security review | docs/SECURITY_REVIEW.md | Independent review — see §6 |
| 27 | Deployment instructions | docs/DEPLOYMENT.md | Done |
| 28 | Employee manual | docs/USER_MANUAL_EMPLOYEE.md | Done |
| 29 | Administrator SOP | docs/ADMIN_PORTAL.md (SOP section) | Done |
| 30 | Limitations & readiness report | this file §7–§8 | Done |
| — | Company logo/details + in-app update | portal Company Profile & App Releases; API `settings/company`, `app/latest`; app update with SHA-256 check | Done (real signed-APK update not yet exercised) |

## 4. Database changes
- 18 migration scripts (`0001`–`0018`): 57 tables, 8 views, 27+ procedures, TVP `GpsPointTableType`, archive schema, DB roles; 0017 adds `AppEvidence.ManualCapture`; 0018 adds `AppAppRelease.SignerCertSha256` and limits `app.release.manage` to SuperAdmin.
- Seed: roles, permissions, 56 settings, visit types/purposes, company profile placeholder, HO department. **No employees/passwords seeded.**
- Deviations from the original plan: archive in schema `archive` (same DB); `orient_report_role` cannot read credential/token tables.

## 5. Tests executed (real results, 2026-11-18)
| Suite | Command | Result |
|---|---|---|
| Unit | `dotnet test --project tests/Orient.Tests.Unit` | **250 passed / 0 failed** (includes the real APK signature check, the real Defender call, leave/permission/location-integrity rules and mobile core logic) |
| Portal (real portal controllers + services, throwaway SQL 2014 DB) | `dotnet test --project tests/Orient.Tests.Admin` | **11 passed / 0 failed** |
| Integration (real SQL 2014 LocalDB, in-process API, workers, live Ollama) | `dotnet test --project tests/Orient.Tests.Integration` | **45 passed / 0 failed** |
| Enterprise DB smoke (SQL 2014, fresh DB, migrations 0019-0027) | `sqlcmd -I -i src/Orient.Database/Verification/EnterpriseSmoke.sql` | **80 / 80 checks passed** |
| E2E (live API over HTTPS, portal-created employee) | `dotnet test --project tests/Orient.Tests.E2E` with `ORIENT_E2E_*` env | **2 passed** (skips when not configured) |
| Mobile core logic (throwaway console harness, no MAUI) | see docs/MOBILE.md | **34/34 checks passed** |
| DB smoke + permission tests | docs/DATABASE_TEST_RESULTS.md | Passed on SQL 2014 and compat-120 |
| Admin portal manual verification | docs/ADMIN_PORTAL.md "Verification performed" | 45 pages 200, 27 reports run, audit chain valid |

Requirement test scenarios (§27) and how they are covered:
| # | Scenario | Coverage |
|---|---|---|
| 1 | Online login | Integration + live E2E |
| 2 | Offline login | Mobile core check (PBKDF2 verifier, expiry); **device test pending** |
| 3 | Offline attendance | Mobile outbox design + idempotent server; **device test pending** |
| 4 | GPS unavailable | Server rule GPS_MISSING (unit + live E2E: no coordinates invented); app diagnostic events — device test pending |
| 5 | Start duty | Integration |
| 6 | GPS recorded offline | Server batch idempotency (integration); device test pending |
| 7 | App minimised / screen locked | **Physical device only — pending** |
| 8 | Internet disconnect/return | Mobile sync triggers; device test pending |
| 9 | Server crash during upload | Idempotent metadata + evidence (integration); app retry/backoff (core check) |
| 10–11 | Visit check-in/out | Integration |
| 12 | Fuel transaction | Integration + worker |
| 13–14 | OCR misreads plate/odometer | Correction audit + server OCR disagreement rule (unit/integration) |
| 15 | rate×qty≠amount | Unit + integration |
| 16 | Duplicate receipt | Unit + integration |
| 17 | Device restart with unsynced data | Encrypted durable outbox; Uploading→Pending recovery (core check); device test pending |
| 18 | Same transaction twice | Integration + live E2E |
| 19 | Device revoked | Integration |
| 20 | Unauthorised location view | Integration |
| 21 | Malicious file | Integration |
| 22 | Tracking stops at duty end | Server auto-close (integration); app stop — device test pending |
| 23 | Old GPS after reconnection | Integration + DB smoke |
| 24 | SQL connection fails | Integration (503 + Retry-After) |
| 25 | DB recovers | Integration |

Live OCR check: `qwen2.5vl:7b` read a rendered number plate and pump display correctly — **rendered images, not real phone photos**.

## 6. Security review
Independent code review (docs/SECURITY_REVIEW.md): **1 High, 5 Medium, 10 Low, 6 Info**. No SQL injection, XSS, path traversal, hardcoded secrets, disabled TLS validation or vulnerable packages were found.
- **Fixed:** H-01, all 5 Medium (M-01…M-05) and L-01, L-02, L-03, L-04, L-05, L-07, L-08, L-10. Details and evidence: docs/SECURITY_REVIEW.md §5.
- **Partly fixed:** L-06 (antivirus on and fail-closed by default; Ollama TLS proxy is an infrastructure step — DEPLOYMENT.md §6.1), L-09 (clock rollback closed; biometric unlock not yet bound to a Keystore CryptoObject).
- **Found while testing the fixes:** the Defender scanner treated scanner failures (exit code 2) as "infected"; fixed. Defender is turned off on the dev PC, so a real "clean" scan result has not been observed yet.
- **Open:** Info items I-01…I-06.
- **Production configuration now required:** `Portal__ReleaseSignerSha256` (APK uploads are refused without it), a running Defender on the API host (or another scanner path), `ForwardedHeaders__KnownProxies` when behind a proxy.

## 7. Known limitations (honest)
1. **Not yet run on a physical phone or emulator.** Background tracking, camera, ML Kit OCR, biometric unlock, boot restart and the in-app installer are compiled but unproven on hardware. Android cannot guarantee uninterrupted background tracking (Doze, OEM battery killers, force-stop) — see docs/MOBILE.md §6.
2. **Face verification = face presence + count + liveness gesture + "photo of a screen" AI check**, not biometric identity matching against a reference photo. Liveness stops a still photo but not a replayed video.
3. **OCR accuracy on real-world photos is unmeasured.** All OCR values are reviewable and server OCR disagreements are flagged.
4. Mock-location detection relies mainly on the per-fix Android mock flag; app-list detection is limited on Android 11+ (no QUERY_ALL_PACKAGES).
5. App: My Route is a list (no map); no voice-note recording (speech-to-text only); no receipt PDF upload from the app.
6. Portal: Hindi covers ~210 strings (rest English); PDF exports cannot render Devanagari (use Excel/CSV); live map assumes a single IIS worker process (SignalR backplane needed for a farm).
7. No holiday calendar for missing-attendance alerts; team-scope report aggregates are department-level.
8. Retention jobs were executed only against empty test data.
9. **SQL Server 2014 is out of Microsoft extended support (since July 2024)** — no security patches. The scripts are 2014-compatible and also run on newer versions; plan an upgrade.
10. PDFsharp-MigraDoc is pinned to 6.2.4 (MIT). Version 6.5.0 is AGPL — do not upgrade without licence review.

## 8. Deployment readiness
| Area | Ready? | Remaining action |
|---|---|---|
| Database | Yes (scripts verified) | Run on production SQL 2014 SP3+, create logins, bootstrap admin, schedule backups |
| API / Workers / Portal | Yes for UAT | IIS + service install per docs/DEPLOYMENT.md, TLS certificate, secrets, tile server |
| Android app | **UAT only** | Production keystore, physical-device test procedure on actual phone models, OEM battery settings |
| Organisation | No | HR/legal approval of the privacy notice; employee acknowledgement; confirm visit purposes; configure settings |

**Recommendation:** proceed to a pilot with 5–10 employees on the actual phone models for 1–2 weeks (UAT), then roll out.

## 9. Next implementation tasks
1. Infrastructure for the remaining security items: TLS proxy in front of Ollama (DEPLOYMENT.md §6.1), production keystore fingerprint in `Portal__ReleaseSignerSha256`; optional: bind biometric unlock to a Keystore key (L-09), Info items I-01…I-06.
2. Physical-device test run (docs/MOBILE.md §12) and pilot UAT; measure OCR accuracy on real photos.
3. Optional: reference-photo face matching, map view in My Route, voice notes, holiday calendar, portal Hindi completion.

---

# Part 2 — Enterprise modules (2026-11-18)

Design: `docs/ENTERPRISE_MODULES_DESIGN.md` (binding contract + decisions log). Same solution, database and authentication.

## 10. What was built
| Module | Database | Server | Mobile app | Portal |
|---|---|---|---|---|
| Access control | 0019 (+0025 seed, 0027): permission metadata, user overrides (deny wins), units, scope override + department/unit assignments, `fn_AppAccessibleEmployees`, access version, device permission snapshot | `IPermissionResolver` (current DB permissions, cache ≤ 30 s) behind every API policy; explicit permission on **every** existing mobile endpoint; `access/me` + admin access APIs; login requires the effective `mobile.use` | Home menu built from server permissions; every page guarded; encrypted snapshot with offline validity; refresh on access-version change or 403 | Employee Access Management (matrix, overrides with reason/expiry, scope, history with who/when/IP/browser); Roles matrix for all 63 codes; Units |
| Central audit | 0020: `AppAuditEvent`, append-only hash chain, archive + checkpoints | Audit filter on all state-changing/sensitive actions (Success/Failure/Denied); service events; device audit upload (idempotent); redaction of secrets, DOB, DOJ, card number | Device-side events queued offline and uploaded | Every portal change also writes AppAuditEvent; chain verify button |
| Security monitoring | 0021: connectivity, GPS-integrity and device-security events; AppAlert types 19–25 + resolution history | Device-event ingestion; server-side location-integrity analysis (a single mock flag is never conclusive); worker alerts for connectivity gap (server-observed), GPS gap, permission revoked, suspicious jump | Connectivity monitor, GPS cause detection where Android reports it, root indicators, local "location lost" notice | Security Audit Dashboard (12 KPIs, filters, investigation timeline, resolve alerts); dashboard access itself audited |
| Leave | 0022: types, purposes, eligibility, policies, holidays, requests, approvals (idempotent decisions), hierarchy, balances + ledger (single debit), attachments, audit | Server revalidation, overlaps, multi-level approval by manager chain or explicit approvers, HR override, withdraw with reversal, balances only when maintained | Apply (short/full day, computed dates, marriage/maternity/medical rules), My Leave, Approvals (offline decision = pending intent) | Requests, decisions, masters, eligibility, hierarchy, balances (manual + CSV) |
| Salary slips | 0023: card number/DOB on employee, slips + versions, import batches/items, verification/access audit, access grants | Identity only from the token; card/DOB/DOJ check with one generic message + lockout; short-lived grant bound to device and session; another employee's slip ⇒ 404 + audit + alert; hash checked before streaming; zip/folder import | Device unlock, verification, list, view (temporary file deleted), download (separate permission) | Card/DOB mapping, import with per-file report, missing slips, access & verification audit |
| Broadcast | 0024: categories, broadcasts, recipients, delivery, read, acknowledgment, groups | Targets limited to the sender's scope and resolved server-side; scheduling worker, retries; reports (provider acceptance ≠ delivered ≠ read) | Inbox (offline cache, search/filter, acknowledgment queued offline), create, reports, 3 notification channels with their own tones | Create with targets/groups/attachment, reports + CSV, cancel/expire |

## 11. Requirement test scenarios (Module 10) — how each is covered
| # | Scenario | Coverage (actually run unless marked) |
|---|---|---|
| 1–2 | Leave-only employee sees only permitted features; no Fuel permission ⇒ Fuel APIs refused | Integration `Employee_with_only_leave_permissions_gets_403…` (menu + 403s); app menu logic unit-tested; **on-device UI not run** |
| 3–4 | Manager approves only own team | Integration `Manager_approves_own_team_only_never_self_no_double_approval…`, `Multi_level_approval…` |
| 5–9 | Other employee's card number rejected; other employee's PDF URL fails; own PDF downloads | Integration `Card_number_of_another_employee…`, `Own_pdf_downloads_with_matching_hash_other_pdf_is_404…` |
| 10–13 | Company-wide broadcast; manager only to team; receive; acknowledge | Integration `Super_admin_broadcast…`, `Manager_broadcast_outside_team_is_403…`, `Scheduled_broadcast…`; portal team-only test; **phone notification/sound not run** |
| 14 | Offline acknowledgment syncs later | Server: delayed acknowledgment idempotent (integration); app outbox logic unit-tested; **device not run** |
| 15–20 | Location permission revoked / GPS signal loss / mobile data loss recorded without blame | Server ingestion + idempotency (integration `Device_events…`); app monitors compiled, state machines unit-tested; **physical-device tests pending (docs/MOBILE.md steps 15–22)** |
| 21 | Internet returns and records synchronise | Idempotent server endpoints tested; **device test pending** |
| 22–23 | Mock-location signal; suspicious jump alert | Location-integrity unit tests; integration `…suspicious_jump_raises_an_alert`; a real mock-location app on a phone **not tested** |
| 24–25 | Missed uploads ⇒ server staleness alert | Integration `Worker_raises_connectivity_gap_and_gps_gap_alerts…` |
| 26–27 | Restricted setting changed locally; server rejects | Integration `Restricted_settings_and_overlaps_are_enforced_by_the_server` |
| 28–29 | Permission change and its audit | Integration `Deny_override…`, `Role_permission_change…`, `H01_rules…`, `Mobile_login_requires…`; portal tests |
| 30 | Security dashboard shows records | Portal test (views audited) + live run (pages return 200); not checked with real phone data |
| 31 | SQL Server 2014 compatibility | All suites + 80-check smoke on the genuine 2014 engine |
| 32 | Duplicate offline event sync | Integration `Device_audit_events_are_idempotent…`, `Device_events_are_idempotent…` |
| 33 | App restart with pending uploads | Existing durable outbox; **device test pending** |
| 34 | API failure and DB recovery | Existing integration tests (503 + recovery) still pass |
| 35 | Audit integrity verification | Integration (chain verifies), smoke (tampering and truncation detected), portal verify button |

Build: `dotnet build OrientSmartFieldForce.sln --no-incremental` → 0 warnings, 0 errors (13 projects incl. Android). Dev databases migrated to 0027.

## 12. Limitations (enterprise modules, honest)
1. **None of the new mobile features has run on a phone or emulator.** Menu, leave screens, salary-slip viewer, inbox, notification channels/tones, connectivity and GPS monitors are compiled; their pure logic is unit-tested.
2. **Push notifications: no Firebase.** The app polls the inbox on every sync and in the background job (at least every 15 min when closed). The server's FCM HTTP v1 sender is unit-tested for token signing but **never run against Google** (no Firebase project or credentials). To enable push: create a Firebase project, add the Android messaging SDK to the app, set `Push:Fcm:*` on the server.
3. **Play Integrity is not implemented** (needs Google Cloud / Play Console). The app reports root/debug *indicators* only; they are not proof.
4. The app cannot tell whether mobile data was switched off on purpose or coverage was lost; events read "Connectivity interrupted — reason not confirmed". GPS causes are recorded only when Android reports them, otherwise "Unknown".
5. Permission changes reach the API within ≤ 30 s (per-process cache); the phone menu updates on its next sync/heartbeat.
6. Leave balances are shown only when HR maintains them (manual or CSV import); there is no ERP integration yet.
7. Card number, DOB and DOJ are identity checks, not strong secrets; salary-slip access is additionally bound to the signed-in device and session and requires the phone's unlock.
8. Least-privilege SQL logins were not exercised by tests (tests run as dbo); grants reviewed only (SECURITY_REVIEW E-12).
9. Every sensitive read writes an audit row through one chain lock — watch growth and lock waits in production (E-13).
10. Roles are additive: a field manager needs both Employee (self-service) and Supervisor (approvals, team broadcast). Supervisor/HRManager alone can sign in to the app (0027) but get no self-service features.

## 13. Next tasks (enterprise)
1. Physical-device test run of the new features (docs/MOBILE.md §12 steps 15–22) on a pilot group with real HR data.
2. HR: maintain card numbers, dates of birth/joining, leave balances, holidays and eligibility; payroll: first monthly salary-slip import.
3. Decide on Firebase push (project + credentials) or keep polling.
4. Run API, portal and workers once under the least-privilege SQL logins before go-live.


# Part 3 — OrientOne branding and first on-site deployment (2026-11-18)
- Product names: app **OrientOne** ("One App. Every Workday." / "एक ऐप। हर कार्यदिवस।"), portal **OrientOne Admin**, API **OrientOne API**, database **OrientOneDB**. Code projects keep their `Orient.*` names; Android package id unchanged (`com.orientfashions.fieldforce`).
- Logo: vector OF mark generated from one geometry (`tools/generate_brand.py`) for app icon, Android launch splash, portal logo/favicon. In the app, `Controls/BrandLogoView.cs` draws the same mark and spins the globe on its tilted axis on the start screen and while sign-in / unlock is working (timer runs only while visible). Charcoal + logo-red palette.
- Fixes found while deploying: (1) the release script could deliver an **unsigned** APK after a failed signing run (incremental build skipped signing) → phones showed "App not installed"; `Build-Apk.ps1` now always builds clean and refuses an APK whose signature does not verify. (2) The company certificate chains to Sectigo R46, which **Android 14 does not trust** → the app now ships that public root via `network_security_config.xml`. (3) Open `PathF` strokes did not render in a GraphicsView on Android → lattice drawn with line segments. (4) Default server address is now `https://orientai.orientfashions.com:5443/`.
- Verified: Release Android build; installed on a clean Android 14 emulator; start-screen animation (two frames differ), login screen, *Test connection* → HTTP 200 and a real sign-in reply from the live server. Unit 250/250, portal 11/11, integration 45/45. Live server updated with `Update-Orient.ps1`: database renamed to OrientOneDB, /health Healthy, portal login page 200.
- Release APK `D:/OrientApps/Releases/OrientOne-1.0.0-1.apk` (versionCode 1) built with the production keystore; signature verified (apksigner, v3), installs and starts on a clean Android 14 emulator. Signer SHA-256 `54e29b89…948d39` set as `Portal__ReleaseSignerSha256__0` (`D:/OrientApps/Set-ReleaseSigner.ps1`).
- Not verified: a physical phone.

## Part 4 — Full app test on emulators + fixes + UI polish (2026-11-19)

Local test lab (never the live server): database OrientOne_E2E on (localdb)\OrientSql2014, API on https://localhost:7045
(dev certificate, pinned in the app), two clean Android 14 emulators (employee + supervisor), real Ollama OCR.
Test accounts: tests/Orient.Tests.E2E/LocalLab/accounts.local.json (lab only). Face verification/liveness were switched
off in the LAB database only, because the emulator camera has no face.

Verified working end to end (app → server rows checked): server setup + pin, sign-in, permissions notice, quick-unlock PIN,
Home, attendance (geofence 15 m, selfie, risk flags), duty start/auto-end + tracking notification + GPS upload, new visit,
check-in, activity, check-out, fuel wizard (6 steps, receipt later, values, risk), leave apply → supervisor approve →
balance debited once → "Approved by" on employee phone, salary-slip verification (wrong details generic error, correct
details accepted), team broadcast → inbox → acknowledge (ack + read receipt on server), pending uploads/retry, Hindi.
Security rules confirmed: no-face selfie refused, wrong/empty certificate pin refused, a phone registered to one employee
refuses another employee, team-only broadcast targets.

Bugs found and fixed:
1. Calendar dates sent as local midnight with +05:30 were converted to UTC on the server → previous day:
   leave for today refused as "past date", salary-slip DOB/DOJ never matched, bill/planned dates off by one.
   Fix: Contracts/LocalDateJsonConverter on all *DateLocal / DateOfBirth / DateOfJoining fields (writes yyyy-MM-dd,
   reads the written calendar day). Old 1.0.0 apps are read correctly too. 6 unit tests.
2. Camera "Unable to retrieve Handler" on every camera use after the first (visit check-in, fuel photos): wait for the
   CameraView handler before starting the preview.
3. Auto-selfie fallback "Capture" button ignored taps (loop held the busy flag): now waits for the current frame.
4. Language switch did not refresh {loc:Tr} labels until restart: raise "Item"/"Item[]"/"" notifications.
5. Fuel wizard: lower odometer passed silently → confirmation; stale "could not read" notice carried to next step;
   leaving step 1 discarded captured photos without asking → confirmation (back button and toolbar arrow);
   empty "Fuel station:" line in summary hidden.
6. Unlock screen showed "Use PIN instead" while already in PIN mode.
7. Sign-in error "first sign-in needs internet" for any failure → names the cause (DNS / blocked / timeout / server).

UI polish: rounded outlined inputs with focus colour and drop-down chevrons (Platforms/Android/InputStyling.cs), brand-red
icons on soft red circles, white toolbar icons, even 3-column Home grid with full two-line labels and "Services" heading,
tappable labels next to every checkbox/switch (Controls/TapToggle.cs), compact location card, "Retake selfie",
broadcast returns to the previous screen after sending.

Tests after the changes: unit 256/256, portal 11/11, integration 45/45. Live server updated with the date fix
(Update-Orient.ps1). Not verified: a physical phone; a real face for the selfie checks.

## Part 5 — Liveness rewrite (head turn + blink), 20 Nov 2026

**Reported:** selfie liveness showed "movement not detected" even after the employee moved; request to add
eye-blink as a liveness option.

**Cause:** liveness took a *single* frame 1.8 s after one prompt and compared it to the capture; one noisy frame
(or a frame where `android.media.FaceDetector` momentarily lost the face) failed the whole check. A head turn *in
place* also barely moves the face centre, so it often didn't register.

**Fix — continuous active-liveness engine** (`Core/FaceTracking.cs` → `LivenessChallenge`, pure/unit-tested):
- Samples frames continuously for up to ~9 s and passes as soon as the motion is seen (no more single snapshot).
- Server setting **`LivenessMode`** (`head` default | `blink` | `any`), seeded in 0015 (string, Evidence category),
  editable in the portal.
- **Head turn:** ML Kit head-yaw ≥ 16°, or (no yaw) ≥ 6 % centre shift / ≥ 14 % size change confirmed over two
  frames to reject detector jitter.
- **Blink:** ML Kit eye-open probability open→closed→open. If the device detector has no eye data, auto-falls back
  to the head-turn challenge after ~3 s so the employee is never stuck.
- `any` passes on either.
- **ML Kit face detection** added (`Xamarin.Google.MLKit.FaceDetection` 116.1.7.9) for head-Euler-Y and eye-open
  probability; `android.media.FaceDetector` kept as the fallback and for the face-count quality gate.
- Face-positioning oval guide on selfie capture; larger, clearer prompt chip; EN + HI prompt strings.

**NOT changed — duty location notification:** the request to hide tracking was declined. Android requires an ongoing
notification for a `foregroundServiceType=location` service, and covert employee tracking is a privacy/legal risk.
The notification is already minimal (Low importance, no sound/badge, only while on duty).

**Tests:** unit 272/272 (16 new `LivenessChallengeTests`), integration 45/45. Android Debug build succeeds with the
new ML Kit binding. **Not verified:** real-face blink / head-angle reading on a physical phone (the emulator has no
real face) — needs a device test. New signed APK not yet built (rebuild with version code ≥ 3).

## Part 6 — Fuel OCR: DL10CK2977 investigation + fixes, 21 Nov 2026

**Reported:** one fuel entry for DL10CK2977 had the odometer wrong (one digit missing) and the receipt / OCR
"not read properly".

**Investigated the live row (OrientOneDB, txn 2552729C…, received 2026-11-21 02:44 UTC). Device vs server OCR:**

| Field | Device OCR → **saved as final** | Server OCR (qwen2.5vl) = correct |
|------|------|------|
| Odometer | **14672** (conf 0.34) | 146727 |
| Quantity | **1462 L** (read label "Volume (L)") | 31.57 L |
| Rate | **₹95.00** (read boilerplate) | ₹109.24 |
| Amount | **₹3448.00** (read label "Amount ()") | ₹3448.71 |

Server values are internally consistent (31.57 × 109.24 = 3448.71). The on-device ML Kit text OCR grabbed labels /
boilerplate and dropped a digit; those low-confidence values were submitted unchanged. The risk engine *did* flag it:
`UNKNOWN_VEHICLE, RATE_AMOUNT_MISMATCH, OCR_DISAGREEMENT, PHOTO_OF_SCREEN`, risk 100, status = needs review.

**Root causes + fixes:**
1. **Odometer digit drop** (`OcrParsers.OdometerParser`): a trailing single digit separated by a **space**
   ("14672 7") was treated as a decimal tenth and dropped. Fixed: only a decimal point marks tenths; a space is
   digit grouping. Regression tests in `OdometerParserTests`.
2. **Low-confidence readings auto-accepted**: `OcrField.SetFromOcr` pre-filled the value regardless of confidence,
   against the documented `MinimumOCRConfidence` contract ("values below this confidence must be confirmed"). Added
   `OcrValueBuilder.ShouldPrefill`: a known confidence below the threshold now shows the read as a hint but leaves
   the field for the employee to enter (new `Fuel_OcrLowConfidence` notice, EN+HI). Applied to all fuel OCR fields.

**The bad live row was NOT edited** (audited correction belongs in the portal). Portal → Fuel → Details already shows
the server OCR value per field with a "≠ final" marker, so a reviewer can correct it to the server values above.

**Tests:** unit 283/283 (11 new). Android Debug build clean. **Not verified:** the low-confidence UX on a physical
device (no real device here). Needs the rebuilt APK (version code ≥ 3) to reach phones.

## Part 7 — Receipt type: printed vs hand-written, 21 Nov 2026

Samples showed real fuel bills are hand-written on pre-printed forms. Running them through the server vision model
(qwen2.5vl) confirmed: it reads a neat printed/typed receipt well (amount ₹4208.16 exact) but *guesses* on messy
handwriting (returned 2005 L and a bill number as the vehicle, at 0.9 confidence). No OCR reads hand-writing reliably.

Added a **receipt-type toggle** on fuel step 4 (`ReceiptHandwritten`, `FuelWizardViewModel.ApplyReceipt`):
- **Computer-generated / printed** (default): OCR pre-fills bill number / date / station (low-confidence reads still
  require confirmation) and the receipt amount is cross-checked against the pump amount — unchanged behaviour.
- **Hand-written**: nothing is pre-filled; the employee types the bill number and amount and the photo stands as
  evidence (`Fuel_ReceiptHandwrittenHint`, EN+HI). The server still OCRs and cross-checks the photo independently.
- Toggling after capture re-applies to the stored read without re-capturing.

Receipt type is a mobile UX control; it is not yet persisted to the server (optional future: record it so the auditor
knows a disagreement is expected on hand-written bills). Android build clean; unit 283/283. Needs the rebuilt APK.

## Part 8 — HR51CN1535: ₹9,519 over-statement + consistency gate, 22 Nov 2026

Entry for new vehicle HR51CN1535 saved **Rate ₹2.00, Quantity 3.000 L, Amount ₹9,519.00** (all source=Device,
uncorrected). The device OCR had read field **labels**, not values ("Rate (/L)", "Density(Kg/m3)", "AMT") — at HIGH
ML Kit confidence (74–90%), so the low-confidence guard does not catch it. Server OCR read the real fill correctly:
**₹1,000 for 9.83 L at ₹101.72/L** (101.72 × 9.83 = 1000) at RADHEY SHYAM PETRO. The saved ₹9,519 is the rate 95.19
with its decimal dropped. Odometer 36044 was correct (device and server agree). Flagged risk 100
(RATE_AMOUNT_MISMATCH, OCR_DISAGREEMENT, PHOTO_OF_SCREEN).

Root gap: the pump step only *showed* a ⚠ when rate × quantity ≠ amount; it never blocked submission (unlike the
odometer step, which confirms a conscious choice). Fixes:
1. **Consistency gate** (`FuelWizardViewModel.NextAsync`, step 3): if rate × quantity ≠ amount beyond tolerance, the
   employee must confirm a dialog showing *computed vs entered* amount before continuing (`Fuel_ConsistencyConfirm`,
   EN+HI). This is the dependable catch — independent of OCR quality or confidence.
2. **Rate plausibility** (`PumpDisplayParser`): a label-matched rate is accepted only if within the plausible band
   (petrol 50–250), so a mis-read "Rate (/L)" next to a stray "2" no longer pre-fills ₹2/L. Tests in
   `PumpDisplayParserTests`.

Android build clean; unit 285/285. The bad live row is left for portal correction (server values above). These fixes
are NOT in the current APK (1.0.2-3) — they need a new build (version code 4).

## Part 9 — Role masters (Driver, Office Staff), 23 Nov 2026

Added `0028_RoleMasters.sql` and applied it to the live OrientOneDB (migrator: 0028 new + idempotent run-always 0016/0026;
25 unchanged). Two custom, editable roles (IsSystem=0, DataScope self):
- **Driver** — mobile.use + fuel.create + fuel.own (Fuel entry + own history only; starter role).
- **Office Staff** — attendance (mark/history) + leave (apply/own/withdraw) + payslip (own/download) + broadcast.view.

Grow a role over time in Portal → Roles (tick a module, Save with a reason; audited; effective on next sign-in — no APK).
Assign in Portal → Employee → Edit → Role. Verified both roles' grants in the live DB. 0028 also copied into the
deployed DbTool\Scripts. Note found while applying: the earlier `LivenessMode` seed (0015) was never migrated to live
(setting absent) — separate, low impact (app defaults to "head"); offer to apply if the admin wants to switch modes.

## Part 10 — Low-confidence OCR UX fix, 24 Nov 2026

Field feedback on 1.0.3: a CORRECT but low-confidence plate read left the field blank (forcing re-entry) and then demanded
a "reason for changing" on the empty field. The low-confidence guard was too aggressive and interacted badly with the
reason logic. Fixes:
- `OcrField.SetFromOcr` now ALWAYS pre-fills the read; low confidence only raises `LowConfidence` (a soft
  "please double-check" notice), it no longer blanks the field. So a correct read is never re-typed.
- `OcrValueBuilder.NeedsReason` now requires a non-empty final value — an empty field is "not entered yet"
  (field validation handles it), never a "change", so no reason is demanded for it.
- Reworded `Fuel_OcrLowConfidence` to "Please double-check this reading against the photo." (EN+HI).
Safety nets unchanged: the odometer digit-drop parser fix, the odometer rollback/jump confirm, the rate×qty≈amount
consistency gate, and server OCR cross-check all still catch real errors. Android build clean; unit 289/289 (4 new
reason tests). Needs a new APK (version code 5).

## Part 11 — UX pass Batch 1: home greeting + first-run tips, 24 Nov 2026

User asked to make the app more pro / easier to learn (chose all four focus areas). Doing it in verifiable batches
(can't device-test here). Batch 1 (HomePage + HomeViewModel):
- Time-of-day greeting ("Good morning/afternoon/evening, {name}", EN+HI) replacing the flat "Welcome".
- One-time dismissible "Getting started" card: 4 plain tips (tap a tile, take clear photos & check them, location only
  on duty, works offline), "Got it" persists via Preferences ("home_tips_seen"). EN+HI.
Android build clean. Not device-tested. Batches 2 (success + empty states) and 3 (visual consistency) pending.

## Part 12 — UX pass Batch 2+3: friendly empty states, 24 Nov 2026

Reusable `Controls/EmptyStateView` (soft-circle icon + optional title + message) replaces the bare centred-label empty
views on every list, for a consistent, more professional look:
- Applied to FuelHistory, Visits (own + assigned), Inbox, Notifications, PendingUploads, MyLeave, MyAttendance,
  LeaveApprovals, and SalarySlipList (which had no empty view — new Salary_Empty string, EN+HI).
- Each reuses the page's existing empty message; icon per context (fuel/visits/bell/upload/leave/calendar/approvals/salary).
Found during the pass: fuel submit already confirms with an alert + voice ("Fuel_Saved"); most lists already had empty
views (bare). Android build clean. Not device-tested. Batches 1–3 ready to bundle into one APK (v1.0.6, code 7).

## Part 13 — Plate OCR: correct against the company vehicle master, 25 Nov 2026

Follow-up to DL10CK2977 read as "OL10CK2977". The device only cached vehicles *assigned to the driver*, so an
unassigned-but-real company car had nothing to snap the OCR to. Added fleet-wide plate correction:
- API: `GET /fuel/vehicle-plates` (FuelService.VehiclePlatesAsync) returns normalised registrations of every active
  vehicle — **plate strings only**, no make/model/odometer/assignment. Permission: fuel.own / fuel.create.
- Mobile: DataRefreshService caches the list (Preferences `fleet_plates`); FuelWizard loads it and passes it to
  PlateParser.Parse as `fleetPlates`.
- PlateParser: after the assigned-vehicle match, snap the read to an exact fleet plate, else to a fleet plate within a
  single-character edit **only when exactly one** is that close (ambiguous reads are left as-is). A fleet-only match
  corrects the characters but sets no VehicleId, so "not assigned — flagged for review" still applies.
- Tests: PlateParserTests (4) — single-char correction toward master, exact fleet match, ambiguity guard, assigned
  priority. All green. API + Android builds clean.
Data note: every driver device now caches the active fleet plate list (plate strings only; plates are visible on the
road and it is the company's own fleet). Not yet device-tested; no new APK built yet.

## Part 14 — Pro redesign, phase 1: theme tokens + Home, 25 Nov 2026

Approved a bank-app-grade visual lift (same Orient charcoal+red identity). Done at the theme level so it cascades:
- Colors.xaml: softer page bg; new ShadowColor + hero gradient stops; neutral chip bg (light/dark); six soft per-family
  tile tints (fuel/attendance/visits/leave/salary/inbox + neutral).
- Styles.xaml: `Card` and `Tile` now carry a soft drop shadow on light and a hairline border on dark (shadows are
  invisible on dark) — this elevation applies to *every* screen using Card/Tile. New `StatusChip` pill style.
- HomePage: welcome card → hero header (gradient band, logo, greeting, two translucent at-a-glance stat tiles:
  Duty + Pending). Status grid → a wrap of status chips (Tracking/GPS/Internet/Sync) with colour-coded values.
- HomeViewModel.HomeTile: new `IconBg` — colour-coded icon circle per service family; tile template binds to it.
Android build clean, 0 warnings. Not device-tested. Phase 2 (hero/chip treatment on Fuel wizard, Fuel History,
Attendance) optional next. No APK built yet.

## Part 15 — Pro redesign, phase 2: main flows, 25 Nov 2026

Carried the new language into the two highest-traffic flows (same tokens, cascading elevation):
- Styles.xaml: `PhotoFrame` (rounded, clipped photo preview — Border clips to StrokeShape, no IsClippedToBounds)
  and `ProgressTrack` (rounds a ProgressBar's ends).
- Fuel wizard: flat step title + bar → a surface header card with rounded progress; all five photo previews
  (plate/odometer/pump/receipt/selfie) wrapped in rounded PhotoFrames.
- Attendance: floating pickers grouped into one elevated Card; nearest-location result shown as a status chip;
  selfie preview rounded.
- List pages already inherit the Card/Tile elevation from phase 1 (+ friendly empty states from Part 12).
Android build clean after one fix (Border has no IsClippedToBounds — it clips to its shape). Not device-tested.

## Part 16 — Pro redesign, phase 3: remaining forms, 25 Nov 2026

Extended the card-grouping pattern so loose form fields no longer float on the page:
- Leave apply: inputs grouped into two elevated cards (kind + dates; purpose/type/remarks), with the computed-duration
  highlight card kept between them. Identity / attachment cards already existed.
- New visit: all fields (type → remarks, incl. location panel) grouped into one elevated card.
- Settings: already fully carded (company / about / language+voice) — left as is; the language toggle will become a
  3-way control when Hinglish is added.
Android build clean. Redesign now covers Home, both capture flows, Leave, New visit, Settings, and every list page
(elevation + empty states). Not device-tested; no APK built yet.

## Part 17 — Hinglish (third language), 25 Nov 2026

Added Hinglish (romanised Hindi) as a full third UI language alongside English and Hindi, using the valid BCP-47
culture `hi-Latn`.
- Resources: new AppResources.hi-Latn.resx — all 728 strings translated to natural Hinglish (keys/placeholders verified
  1:1 with English). csproj SatelliteResourceLanguages now en;hi;hi-Latn. hi.resx toggle label → "Hinglish".
- LocalizationManager: Supported = en/hi/hi-Latn; CurrentLanguage uses Culture.Name (keeps hi-Latn distinct from hi);
  Names list + CurrentIndex for a picker; Toggle() now cycles through all three. SessionService accepts a server-pushed
  hi-Latn preference.
- Settings: English↔Hindi toggle button replaced with a 3-way language Picker (SettingsViewModel.LanguageNames/Index).
- Web admin: Employee edit Language dropdown offers Hinglish; EmployeeRepository regex + EmployeeService coercion widened.
- DB: migration 0029_HinglishLanguage widens CK_AppEmployee_PreferredLanguage to include hi-Latn and bumps the
  SupportedLanguages setting; 0015 seed default updated to en,hi,hi-Latn. NOT yet applied to the live DB.
Android build clean (hi-Latn satellite assembly produced); Admin build clean. Not device-tested; no APK built yet.

## Part 17b — Migration 0029 applied to live DB, 25 Nov 2026

Applied 0029_HinglishLanguage to the live database (OrientOneDB on the default localhost instance / OFPL1397 — not the
(localdb)\OrientSql2014 ApiDev/AdminDev dev copies). Alongside it the migrator re-ran 0015 (seed default change) and the
run-always permission scripts (0016, 0026) — all idempotent, all ok. Verified: CK_AppEmployee_PreferredLanguage now
allows en/hi/hi-Latn, and the SupportedLanguages setting is en,hi,hi-Latn. Portal can now assign Hinglish to employees.

## Part 18 — Startup crash fix (LocalizationManager static-init order), 25 Nov 2026

v1.0.6-7 crashed on launch for everyone: TypeInitializationException in LocalizationManager (caught via emulator
logcat — MauiApplication.OnCreate → DI → static ctor). Cause introduced with Hinglish: the static `Instance = new()`
was declared BEFORE the static `Supported` list, and the new constructor reads `Supported.Contains(saved)`; C# runs
static field initializers in textual order, so Instance saw a null Supported → threw.
Fix: declare Supported/Names before Instance; added MakeCulture() guard (falls back to en if a device can't build the
culture). Verified on an API-30 emulator: embedded-assembly Debug APK installs and launches cleanly (no crash buffer,
MainActivity focused). Confirmed new CultureInfo("hi-Latn") is valid on .NET ICU (name=hi-Latn, parent=hi) so the
Hinglish satellite resolves. Needs a fresh signed release (v1.0.7, code 8).

Release v1.0.7-8 built (signer 54e29b89…948d39, matches) and verified on the API-30 emulator: installs, launches
cleanly (no crash buffer), renders the Server setup screen. Ready for device testing / rollout.

## Part 19 — Safety tracking: off-duty GPS + dual interval + location gating, 25 Nov 2026

User requested location tracking for employee safety even without Start Duty: 5 min on duty, 15 min off duty; a
location-off alert; and blocking location-based actions when location is off. Portal-configurable on/off + interval.
Data pipeline already supported duty-less fixes (GpsPointDto/recorder/server insert all take a nullable DutySessionId),
so this is mobile-only — no DB/API change.
- Settings: GPSUpdateIntervalOffDutySeconds (900), OffDutyTrackingEnabled (true); GPSUpdateIntervalSeconds stays the
  on-duty interval (300 = 5 min). Added to Domain SettingKeys, mobile SettingsSnapshot, and the 0015 seed (Tracking
  category, portal-editable). On-duty 5 min / off-duty 15 min is the default behaviour with no DB change needed.
- TrackingForegroundService: now two modes picked on every start intent — DUTY (duty session, on-duty interval, GPS
  integrity, window auto-end) and SAFETY/off-duty (null session, off-duty interval). Runs whenever signed in and both
  GPSTrackingEnabled + OffDutyTrackingEnabled are set; stops itself otherwise. HandleFix/Watchdog record with a nullable
  session; integrity monitoring stays duty-only.
- Lifecycle: ITrackingController.StartSecurity(); DutyService.EndAsync drops to safety mode (Stop only on logout);
  EnsureTrackingStateAsync starts safety mode when signed in with no duty (never from a background caller).
- UI: Home danger banner when location is off; OpenTile blocks Attendance/Fuel/NewVisit/MyRoute with a "turn on
  location" alert when location services are off. New strings (en/hi/hi-Latn).
- Privacy: rewrote Disclosure_Body2/Body3 (en/hi/hi-Latn) to state off-duty safety tracking honestly (was "no location
  off duty"). This reflects the deliberate policy change the user approved.
Android build clean; 293 unit tests pass; API builds. Launch-verified on API-30 emulator (no crash). The off-duty
tracking behaviour itself needs on-device testing with the live server (emulator can't sign in). Needs signed release.

## Part 20 — Option B photo offload: office archive agent + delete-from-server, 25 Nov 2026

User chose Option B (vs. the simpler Option A): photos are copied to an office PC and then DELETED from the server to
save cloud disk, with on-demand restore. Design approved before coding; touches the live DB schema + introduces evidence
deletion, so safety is enforced in SQL, not just app code.
- DB (0030_PhotoOffload.sql, reapply-on-change): AppEvidence gains a separate ArchiveState lifecycle (0 OnServer,
  1 ArchivedConfirmed, 2 Offloaded, 3 RestoreRequested, 4 Restored) + ArchiveConfirmedUtc/ArchiveAgentId/OffloadedUtc/
  RestoreRequestedUtc/RestoredUtc, CK + filtered index. Procs: ListForArchive, ConfirmArchived (checksum-matched only),
  ListForOffload (gated on PhotoOffloadEnabled; mirrors retention's closed-transaction + no-open-alert predicate but
  with the configurable age instead of the 365-day floor), MarkOffloaded, RequestRestore, ListRestoreRequests,
  ConfirmRestored, Status. HARD GUARD: a file is offloaded only when ArchiveState=1 (office-confirmed) — the server never
  deletes a photo the office has not verifiably received. Deliberately distinct from the 365-day retention (permanent).
- Settings (0015 seed, Domain SettingKeys): PhotoOffloadEnabled (false — off until the agent is proven running),
  PhotoOffloadAfterDays (30, min 7). Confirmation is mandatory by design (no opt-out setting = no footgun).
- API: /api/v1/archive (pending/file/confirm/restore-requests/restore). New ArchiveAgent auth scheme (API key hashed in
  ArchiveAgent:ApiKeyHash, constant-time compare, no mobile-device requirement; endpoints 401 until a hash is set).
  ArchiveService streams files, records confirmations, writes restored bytes back to the original path (SHA-256 checked).
- Workers: RetentionService.EvidenceOffloadAsync in the nightly run — deletes only office-confirmed, aged, closed,
  un-alerted, non-legal-hold files; retries on IO failure.
- Portal: new "Photo Archive" page (SettingsManage) with status counts + Request restore; EvidenceController.View now
  returns an inline SVG "Archived to office" placeholder for offloaded photos instead of a broken image.
- New project Orient.ArchiveAgent (office-side Windows service): pulls every evidence file into an append-only local
  archive, RE-VERIFIES SHA-256, confirms to the server, and pushes files back on restore. Never deletes. README covers
  key-hash generation, config, service install, and the "turn offload on only after the archive is built" rollout order.
- Tests: 3 integration tests (enabled+confirmation guard, checksum-mismatch rejection, restore round-trip) — pass.
  293 unit tests still pass; API/Admin/Workers/Agent/DB all build. Not yet applied to the live DB and not deployed.

NOTE: this repo is NOT under git (no .git). Progress is tracked in this file. Offer to `git init` if version control is wanted.
