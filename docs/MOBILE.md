# Orient Field Force — Android app (Orient.Mobile)

.NET MAUI 10, Android-first (`net10.0-android`, min API 26, target API 36). Application id `com.orientfashions.fieldforce`,
title "Orient Field Force", version 1.0.0 (versionCode 1). The API contract is `src/Orient.Contracts` — the app uses those
DTOs directly and never redefines them. Architecture rules come from `docs/ARCHITECTURE.md` (§6 sync, §7 auth, §12 update/branding).

```
dotnet build src/Orient.Mobile -f net10.0-android -c Debug
```

To add iOS later: change `<TargetFrameworks>` in `Orient.Mobile.csproj` to `net10.0-android;net10.0-ios` (the commented
line is in the file) and implement the interfaces in `Services/Abstractions.cs` under `Platforms/iOS`.

---

## 1. Structure

| Folder | Content |
|---|---|
| `Core/` | **Pure logic, no MAUI/Android references** (only Orient.Domain/Contracts) — a test project can `<Compile Include>` these files: `BackoffCalculator`, `OutboxStateMachine`, `OfflineUnlockVerifier` (PBKDF2), `EvidenceCrypto` (AES-GCM + SHA-256), `ImageMath` (variance of Laplacian, brightness), `FaceTracking` (auto-capture stability + liveness heuristic), `Ocr/OcrParsers` (plate, odometer, pump display, receipt), `OcrValueBuilder`, `DutyWindow`, `SettingsSnapshot`/`SettingsDefaults`, `LocationMath`. `Core/Enterprise/` (§13): `AccessRules` (snapshot expiry, page guard, dynamic menu), `ConnectivityTracker`, `GpsIntegrityMonitor`, `EventIngestReconciler`, `DeviceIndicators`, `SalarySlipLogic` (in-memory grant, month list), `InboxFilter`, `LeaveFormLogic`, `EnterpriseOperations` — all unit-tested in `tests/Orient.Tests.Unit/MobileEnterpriseTests.cs`. |
| `Shared/Leave/` (linked) | `src/Orient.Application/Leave/LeaveCalculator.cs` + `LeaveRules.cs` are compiled into the app as linked source (Domain-only dependencies), so the app computes To-dates and validates exactly like the API. Side effect: the namespace `Orient.Application` exists in the app, so MAUI's `Application` type is written fully qualified (`Microsoft.Maui.Controls.Application`) in app code. |
| `Models/Local/` | SQLite entities (encrypted DB). |
| `Data/` | `LocalDatabase` (SQLCipher connection, table creation, crash recovery of `Uploading` rows). |
| `Services/` | App services: `ApiClient`, `AuthTokenStore`, `SessionService`, `SettingsService`, `SyncEngine`, `OutboxWriter`, `EvidenceStore`, `TrackingRecorder`, `FieldContextService`, `DataRefreshService`, `AppUpdateService`, `LocalizationManager`, `VoiceGuidanceService`, `CaptureService`, `AppFlow`, business services (`Business/AttendanceService`, `DutyService`, `VisitService`, `FuelService`) and the platform **interfaces** (`Abstractions.cs`). |
| `Platforms/Android/Services/` | Android implementations behind those interfaces: Fused location, device signals, foreground tracking service, BiometricPrompt, ML Kit OCR, image processing/face detection, APK installer, WorkManager job, boot receiver, permissions. |
| `ViewModels/` | CommunityToolkit.Mvvm view models. |
| `Views/` | XAML pages (incl. in-app `CameraCapturePage`). |
| `Resources/Strings/` | `AppResources.resx` (English) + `AppResources.hi.resx` (Hindi, Devanagari) — 700 strings (same keys in both), every visible text, validation message, notification and sync status. |
| `Services/Enterprise/` | `AccessService`, `LeaveService`, `SalarySlipService`, `BroadcastService`, `SecurityEventService`, `DeviceMonitoringService`, `EnterpriseSync` (§13). |
| `Converters/` | Status/enum/time converters. |

All registrations are in `MauiProgram.cs` (platform services under `#if ANDROID`).

## 2. Packages (all restore and build with .NET 10 / MAUI 10.0.110 — verified)

| Package | Version | Why |
|---|---|---|
| Microsoft.Maui.Controls | $(MauiVersion) = 10.0.110 | MAUI |
| CommunityToolkit.Mvvm | 8.4.0 | MVVM source generators (`[ObservableProperty]`, `[RelayCommand]`) |
| CommunityToolkit.Maui | 16.0.0 | Toast, converters, **SpeechToText** (visit dictation). v17 targets .NET 11/MAUI 11, so 16.0.0 is the latest for MAUI 10. |
| CommunityToolkit.Maui.Camera | 7.0.0 | `CameraView` for in-app capture (CameraX). v8 targets .NET 11. There is **no gallery picker anywhere** in the app. |
| sqlite-net-sqlcipher | 1.9.172 | ORM over SQLCipher (encrypted DB) |
| SQLitePCLRaw.bundle_e_sqlcipher | 2.1.11 | SQLCipher native library bundle |
| Xamarin.GooglePlayServices.Location | 121.4.0.1 | FusedLocationProviderClient |
| Xamarin.Google.MLKit.TextRecognition | 116.0.1.9 | On-device OCR, **bundled** Latin model (works offline, no Play-services download) |
| Xamarin.AndroidX.Biometric | 1.1.0.33 | BiometricPrompt |
| Xamarin.AndroidX.Work.Runtime | 2.12.0 | WorkManager periodic background sync |
| Xamarin.AndroidX.Fragment.Ktx / Collection.Ktx | 1.9.0 / 1.6.0.1 | Explicit pins: WorkManager/Play-services pull AndroidX Fragment 1.9 / Collection 1.6 while the Ktx packages from MAUI were older → NU1608 warnings. Pinning keeps the AndroidX graph consistent. |

Not used: Plugin.Fingerprint (AndroidX.Biometric is the official API), Plugin.Maui.OCR (ML Kit binding used directly).

