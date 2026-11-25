# Orient Smart Field Force — Background workers (`src/Orient.Workers`)

Windows Service (`Microsoft.Extensions.Hosting.WindowsServices`, service name `OrientWorkers`) hosting five periodic jobs. The
business logic lives in `Orient.Infrastructure` (`Verification/VerificationProcessor`, `Operations/MonitoringService`,
`Operations/RetentionService`, `Operations/NotificationService`) so it is covered by the integration tests against SQL Server 2014.

## Resilience model (all jobs)
* Each job is a `BackgroundService` (`PeriodicJob`) with its own interval and a random 1–10 s start offset.
* Any failure is logged; the next attempt is delayed exponentially (interval × 2ⁿ, max 15 min). SQL Server or Ollama outages never
  stop the service — it resumes automatically. Database outages are logged as warnings (`DbAvailability.IsUnavailable`).
* **Multiple instances are safe**: work is claimed with `UPDATE TOP (n) … OUTPUT … FROM … WITH (READPAST, ROWLOCK)`. For verification the
  owner's `UpdatedUtc` doubles as a **lease** while `VerificationStatus = UnderVerification` (claimed rows get `UpdatedUtc = now + LeaseMinutes`
  and are invisible to other instances until it expires; crashed work is therefore retried automatically). The outbox uses `Status = 1`
  (Sending) + `NextAttemptUtc` as its lease. Monitoring is idempotent (alert dedup keys); retention procedures are safe to repeat.
* Jobs can be switched off per server: `Workers:Jobs:{Verification|Monitoring|Retention|Notification} = false`.

## a) VerificationJob — `Workers:Verification`
| Setting | Default | Meaning |
|---|---|---|
| IntervalSeconds | 30 | poll interval (the queue is drained while full batches come back) |
| BatchSize | 10 | records claimed per pass (fuel first, then attendance, visits, duty) |
| LeaseMinutes | 15 | processing lease |
| OcrRetryMinutes / OcrMaxWaitHours | 10 / 6 | when Ollama is unreachable the record is retried every 10 min; after 6 h (since server receipt) it is finalised **without** server OCR and a `SERVER_OCR_UNAVAILABLE` result (passed, explanation) is recorded |
| NearDuplicateWindowDays | 90 | look-back window for perceptual-hash comparison |
| SelfieNearDuplicateMaxDistance / DocumentNearDuplicateMaxDistance | 4 / 6 | dHash Hamming thresholds (selfies are stricter: the same person in the same office legitimately looks alike) |
| AlertRiskLevel | High | risk level from which an `AppAlert` is raised and supervisors are notified (fuel also uses setting `FuelAlertThreshold`) |

Per record (`UnderVerification`):
1. **Selfie check** (setting `EnableFaceVerification`): Ollama `qwen2.5vl:7b` counts faces (`AppEvidence.ServerFacesDetected`, which then
   overrides the device count in the selfie rule) and detects photos of screens/prints (`PHOTO_OF_SCREEN`, 30 points, source `AI`).
2. **Fuel server OCR** (setting `EnableServerOCR`): number plate, odometer, pump display, receipt photo → `AppFuelOCRResult` (Source Server,
   model, duration, `AgreesWithFinal`); each image is read once (rows are the memo). The values feed `FuelFraudRules` (`OCR_DISAGREEMENT`).
3. **Image re-use**: byte-identical SHA-256 (declared or stored) in other owners + dHash near-duplicates within the window.
4. **Full rule pass** with the same `RuleContextLoader` the API uses (geofence target, same-day duplicates, previous refill, vehicle profile,
   duplicate bills, overlapping visits, party history, …) → a new append-only `AppVerificationResult` pass (all rows share one `EvaluatedUtc`;
   the newest pass is current), `RiskScore`, `RiskLevel`, `Flags` on the owner.
5. Final status **Verified** (no failed rule) or **Flagged** (any failed rule) — never "fraud". Timeline rows get the status.
6. Fuel: one `AppFuelFraudAlert` per failed fuel rule (explanation, score, related transaction for duplicate bill / odometer rollback);
   Verified fuel updates `AppVehicleMaster.LastAcceptedOdometerKm` (never backwards).
7. `usp_AppAlert_Raise` (dedup key `{AlertType}:{OwnerType}:{id}`): MockLocation, SuspiciousImageReuse, DeviceIntegrity, AttendanceOutsideGeofence,
   VisitLocationAnomaly, DuplicateReceipt, OdometerRollback, FuelQuantityAnomaly, and FuelFraudRisk / high-risk alert + `AppNotification`
   to the employee's manager.
8. `Ollama:Enabled = false` ⇒ AI steps are skipped immediately (recorded as `SERVER_OCR_UNAVAILABLE`, "disabled by configuration").