**Fallbacks (behind interfaces, never fake data):**
* OCR: if ML Kit fails to initialise or `EnableDeviceOCR=false`, `IOcrService.IsAvailable=false` → the fuel wizard tells the employee to type the values (`OcrValue.Source = Manual`); server OCR verifies the photo.
* Location: Fused provider when Google Play services is available, otherwise `LocationManager` (GPS/network).
* Biometric: if no enrolled biometrics, PIN and password unlock remain.

Note: the ML Kit bundled model pulls Google's `datatransport` component (ML Kit usage telemetry to Google). No images or text leave the phone through it, but if strict "no Google traffic" is required, block it at the network level.

## 3. Security

* **Keys** (`Services/SecureKeyStore.cs`): per-install `DeviceId` GUID, 32-byte random DB key, 32-byte evidence AES key and a token key — all generated on first use and stored in MAUI SecureStorage (Android Keystore-backed EncryptedSharedPreferences). `android:allowBackup="false"` so keys/DB are never restored onto another phone.
* **Database**: SQLCipher with the raw 256-bit key (no passphrase KDF). Access/refresh tokens are additionally AES-GCM encrypted inside the DB.
* **Evidence**: `AppDataDirectory/evidence/<id>.bin` = `[12-byte nonce][16-byte tag][ciphertext]`, AES-256-GCM, evidence id as associated data. SHA-256 is computed over the plain JPEG bytes that are uploaded and re-verified after decryption before upload. JPEGs are re-encoded on device (EXIF/GPS metadata stripped).
* **Passwords** are never stored. Offline unlock uses a PBKDF2-SHA256 verifier (210,000 iterations, 16-byte random salt) of the password and optionally of a 4–8 digit PIN, kept in the encrypted DB. 5 wrong offline attempts → online sign-in required.
* **Offline unlock** only while `now < OfflineUntilUtc` from the last online `LoginResponse`. BiometricPrompt releases the cached session (UI gate; the biometric is not cryptographically bound to the key — documented limitation). As the architecture states, revocation cannot be enforced offline; it applies at the next server contact.
* **DEVICE_REVOKED** (401): tokens, offline grant, PIN/password verifiers are wiped; the app returns to login. Pending uploads are **kept** (they belong to the employee and upload after re-approval/sign-in by the same employee). Another employee cannot sign in on the phone while data of the previous employee is still pending.
* **TLS** is never disabled. Optional certificate pin (SHA-256 of the server certificate DER, lower-case hex) set in Server setup: with a pin, the leaf certificate must match the pin (a self-signed in-house cert is accepted only if it matches; host-name mismatch is never accepted). Without a pin, normal CA validation.
* **Server setup** (first run): server address (default `https://172.16.26.105:5443/`), optional cert pin, and a **setup PIN chosen by the IT administrator** (6–12 digits, stored as PBKDF2 verifier — nothing hard-coded). The screen is reachable only before a session exists on the phone and requires the setup PIN once set.

## 4. API client

`Services/Api/ApiClient.cs`: routes from `ApiRoutes`, JSON camelCase, enums as numbers. Headers on every call:
`X-Device-Id`, `X-App-Version` (`1.0.0+1`), `X-Device-Clock-Utc`, `Accept-Language` (en/hi), `Idempotency-Key` for GPS batches.
Bearer token with **single-flight refresh** (`SemaphoreSlim`; concurrent callers reuse the refreshed token; one retry after 401).
ProblemDetails `code` (root or `extensions.code`) → `ApiException.Code`. Classification:
transient = network, timeout, 5xx, 503 `DATABASE_UNAVAILABLE`, 429; permanent = other 4xx (kept with the error).

Assumptions about the server (contract does not state them explicitly — please confirm):
* `POST auth/refresh` returns a `LoginResponse` (new access + refresh token).
* `GET fuel/vehicles/{id}/last-odometer` returns a JSON number (or null). If it returns another shape the app silently falls back to the cached `VehicleDto.LastOdometerKm`.
* `GET visits/assigned`, `fuel/vehicles`, `attendance/mine`, `visits/mine`, `fuel/mine`, `notifications` return JSON arrays of the respective DTOs.
* Evidence multipart form field names are the camelCase property names of `EvidenceUploadMetadata` (`ownerType`, `ownerId`, `kind`, `sha256`, `capturedUtc`) plus file field `file`; enums are sent as numbers, `capturedUtc` in ISO-8601 "O" format.
* `POST notifications/{id}/read` with an empty JSON body.
* `POST fuel/{id}/receipt` (`FuelReceiptAttachRequest`) returns a `SubmitResult` (with `MissingEvidenceIds` for the receipt photo), like the other submits.

The API developer has been asked to honour the assumptions above (coordinator, 2026-11-18).

## 5. Offline-first synchronisation (ARCHITECTURE §6)

1. Every action (`AttendanceSubmit`, `DutyStart`, `DutyEnd`, `VisitCreate`, `VisitCheckIn`, `VisitActivity`, `VisitCheckOut`, `FuelSubmit`, `FuelAttachReceipt`) is written in **one SQLite transaction**: outbox row (exact Contracts DTO JSON) + evidence rows + local display row. The UI then says "Saved on device — pending office synchronisation".
2. **SyncEngine** (`Services/Sync/SyncEngine.cs`), one run at a time (`SemaphoreSlim`). Triggers: unlock/app start, resume, connectivity restored, successful login, manual *Sync now*, periodic timer (`SyncRetryIntervalMinutes`), and an Android **WorkManager** periodic job (≥ 15 min, network required) that also runs when the app is closed.
3. Per item, in creation order and **per owner in sequence** (create → check-in → activity → check-out; start → end): POST metadata (idempotent on the client GUID) → for every id in `MissingEvidenceIds` decrypt in memory and `PUT evidence/{id}` (multipart) → status `ReceivedByServer` only when nothing is missing (or the server's own status). If evidence is still missing the item goes back to `PendingUpload`.
4. Failures: transient → `UploadError` + exponential backoff with jitter (`BackoffCalculator`, 30 s … 15 min, uniform between floor and 2^(n-1)×30 s); permanent 4xx → `UploadError` with the server message, kept forever, retried only with *Retry now*. Network-down stops the run immediately.
5. **Crash safety**: rows left in `Uploading` (app killed mid-upload) revert to `PendingUpload` on the next DB open. Re-sending is safe because every POST/PUT is idempotent.
6. **GPS**: unsynced `LocalGpsPoint`s oldest first in batches of `GpsBatchSize` with a `BatchId` (stored on the rows and reused on retry, also sent as `Idempotency-Key`). Only ids in `AcceptedIds` are marked synced; `RejectedIds` are flagged and kept. Points of a duty whose `DutyStart` has not reached the server yet wait.
7. **Status poll** (`sync/status`, every 10 min or forced) updates `UnderVerification / Verified / Flagged / Rejected`, risk and reviewer remarks. The UI never shows *Verified* unless the server said so. Labels: Saved on device / Pending upload / Uploading / Received by server / Under verification / Verified / Flagged for review / Rejected / Upload error.
8. **Heartbeat** (`sync/heartbeat`, every 15 min): pending counts, storage, last sync/error, permission states, battery & integrity signals, app version. Response handles `ForceLogout`, revoked/blocked device, newer settings version and `UpdateAvailable`.
9. **Retention**: nothing unsynchronised is ever deleted. Server-confirmed *final* (Verified/Rejected) outbox rows older than 30 days, synced GPS older than 30 days and encrypted evidence copies 7 days after confirmation are pruned. When DB + evidence exceed 90 % of `MaximumOfflineStorageMB` the user sees a warning — still nothing is deleted.
10. **Settings**: `GET settings?knownVersion=` after login and whenever a response shows a newer version; stored encrypted; `SettingsSnapshot` returns the documented defaults from `SettingKeys` until something is downloaded and clamps nonsense values. Employees cannot edit them. Offline, the cached version keeps being used and its version is stamped on every transaction (`SettingsVersion`, `TrackingSettingsVersion`).

## 6. Location, signals and tracking

* `AndroidLocationService`: `FusedLocationProviderClient.getCurrentLocation(HIGH_ACCURACY)` with a timeout; `LocationManager` fallback. Returns **null** when no fix arrives — the transaction is saved with `Location = null` and a `GpsUnavailable`/`LocationServicesOff` diagnostic row. `IsMock` from `Location.isMock()` (API 31+) / `isFromMockProvider()`.
* `FieldContextService` applies policy: `BlockMockLocation=true` + mock fix → action blocked with a clear message and a `MockLocationDetected` event recorded; otherwise only flagged. `BlockRootedDevices` likewise. Ending duty is never blocked.
* `AndroidDeviceSignals` (risk signals, not proof): developer options, AppOps `OPSTR_MOCK_LOCATION` granted to any *visible* installed app (on Android 11+ package visibility hides most apps without `QUERY_ALL_PACKAGES`, which we deliberately do not request — the per-fix `isMock` flag is authoritative), root indicators (su/Magisk paths, `test-keys`), emulator heuristics, auto-time, battery/charging, network type.
* **Foreground service** `TrackingForegroundService` (`foregroundServiceType="location"`), started only by *Start Duty*, stopped by *End Duty*, logout, or when the duty window (`TrackingDutyStartLocal/EndLocal` in `TimeZoneId`) expires with `AutoEndDutyAtWindowEnd` → duty auto-ended with `EndReason = "DutyWindowExpired"`. Persistent notification "Orient Field Force — duty tracking active" with the time of the last fix. Interval = `GPSUpdateIntervalSeconds` (server-controlled). Each fix → `LocalGpsPoint` with battery, charging, provider, mock flag and settings version → GPS upload requested if online. A watchdog writes `GpsUnavailable` / `LocationServicesOff` / `PermissionDenied` rows when no fix arrives for 2 intervals — coordinates are never invented. `START_STICKY` + reload of the active duty if the OS recreates the service. Short partial wake lock (≤ 30 s) only while writing a point.
* **Duty start selfie**: when the server setting `RequireDutyStartSelfie` is true (`Domain.SettingKeys.RequireDutyStartSelfie`, default **false**), Start Duty first takes a front-camera selfie with the same face/brightness/sharpness checks (and liveness when `EnableLivenessCheck`). It is sent in `DutyStartRequest.Evidence` (`EvidenceKind.DutyStartSelfie`) and uploaded with `OwnerType.DutySession`.
* `BootReceiver` (`BOOT_COMPLETED`, `MY_PACKAGE_REPLACED`): restarts tracking if a duty is still active.

### Honest limitations of background tracking

Tracking **cannot be guaranteed under all OS conditions**:
* **Doze / App Standby**: a foreground service with location updates keeps running in Doze, but fix frequency can be reduced and network access deferred; GPS uploads wait until the phone is awake/online (points are kept).
* **OEM battery killers** (Xiaomi/MIUI, Oppo/ColorOS, Vivo, Realme, Samsung "deep sleeping apps", OnePlus): may kill the process or block auto-start despite a foreground service. Mitigation: the app asks for "unrestricted battery" (`REQUEST_IGNORE_BATTERY_OPTIMIZATIONS`); IT must also allow *Autostart* and disable *Battery saver for this app* per device (see test procedure). The server detects gaps (stale GPS alerts) — the app never fills them.
* **Background location**: without "Allow all the time" (`ACCESS_BACKGROUND_LOCATION`), Android 10+ stops delivering location to a service started while the app was in the background; with Android 11+ the user must pick it on a settings page. The duty screen warns when it is missing.
* **Android 12+**: a foreground service cannot be started from the background (WorkManager/boot) except via allowed exemptions. `BOOT_COMPLETED` is an exemption, but location access still needs "Allow all the time". If refused, a `PermissionDenied` diagnostic is stored and tracking resumes when the employee opens the app. The WorkManager job therefore never starts tracking; it only syncs and enforces the duty window.
* **Android 14+**: `FOREGROUND_SERVICE_LOCATION` permission and a declared type are mandatory (done); starting requires a location runtime permission at that moment.
* **Android 15+**: `BOOT_COMPLETED` cannot start some FGS types (dataSync, camera, mediaPlayback, …); `location` is currently not in that list but this may change — re-test on new Android versions.
* Force-stop by the user (Settings → Force stop) cancels everything including WorkManager until the app is opened again.

## 7. Camera, image checks, liveness, OCR

* `CameraCapturePage` (CommunityToolkit `CameraView`): front camera for selfies, back camera for documents; no gallery access.
* Each capture is decoded, EXIF-rotated, scaled to `PhotoMaxDimension`, re-encoded with `PhotoCompressionQuality`, then checked: brightness (too dark < 0.18, over-exposed > 0.90), sharpness = variance of Laplacian on a 512 px grayscale copy (documents ≥ 0.30 score, selfies ≥ 0.12), faces via `android.media.FaceDetector` (selfie must contain exactly 1 face when `EnableFaceVerification`). Failure → immediate retake message (also spoken if voice guidance is on).
* **Liveness** (`EnableLivenessCheck`): after a good selfie the employee is given an active challenge and frames are sampled **continuously for up to ~9 s**, passing as soon as the motion is seen (not a single before/after snapshot — that failed even when the employee did move). The challenge is chosen by the server setting **`LivenessMode`**:
  * `head` (default) — turn the head to one side (or move closer). Detected by the ML Kit head-yaw angle (≥ 16°), or, with no yaw data, a ≥ 6 % centre shift / ≥ 14 % size change confirmed over two frames.
  * `blink` — blink the eyes, detected by the ML Kit eye-open probability going open → closed → open. If the device detector has no eye data, it automatically falls back to the head-turn challenge so the employee is never stuck.
  * `any` — either a head turn or a blink passes.
  * Logic is the pure `LivenessChallenge` state machine (`Core/FaceTracking.cs`), unit-tested in `LivenessChallengeTests`. *Limitation*: defeats a static printed photo, **not** a replayed video; it is a risk signal (`LivenessPassed`) for server review.
* **Face detection**: the face-count quality gate uses `android.media.FaceDetector` (upright frontal faces). The liveness/auto-capture stream uses **ML Kit face detection** (`Xamarin.Google.MLKit.FaceDetection`, classification on) for head-Euler-Y and eye-open probability, falling back to `android.media.FaceDetector` (centre/size only) when ML Kit cannot initialise.
* **Fuel step 5 auto-selfie**: no shutter button. Frames are captured continuously (~3/s), faces detected; once exactly one face is stable (< 8 % movement) for 1.5 s a countdown completes and the frame is checked and used automatically. A manual button appears only after 20 s. The fuel selfie's `EvidenceRef.ManualCapture` is sent as `true` when the manual fallback was used and `false` when auto-captured (null for all other evidence); the confirmation summary also shows it.
* **OCR** (ML Kit bundled Latin): plate (normalised with `Domain.VehicleNumber`, position-aware O/0, I/1, S/5, B/8, Z/2 fixes, two-line plates, match against the cached vehicle list with ≤ 1 edit), odometer (digits only, tenths dropped, TRIP/clock lines ignored, rollback / large-jump warning vs. last known odometer), pump display (labels RATE/VOLUME/AMOUNT, or search for the triple satisfying `FuelMath.IsConsistent` within `FuelCalculationTolerance`), receipt (bill number, date, amount, station). Every value is editable (`EnableManualCorrection`); a changed value needs a reason (`RequireCorrectionReason`) and becomes `OcrValue { DetectedText, Confidence, FinalValue, WasCorrected, CorrectionReason, Source }`. Receipt can be deferred when `AllowDelayedReceiptHours > 0`.
* **Deferred receipt**: Fuel History shows "Receipt due by …" / "overdue" and an **Attach receipt** button on entries whose receipt was deferred on this phone. It uses the in-app back camera + receipt OCR (bill number, date, station — each editable; a changed bill number needs a reason when `RequireCorrectionReason`, and is locked to the OCR value when `EnableManualCorrection=false`). It is queued as outbox operation `FuelAttachReceipt` → `POST fuel/{id}/receipt` (`FuelReceiptAttachRequest`) with the **same owner id** as the fuel entry, so the sync engine sends it only after the original `FuelSubmit` is confirmed; the photo is then uploaded with `OwnerType.Fuel`. A reminder banner appears on Home when the next deferred receipt is overdue or due within 25 % of `AllowDelayedReceiptHours` (at least 6 h), and always on Fuel History while receipts are pending. The pending state and deadline come from the server (`FuelTransactionDto.ReceiptPending` / `ReceiptDueUtc` in `fuel/mine`), so this also works for entries made on another phone or before a reinstall. The local flag is used until the entry is synced; after that the server value wins. Rows with a queued, unsynced attach are not overwritten. Without a server deadline the app uses capture time + `AllowDelayedReceiptHours`.

## 8. Permissions (manifest) and why

| Permission | Why |
|---|---|
| INTERNET, ACCESS_NETWORK_STATE | API calls; connectivity-triggered sync |
| ACCESS_FINE_LOCATION, ACCESS_COARSE_LOCATION | Geotag attendance/visits/fuel; duty tracking |
| ACCESS_BACKGROUND_LOCATION | Duty tracking with screen off / app in background; restart after reboot |
| FOREGROUND_SERVICE, FOREGROUND_SERVICE_LOCATION | Location foreground service (Android 14 rules) |
| POST_NOTIFICATIONS | Tracking notification (Android 13+) |
| CAMERA | In-app photos only |
| RECORD_AUDIO | Speech-to-text dictation of visit notes |
| RECEIVE_BOOT_COMPLETED | Restart tracking if duty still active |
| WAKE_LOCK | Bounded wake lock while storing a fix; WorkManager |
| REQUEST_IGNORE_BATTERY_OPTIMIZATIONS | Ask the employee to exempt the app (never forced) |
| REQUEST_INSTALL_PACKAGES | In-app APK update |
| USE_BIOMETRIC / USE_FINGERPRINT | Added by AndroidX.Biometric (quick unlock, device-unlock check before salary slips) |
| WRITE_EXTERNAL_STORAGE (`maxSdkVersion=28`) | Salary slip *Download* on Android 8–9 only; Android 10+ uses MediaStore Downloads without any storage permission |

A **prominent disclosure screen** (`PermissionDisclosurePage`) explains — before any location request — that location is collected for attendance/visit/fuel and in the background **only while on duty**, that a notification is always shown, and where the data goes; then it requests foreground location, notifications, background location ("Allow all the time" hint) and camera, and offers the battery exemption.

## 9. App update & branding (§12)

* On sign-in and when the heartbeat reports `UpdateAvailable`: `GET app/latest?platform=android&versionCode=N`. Dialog with release notes (Hindi notes when Hindi is selected). **Mandatory** (`UpdateRequired`): Home blocks every function except *Pending Uploads* (sync keeps running); the requirement is cached so it also applies offline.
* Download to `cache/updates/*.apk`, verify SHA-256 (and size) against `Release.Sha256`; mismatch → file deleted. Install via `FileProvider` (`com.orientfashions.fieldforce.updates`, only `cache/updates/` exposed) + `ACTION_VIEW application/vnd.android.package-archive`; the "install unknown apps" permission is requested if needed. Android verifies that the APK signature matches.
* Company profile `GET settings/company` and logo `GET settings/company/logo` (anonymous) are cached (logo checked against `LogoSha256`) and shown on login, home and about — offline too. Until downloaded, a neutral app mark is shown (no fake company logo).

## 10. Localisation & voice

English + Hindi resx; `LocalizationManager` switches at runtime (login/unlock header button, Settings), bound with `{loc:Tr Key}`. `Accept-Language` follows the choice. Optional `TextToSpeech` voice guidance (setting `EnableVoiceGuidance` + per-user switch) for key instructions in the selected language (hi-IN voice when installed); everything works without it.

## 11. What is implemented vs. limited

Implemented end-to-end: encrypted DB/evidence, server setup with setup PIN and cert pin, login/forced password change/forgot password/offline unlock (password, PIN, biometric), disclosure & permissions, home dashboard, attendance, duty (+ optional duty-start selfie) + foreground tracking + auto-end, visits (create/assigned/check-in/activity with checklist, photos, dictation/check-out), 6-step fuel wizard with OCR + auto-selfie, fuel history with deferred-receipt attach + reminders, my attendance, my route (list, gaps marked, no map), pending uploads with retry, notifications, settings/about/update/logout, sync engine with WorkManager.

Not implemented / limitations:
* Map view for *My Route* (optional by spec — a list is shown; no fake map).
* Voice-note recording (`EvidenceKind.VisitVoiceNote`) — only speech-to-text dictation; `RECORD_AUDIO` is used for that.
* Receipt PDF (`FuelReceiptPdf`) — only photos (no file picking by design).
* Biometric unlock is a UI gate (not a Keystore key bound to biometrics).
* Device signals are heuristics (see §6).
* Not yet exercised against the real server (built in parallel); assumptions listed in §4 and §13.9.
* Enterprise modules (§13) are **build-verified and unit-tested (pure logic) only** — no device or server run yet.

## 12. Physical-device test procedure

Prerequisites: Android 8.0+ phone with Google Play services (also test one without, e.g. some Huawei), the server reachable over Wi-Fi/VPN, an employee with temporary password, at least one reporting location near the test site, a vehicle assigned.

1. **Install**: `dotnet build src/Orient.Mobile -f net10.0-android -c Debug -t:Install` (USB debugging) or `adb install -r bin/Debug/net10.0-android/com.orientfashions.fieldforce-Signed.apk`.
2. **Server setup**: enter server URL, (optionally) the cert SHA-256 (`openssl x509 -in server.cer -outform der | openssl dgst -sha256`), set setup PIN, *Test connection* → HTTP 200 from `/health`.
3. **First login** with temporary password → forced password change → disclosure → grant "While using", notifications, choose **Allow all the time**, camera → battery exemption → set PIN/biometric → Home shows name, code, statuses, company logo.
4. **OEM settings** (Xiaomi/Oppo/Vivo/Samsung): enable *Autostart*, battery *No restrictions*, lock the app in recents. Record the phone model in the test sheet.
5. **Attendance online**: mark check-in with selfie (try: covering camera → "too dark"; two people → "more than one face"; liveness prompt). Verify Pending Uploads shows *Received by server* then *Under verification/Verified* only after the server reports it.
6. **Offline**: airplane mode → attendance, new visit + check-in + activity + check-out, fuel entry → all "Saved on device"; kill the app; reopen (offline unlock with PIN) → items still pending; disable airplane mode → automatic sync; verify no duplicates on the server (idempotency) by toggling network during an upload.
7. **Duty tracking**: Start duty → notification appears; lock the screen; walk/drive 30–60 min; check notification time updates, *My Route* points at the configured interval, GPS uploads. Turn location off for 10 min → `Location turned off` rows, no invented points. Reboot during duty → tracking restarts (if "all the time" granted). Set the duty window end a few minutes ahead → duty auto-ends with `DutyWindowExpired`.
8. **Mock location**: enable a mock-location app in developer options → attendance blocked with message (BlockMockLocation=true) and `MockLocationDetected` event visible in My Route / server.
9. **Deferred receipt**: submit a fuel entry with "Receipt not available now" → Home/Fuel History reminder → *Attach receipt* (offline too) → verify on the server that it arrives after the fuel entry and the photo has `OwnerType.Fuel`. **Duty selfie**: set `RequireDutyStartSelfie=true` on the server → Start Duty asks for a selfie.
10. **Fuel wizard**: plate/odometer/pump/receipt OCR in daylight and at night; edit a value → reason required; odometer lower than last → rollback warning; step 5 auto-capture without touching the screen; cover the face for 20 s → manual button appears and summary shows the manual note.
11. **Device revoked**: revoke the device in the portal → next sync → app returns to login, offline unlock no longer possible, pending items remain.
12. **App update**: publish versionCode 2 in the portal (optional and mandatory) → dialog, download, hash check, installer; a tampered APK hash → "integrity check" error.
13. **Language**: switch to हिंदी on login and in Settings; check every screen, notifications and status labels.
14. **Battery/Doze**: `adb shell dumpsys deviceidle force-idle` during duty, then `unforce`; confirm points continue (possibly less frequently) and upload afterwards.
15. **Access / dynamic menu** (§13.1): sign in online → Home shows only the tiles your role allows (compare with the portal's
    permission matrix). In the portal deny e.g. `leave.apply` for the employee → next sync (or Home → *Refresh permissions*)
    removes *Apply Leave*; opening it from the back stack shows "You do not have permission". Switch to हिंदी → tile titles in
    Hindi. Airplane mode + wait beyond `OfflinePermissionValidityHours` → only Pending Uploads, Settings and Messages remain,
    with the "Offline access has expired" banner. Set the phone clock *back* → the same (an untrusted clock counts as expired).
16. **Leave apply** (online and offline): Short leave — date defaults to today, choose from/to time → duration shown; a time
    outside the shift or longer than `ShortLeaveMaximumHours` shows the rule message before saving. Full day — 3 days from a
    Friday with Sunday off → To date per the calendar; a holiday in between is skipped (WorkingDays). With
    `AllowChangeFromDate=false` the From date is locked to today. Purpose *Marriage* → *Marriage of* picker; *Medical* →
    attach a camera photo and a PDF. Save offline → My Leave shows "Saved on device"; reconnect → "Received by office", then
    the server status. An overlapping second request (even offline) is refused. Server 4xx → Pending Uploads shows the error.
17. **My Leave**: balance shows "Not maintained" for a type HR has not loaded; withdraw a pending request; reply to a
    clarification; a rejected request shows the reason, an approved one shows "Approved by".
18. **Leave approvals** (supervisor): approve online; reject without a reason → refused; airplane mode → reject with reason →
    "Pending — not final until the server confirms"; reconnect → "confirmed by the server"; a decision the server refuses
    (e.g. already decided by HR) stays visible with the error.
19. **Salary slips**: opening asks for the phone's fingerprint / screen lock (or the app PIN/password on phones without a lock
    screen). Wrong card / DOB / DOJ → one generic message; repeat until lockout → "Try again after hh:mm". Correct → months
    newest first; *View* opens a PDF viewer (after returning, check that no copy remains:
    `adb shell run-as com.orientfashions.fieldforce ls cache/shared/slipview`); *Download* (only with `salaryslip.download`) →
    file in Downloads. Wait longer than `SalarySlipVerificationExpiryMinutes` → the list asks to verify again. Offline →
    "needs an internet connection" unless `SalarySlipOfflineCacheEnabled=true` (then viewed slips open offline; logout wipes
    `files/slipcache`).