## b) MonitoringJob — `Workers:Monitoring` (every 300 s)
| Check | Source | Alert (type, dedup key) |
|---|---|---|
| Auto-close duty | active `AppDutySession` past `TrackingDutyEndLocal` of its start date (effective per employee, `AutoEndDutyAtWindowEnd`) | none; `Status = AutoClosed`, `EndReason = DutyWindowExpired`, timeline `DutyEnd` |
| Connectivity gap (server-observed) | on duty, no GPS upload/heartbeat/request for `ConnectivityGapAlertMinutes` (30). Title/text: "Connectivity interrupted — reason not confirmed"; Details "Server-observed communication gap (cause not confirmed)" | **ConnectivityGap (19)** `ConnectivityGap:emp:{id}:{date}`. Replaces DeviceOfflineTooLong for the same condition (no double alert); with `SecurityAlertEnabled=false` the old DeviceOfflineTooLong (`OfflineAfterMinutes`) is raised instead |
| GPS gap during duty | on duty, device in contact but newest stored fix older than max(`GPSGapAlertMinutes`, interval × `GpsGapFactor` + `SyncRetryIntervalMinutes`); Details "Device-reported location failure" when the last tracking event was GpsUnavailable/PermissionDenied/LocationServicesOff, else server-observed | **GpsGapDuringDuty (20)**; replaces GpsNotUpdating (old type when `SecurityAlertEnabled=false`) |
| Location permission revoked | device-reported `AppGPSIntegrityEvent` PermissionRevoked/PermissionDenied (Source D) in the last 24 h while a duty is open | **LocationPermissionRevoked (21)** `…:{date}`, Details "Device-reported permission change" |
| Device-reported location risk | device-reported GPS integrity events with RiskLevel ≥ `MockLocationRiskThreshold` in the last 24 h (server-side analysis of GPS batches raises the same type in the API) | **SuspiciousLocationJump (22)** `SuspiciousLocation:emp:{id}:{date}` — indicator, not proof |
| Leave pending too long | `AppLeaveRequest` Status 2 older than `LeavePendingAlertHours` | **LeavePendingTooLong (25)** `…:{requestId}` + notification to the current-level approver |
| Low battery | heartbeat < 1 h old, ≤ `LowBatteryPercent` (15) and not charging | LowBattery |
| Location permission / GPS off | heartbeat flags or last tracking event PermissionDenied/LocationServicesOff | GpsPermissionDisabled |
| Missing attendance | after `MissingAttendanceAfterLocal` (11:00) on `WorkingDays`: active field mobile users with an approved device and no check-in today | MissingAttendance `…:{date}` (Info; there is no holiday calendar in the schema) |
| Planned visit missed | assignment still Pending after its planned date ⇒ `Status = Missed` (claimed with READPAST) | PlannedVisitMissed + notification to the planner |
| Visit not checked out | InProgress longer than `VisitMaxOpenHours` | VisitNotCheckedOut `…:{visitId}` |
| Sync backlog | heartbeat in last 24 h with pending transactions+evidence ≥ 20, GPS ≥ 2000, or last successful sync older than 6 h while data is pending | SyncBacklog `SyncBacklog:dev:{id}` |
| Failed evidence upload | declared evidence not received after `MissingEvidenceHours` (6) | FailedEvidenceUpload `…:{ownerType}:{ownerId}` |
Repeated detections of an open alert increase `OccurrenceCount`/`LastSeenUtc` (filtered unique index on open dedup keys).
New security alerts (19–22) notify, when `TrackingAlertEnabled`, every active manager up the employee's chain whose current permissions contain `security.alerts` or `tracking.view.live` (AppNotification, category `Security`) and queue an e-mail to `TrackingAlertRecipients` (AppEmailOutbox). Connectivity loss is never described as deliberate.

## c) RetentionJob — `Workers:Retention` (nightly)
Runs once per local day inside `[RunAtLocal, RunAtLocal + RunWindowHours]` (default 02:00–06:00, checked every 10 min; a restart during office
hours never starts archival). Steps (each failure is logged and the next step still runs; every run is recorded by the procedures in `AppRetentionRun`):
1. `usp_Retention_ArchiveGps` (`@CutoffUtc NULL` ⇒ now − `GPSDataRetentionDays`; `GpsArchiveBatchSize` 5000, `GpsArchiveMaxBatches` 200 per night).
2. `usp_Retention_PurgeGpsArchive` (now − `RouteHistoryRetentionDays`).
3. `usp_Retention_MarkEvidenceForDeletion` (now − `PhotoRetentionDays`, only closed, alert-free transactions; `EvidenceMaxRows` 1000) → delete each
   file from the evidence store → `usp_Retention_ConfirmEvidenceDeleted`. Rows marked earlier whose deletion did not complete are finished too.