20. **Messages**: send Normal / Important / Emergency broadcasts from the portal; within one sync (or *Sync Now*) each produces
    a notification on its channel with its own tone (check *Settings → Apps → Orient Field Force → Notifications*: three
    channels). Silent / DND → no sound (expected, not a defect). Emergency → red banner on Home until acknowledged;
    *Acknowledge* offline → queued, reaches the server after reconnect (portal report shows Acknowledged). Search, priority /
    category / unread filters work offline. Unread badge on the Messages tile. Close the app for > 15 min and send a message →
    the WorkManager job polls and notifies (timing decided by Android).
21. **New broadcast / reports** (supervisor/HR): only target kinds allowed by `broadcasts/meta`; the result shows the resolved
    recipient count; scheduling only with `broadcast.schedule` + `BroadcastAllowScheduling`. Reports list Delivered / Read /
    Acknowledged counts.
22. **Device monitoring during duty**: start duty → toggle Wi-Fi and mobile data → after sync the portal's security dashboard
    shows WifiDisconnected / MobileDataLost / InternetUnavailable / …Restored with "Connectivity interrupted — reason not
    confirmed". Revoke location permission during duty → notification "Location not available" + PermissionRevoked
    (UserPermission); location services off → LocationServiceOff (DeviceSetting); indoors without a fix → FixUnavailable
    (Unknown); fix returns → LocationRestored with coordinates. Restrict the app in battery settings (Android 9+) →
    BackgroundRestricted. Rooted / userdebug test phone or developer options on → RootIndicator / DeveloperOptionsOn
    ("indicator only"). A server 4xx for an event → visible under Pending Uploads with the reason and *Retry now*.

---

## 13. Enterprise modules (ENTERPRISE_MODULES_DESIGN §9)

### 13.1 Access control and dynamic Home
* `AccessService` downloads `GET access/me` after every **online** sign-in (`RequirePermissionRefreshAtLogin`), whenever
  `sync/status` or `sync/heartbeat` return an `AccessVersion` different from the cached one, every
  `PermissionCacheExpiryMinutes`, and after any **403** (ApiClient raises `Forbidden`; debounced 30 s). The snapshot
  (permissions, scope, menu, `ValidUntilUtc`) is stored in `LocalAccessSnapshot` inside the SQLCipher DB and wiped on
  sign-out. A 403 on `access/me` itself stores an empty snapshot (deny all). A **404** on `access/me` (server without the
  module) marks the snapshot *legacy*: the classic full menu, server-side checks only.
* Expiry uses `SessionService.TrustedUtcNow` (`Core/TrustedClock`); an untrusted clock counts as expired. After
  `ValidUntilUtc` offline only `pending_uploads`, `settings` and `inbox` remain (`MenuMap.OfflineExpiredKeys`; inbox still
  needs `broadcast.view` in the cached snapshot).
* Before the first snapshot exists (e.g. right after updating the app and before the next online contact) only Pending
  Uploads and Settings are available — deny unless explicitly permitted.