4. `usp_Retention_PurgeExpiredTokens` (`TokenPurgeOlderThanDays` 30) and `usp_Retention_PurgeOperationalLogs` (procedure defaults; refuses < 90 days).
5. `usp_Retention_ArchiveAuditEvents` and `usp_Retention_ArchiveDeviceEvents` (`AuditRetentionDays`, ≥ 365; `MaxBatches` = `GpsArchiveMaxBatches`) — moved to `archive.*`, never purged.
6. `usp_Retention_PurgeBroadcasts` (`BroadcastRetentionDays`, ≥ 365, 500 per night); the attachment files it lists are deleted from the evidence store (a failed file delete is logged; the file stays outside any web root).
These procedures refuse to run inside a transaction; each is called as a plain command.
The procedures refuse unsafe cut-offs themselves. Transaction rows are never purged.

## d) NotificationJob — `Workers:Notification` (every 60 s)
* **Follow-up reminders**: open `AppVisitFollowUp` due within `FollowUpReminderHoursAhead` (24 h) ⇒ one `AppNotification` (category `FollowUp`) per visit.
* **Alert e-mails** (`EmailHighAlerts`): new open alerts with severity ≥ High and `NotifiedUtc IS NULL` are claimed (sets `NotifiedUtc`) and an e-mail
  to the employee's manager (else department head) is queued in `AppEmailOutbox`.
* **Outbox sender** (MailKit): claims Pending/Retry rows (`Status 0/3`, or stale `1`) with `NextAttemptUtc <= now`, sends, `Status 2` on success;
  failures ⇒ `Status 3` with exponential back-off (2ⁿ min, max 12 h); after `MaxAttempts` (8) ⇒ `Status 4` Abandoned.
  **SMTP not configured** (`Smtp:Host`/`FromAddress` empty) ⇒ sending is disabled (logged once) and mails stay pending.

## e) BroadcastJob — `Workers:Broadcast` (every 30 s, `Workers:Jobs:Broadcast`)
`BroadcastDispatchService`:
1. **Send due**: claims scheduled broadcasts (`Status 1`, `ScheduledUtc <= now`, not expired; stale `Sending` after `SendingLeaseMinutes`) with READPAST (`ScheduledUtc` becomes the dispatch time and the claim lease; the requested time stays in the audit event). Recipients are re-resolved with the sender's **current** permissions; if the sender is inactive or a target is now outside the sender's scope the broadcast is **cancelled** (never silently narrowed) and the sender notified. Otherwise recipients + push delivery rows are inserted and the status becomes Sent.
2. **Push** (only with `FcmPushSender`): claims `push` deliveries (Pending/Failed with `NextAttemptUtc <= now`, 5-min lease), sends a data message (title, body ≤ 240 chars, channel `orient_normal|orient_important|orient_emergency`, high priority for Important/Emergency). Accepted ⇒ `AcceptedByProvider` (not delivered, not read). Failure ⇒ retry after 2ⁿ min (max 60) up to `BroadcastMaxRetries`; unregistered/invalid tokens stop at once. Recipients that already fetched the message are skipped.
3. **Expire**: Sent/Scheduled broadcasts past `ExpiresUtc` ⇒ Expired; pending pushes stop.
Without push configuration (`NoPushSender`) nothing is pushed; the app pulls `broadcasts/inbox` (sync/heartbeat/WorkManager) and "Delivered" counts only fetched messages.

## Configuration (service account environment variables)
`Database__ConnectionString` (login mapped to `orient_worker_role`), `EvidenceStorage__RootPath` (same folder as the API; Modify rights for deletion),
`Ollama__BaseUrl`, `Ollama__Enabled`, `Smtp__Host`, `Smtp__Port`, `Smtp__Security` (None/StartTls/SslOnConnect/Auto), `Smtp__UserName`, `Smtp__Password`,
`Smtp__FromAddress`, `Smtp__FromName`, `Logging__File__Path`, `Push__Fcm__ServiceAccountPath`, `Push__Fcm__ProjectId` (both empty ⇒ no push), plus any `Workers__…` value above. Logs: JSON console, rolling JSON file, Windows Event Log (warnings+).

Install: `dotnet publish src/Orient.Workers -c Release -o D:\Orient\Workers` then
`sc.exe create OrientWorkers binPath= "D:\Orient\Workers\Orient.Workers.exe" start= delayed-auto obj= "DOMAIN\gmsa-orient$"` and
`sc.exe failure OrientWorkers reset= 86400 actions= restart/60000/restart/60000/restart/300000`.