* Home tiles come from `AccessRules.BuildMenu`: `DynamicMenuEnabled=true` ⇒ the server's `Menu` (order, Hindi/English
  titles, badges) restricted to keys the app knows **and** the snapshot permits; `false` ⇒ the app's `MenuMap` filtered by
  permissions. Pending Uploads and Settings always show. The Duty tile is added while a duty is active (ending duty is never
  blocked). Badges: Messages = local unread count, Leave Approvals = cached requests without a local decision, Pending
  Uploads = local count, others = server badge.
* **Deep-link protection**: every guarded view model declares `MenuKey`; `ViewModelPage.OnAppearing` calls
  `PageGuard.CheckAsync` before anything loads (also for the existing attendance, duty, visits, fuel, my attendance and my
  route pages). Denied ⇒ message + back. Feature checks inside pages use `AccessService.Has` (e.g. `salaryslip.download`,
  `broadcast.schedule`, `leave.withdraw`).

### 13.2 Leave
* Pages: **LeaveApplyPage** (`leaveapply`), **MyLeavePage** (`myleave`), **LeaveApprovalsPage** (`leaveapprovals`).
* Masters (`leave/masters`: identity block, types, purposes — already eligibility-filtered, holidays, policies, settings),
  balance and approvals are cached in `LocalMasters` (`leave.*`); own requests in `LocalLeave`.
* Validation / To-date use the linked `LeaveCalendar` / `LeaveCalculator` / `LeaveRules` with `LeaveFormLogic.RulesFor`
  (settings + the chosen type's policy). "Today" = trusted clock in `TimeZoneId`. Requests saved on the phone but not yet
  accepted count as *PendingApproval* for the overlap and monthly-limit checks.
* Submit ⇒ outbox `LeaveCreate` (+ `LeaveAttachment` with the same owner, so it is sent after the request) with the new
  `LeaveRequestId`. Attachments (camera JPEG or picked PDF/JPEG ≤ 5 MB, `%PDF` checked) are AES-GCM encrypted with the
  evidence key until uploaded (`POST leave/{id}/attachments`, multipart fields = camelCase `LeaveAttachmentUploadMetadata`),
  then deleted. Display: "Saved on device" → "Pending upload" → server status; refusals stay in Pending Uploads.
* Withdraw / clarification reply ⇒ outbox `LeaveWithdraw` / `LeaveRespond` with intent GUIDs. Decisions ⇒ `LeaveDecision`
  with `DecisionIntentId`, shown as "Pending — not final until the server confirms" until the `LeaveActionResult` arrives;
  reject / clarify require remarks.

### 13.3 Salary slips
* Menu route `salaryslips` = **SalarySlipVerifyPage**: device unlock (AndroidX BiometricPrompt with
  `BIOMETRIC_WEAK | DEVICE_CREDENTIAL`; AndroidX falls back to the confirm-credential screen on older Android; the app PIN /
  password is used when the phone has no secure lock screen; valid 5 min), then Card Number / DOB / DOJ →
  `POST salary-slips/verify`. One generic error text; `LockedUntilUtc` shown. The grant lives only in `SalaryGrantHolder`
  (memory) until its `ExpiresUtc` (trusted clock) and is sent as `X-SalarySlip-Grant`. Entered values are cleared after each
  attempt and never stored, logged or audited.
* **SalarySlipListPage** (`salarylist`): months newest first (`SalarySlipHistoryMonths`), available / not available.
  *View* downloads `?disposition=inline` into `cache/shared/slipview/<random>.pdf`, opens `ACTION_VIEW application/pdf`
  through the FileProvider (`cache-path shared/`, read grant only) and deletes the copy when the page re-appears / closes and
  on sign-out. *Download* (`salaryslip.download` + `SalarySlipDownloadEnabled` + `CanDownload`) uses
  `?disposition=attachment` and MediaStore Downloads (Android 10+; Android 8–9: public Downloads with
  `WRITE_EXTERNAL_STORAGE`).
* `SalarySlipOfflineCacheEnabled=true` (server setting **and** list flag): viewed slips are kept in `files/slipcache` AES-GCM
  encrypted (evidence key, slip id as associated data) and the list in `LocalMasters salary.list`; otherwise any cache is
  wiped. Everything is wiped on sign-out.

### 13.4 Broadcast
* **InboxPage** (`inbox`): cached `LocalBroadcast` rows; search, priority / category / unread filters (`InboxFilter`),
  unacknowledged emergencies first. Tapping a message expands it and marks it read (`BroadcastRead` outbox row);
  *Acknowledge* queues `BroadcastAck` with a new `AckId` (works offline). Attachments are downloaded on demand into the
  shareable cache and opened in a viewer.
* Polling: `broadcasts/inbox?since=` on every sync run (manual, timer, connectivity, **WorkManager** job) and after sign-in;
  each new unread message raises a local notification on `NotificationChannels.For(priority)` (at most 10 per poll). Tapping
  it opens the inbox after unlock (`NotificationRouting`). Home shows a red banner for an emergency not yet acknowledged/read.
* **BroadcastCreatePage** (`broadcastcreate`, any `broadcast.create.*`): `broadcasts/meta` decides categories, allowed target
  kinds and selectable items; scheduling only with `CanSchedule` + `broadcast.schedule` + `BroadcastAllowScheduling`; expiry,
  require-ack. Sends directly when online (shows `ResolvedRecipientCount`); a transport failure queues the same `BroadcastId`
  (idempotent) in the outbox. The contract has no attachment field ⇒ no attachment on mobile create.
* **BroadcastReportsPage** (`broadcastreports`): `broadcasts/sent` with counts; tap ⇒ `broadcasts/{id}/report`.
* **Push decision: no Firebase in this build.** Adding `Xamarin.Firebase.Messaging` would pull a second large AndroidX /
  Play-services graph into a project pinned to exact AndroidX versions for a warning-free build, and FCM needs either
  `google-services.json` or `FirebaseOptions` (application id, API key, project id, sender id), which neither the contracts
  nor the mobile-visible settings deliver. `IPushTokenProvider` with `NoPushTokenProvider` (`IsSupported=false`) is
  registered; `EnterpriseSync.RegisterPushTokenAsync` already posts `devices/push-token` for any provider that returns a
  token. Consequence: messages arrive at the next sync (≤ `SyncRetryIntervalMinutes` while the app runs; WorkManager ≥ 15
  min and deferred by Doze / OEM battery managers when the app is closed).

### 13.5 Notification channels and tones
`orient_normal` (default importance, `tone_normal.wav`), `orient_important` (high, `tone_important.wav`, short vibration),
`orient_emergency` (high — the maximum Android allows for a channel — `tone_emergency.wav`, long vibration, category alarm,
in-app banner + acknowledgement). Tones are synthesised sine chimes generated by `tools/generate_tones.py` (Python standard
library only) into `Platforms/Android/Resources/raw`. Audio usage = *notification*; no DND bypass is requested, so silent
mode / do-not-disturb / the user's channel settings are respected and a sound is **not guaranteed**. A channel's
sound/importance cannot change after Android created it (user changes win).

### 13.6 Device security monitoring (during an open duty)
* **Connectivity** (`DeviceMonitoringService` + `ConnectivityTracker`): Android `ConnectivityManager.NetworkCallback`
  (INTERNET networks; Wi-Fi / cellular transports; `NET_CAPABILITY_VALIDATED`) ⇒ WifiDisconnected/Connected,
  MobileDataLost/Restored, InternetUnavailable/Restored; ApiClient transport failures ⇒ ServerUnreachable (no HTTP answer
  while the OS reports internet) / ApiConnectionFailed (5xx), throttled 5 min; SyncDelayed once when items wait > 30 min.
  The first 10 s after start only set the baseline. Events are recorded only while a duty is open and
  `DetectConnectivityLoss` is on. Loss events are displayed as "Connectivity interrupted — reason not confirmed".
* **GPS integrity** (`GpsIntegrityMonitor`, called by the tracking service on every fix and watchdog tick):
  PermissionDenied / PermissionRevoked (UserPermission), LocationServiceOff (DeviceSetting), BackgroundRestricted
  (`ActivityManager.isBackgroundRestricted`, BackgroundRestriction), FixUnavailable (cause **Unknown** — signal loss is never
  claimed), AccuracyLow (> `LocationAccuracyThreshold`), LocationRestored (with the real fix), MockLocationFlag
  (`DetectMockLocation`, at most every 10 min). Coordinates only from real fixes. A loss posts a local notification to the
  employee (orient_important); a restore posts a short normal notice. The existing tracking diagnostic rows are unchanged.
* **Device indicators** (`DeviceIndicators`): su/Magisk paths, `test-keys`, `ro.debuggable` (via `SystemProperties`, null when
  the OS blocks the lookup), build type eng/userdebug, developer options (+ USB debugging), debugger attached ⇒
  RootIndicator / DeveloperOptionsOn / DebuggerAttached with "Indicator only (not proof)". Reported when the set changes (at
  sign-in, duty start, permission change; at most every 6 h). Permission changes (location, background, services,
  notifications, camera) ⇒ PermissionChanged.
* **Audit events** (`SecurityEventService.AuditAsync`): attendance initiated, selfie/photo captured, saved locally (every
  outbox write: operation + owner id), OCR value corrected (field names only), offline unlock, leave apply / withdraw /
  reply / decision, salary verify / view / download (never values), broadcast acknowledge / create. `OfflineEventFlag` and
  the device time are set; secrets and document contents are never included.
* **Queue**: `LocalSecurityEvent` (encrypted DB), unique `EventId`, batches of 100 to `security/device-events` and
  `security/audit-events`. Per id: accepted / duplicate ⇒ synced (pruned after 7 days); rejected ⇒ kept, listed in Pending
  Uploads with code/message and *Retry now*; unanswered ⇒ retried with the same id. A whole-batch 4xx (incl. 404 from a
  server without the endpoint) marks the batch rejected (visible, retryable). Pending events of one employee block another
  employee's sign-in on the phone, like pending outbox rows.

### 13.7 Sync order (Module 9)
`SyncEngine.RunAsync`: connectivity check → device permission check (`EnterpriseSync.CheckPermissionsAsync`) → outbox
(incl. leave / broadcast operations; enterprise rows are not part of the `sync/status` poll and are pruned 30 days after
server confirmation) → GPS batches → security / audit events → broadcast inbox → `sync/status` + heartbeat (collect
`AccessVersion`) → access refresh → cleanup. After every run `SyncDelayed` is evaluated.

### 13.8 Pages and routes
| Route | Page | Guard (menu key) |
|---|---|---|
| `leaveapply` | LeaveApplyPage | `leave_apply` |
| `myleave` | MyLeavePage | `leave_mine` |
| `leaveapprovals` | LeaveApprovalsPage | `leave_approvals` |
| `salaryslips` | SalarySlipVerifyPage (+ device unlock) | `salary_slips` |
| `salarylist` | SalarySlipListPage | `salary_slips` |
| `inbox` | InboxPage | `inbox` |
| `broadcastcreate` | BroadcastCreatePage | `broadcast_create` |
| `broadcastreports` | BroadcastReportsPage | `broadcast_reports` |
| `teamtracking` | TeamTrackingPage (list of `tracking/latest`, no map) | `team_tracking` |

### 13.9 Contract assumptions / gaps (please confirm with the API)
* `GET leave/mine`, `leave/approvals` and `broadcasts/sent` have no wrapper DTO in Contracts — the app expects **JSON arrays**
  of `LeaveRequestDto` / `BroadcastSentItemDto`.
* `POST leave/{id}/attachments`, `broadcasts/{id}/read` and `broadcasts/{id}/ack` have no result DTO — any 2xx is success.
* Multipart field names for leave attachments: camelCase `LeaveAttachmentUploadMetadata` properties + file part `file`.
* `BroadcastCreateRequest` has no attachment ⇒ none on mobile.
* Salary verify failures may come as `200 {Verified:false, LockedUntilUtc}` (lock time shown) or as a 4xx (generic message
  only — a ProblemDetails body cannot carry `LockedUntilUtc`). An invalid / expired grant should be **403** (a 401 makes the
  app refresh its access token first).
* No push configuration (FCM options) in contracts / settings ⇒ polling only (§13.4).

### 13.10 Verification status
Build-verified (`net10.0-android`, Debug and Release, 0 warnings / 0 errors) and the pure logic is unit-tested. **Nothing of
§13 has run on a device, emulator or against the real enterprise API yet** — use test steps 15–22 of §12.
