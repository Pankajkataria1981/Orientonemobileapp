# Failover / DR — run the app from the HO PC when Azure is down

Lets you switch field users onto your HO PC if the Azure VM fails, **with no change on the phones** (they keep using
`orientai.orientfashions.com` — you just repoint DNS), and reconcile the data back to Azure on recovery. Builds on
[HO_APPROVAL_SETUP.md](HO_APPROVAL_SETUP.md).

```
Normal:   phones ─▶ Azure (primary)         HO PC = warm standby (DB synced, sites stopped, port closed)
Failover: phones ─▶ HO PC (DNS repointed)   Azure down; pull PAUSED; uploads land in OrientOneMirror
Recovery: phones ─▶ Azure (DNS back)        push local rows UP to Azure, then resume the pull
```

## Why this works with no app change
The app targets the **hostname** `https://orientai.orientfashions.com:5443/`. Failover = repoint that DNS name to
your PC's public IP; recovery = point it back. Reconciling uploads back to Azure is safe because the field tables use
**GUID** primary keys, so rows created locally can't collide with Azure's — `push` just inserts what Azure lacks.

## Prerequisites (yours to arrange once)
1. **DNS control** for `orientai.orientfashions.com` with a **low TTL** (e.g. 60s) so repoints take effect fast.
2. The **same TLS certificate** as Azure (`orientai…` pfx) installed on the HO PC's IIS — mandatory if the app has
   cert-pinning; harmless otherwise.
3. A **valid JWT signing key** on the standby API (`Jwt__SigningKey` = Base64, ≥32 bytes, plus `Jwt__Issuer` =
   `OrientSmartFieldForce`, `Jwt__Audience` = `OrientMobile`). It does **NOT** need to match Azure's key. Access tokens
   are short-lived HS256 JWTs, but **refresh tokens are opaque 256-bit values validated by a DB hash lookup**
   (`dbo.AppRefreshToken.TokenHash`), which the mirror already holds. At failover a phone's Azure-signed access token
   gets a 401, the app silently calls refresh, and the standby re-issues a token signed with its *own* key — seamless.
   Only sessions whose refresh token rotated on Azure *after* the last sync fall back to a one-time manual sign-in.
4. **Port 5443** forwardable to the PC's public IP — open it only during failover.
5. A **WRITE login on Azure** for `push` (e.g. `sync_rw` in `db_datawriter`+`db_datareader`), set as
   `AzureWriteConnectionString` (via `env:ORIENT_SYNC_AZURE_WRITE`) only when recovering.

## Already provisioned (done)
- `OrientOneMirror` — full schema, kept current by the Mirror-mode pull.
- `D:\OrientApps\StandbyApi` (phone API) and `D:\OrientApps\ApprovalAdmin` (HO Admin) — published builds.
- `Orient.DataSync` — `Mode` (Mirror/Standby) and the `push` command.

## One-time standby IIS setup (elevated)
Create two IIS sites (keep them **Stopped** in normal operation):

- **OrientStandbyApi** → `D:\OrientApps\StandbyApi`, HTTPS binding on **:5443** bound to the `orientai` certificate,
  its own app pool (No Managed Code). Site/app-pool environment:
  ```
  Database__ConnectionString = Server=localhost;Database=OrientOneMirror;Integrated Security=True;TrustServerCertificate=True;Encrypt=False
  EvidenceStorage__RootPath   = D:\OrientEvidence
  Jwt__SigningKey             = <the SAME value Azure uses>
  Jwt__Issuer                 = OrientSmartFieldForce
  Jwt__Audience               = OrientMobile
  ```
  (plus any other keys the Azure API sets). The app-pool identity needs read/write on `D:\OrientEvidence` and rights
  on `OrientOneMirror`.
- **OrientApprovalAdmin** → `D:\OrientApps\ApprovalAdmin`, HTTPS on a separate port (e.g. :6443), same
  `Database__ConnectionString` + `EvidenceStorage__RootPath`. This is the HO approval portal (also usable day-to-day).

## Failover (Azure is down)
1. **Pause the pull** so incoming uploads aren't overwritten — set `"Mode": "Standby"` in the DataSync
   `appsettings.json` (or stop the `OrientDataSync` scheduled task).
2. **Start** the `OrientStandbyApi` site and **open/forward port 5443** to the PC.
3. **Repoint DNS** `orientai.orientfashions.com` → your public IP. Within the TTL, phones hit your PC and upload into
   `OrientOneMirror`. Their Azure access tokens 401 against the standby's key; the app auto-refreshes against the
   mirror's `AppRefreshToken` rows and gets a standby-signed token — no user action. (Make sure a sync ran shortly
   before you cut over, so recently-rotated refresh tokens are present.)

## Recovery (Azure is back)
1. **Repoint DNS** back to Azure; wait out the TTL; confirm phones are hitting Azure again.
2. **Stop** `OrientStandbyApi` and **close** port 5443.
3. **Push local data up** (insert-only, never overwrites Azure):
   ```powershell
   setx ORIENT_SYNC_AZURE_WRITE "Server=orient-one...,1433;Database=OrientOneDB;User ID=sync_rw;Password=***;Encrypt=True;TrustServerCertificate=True" /M
   D:\OrientApps\DataSync\Orient.DataSync.exe push --dry-run   # review first
   D:\OrientApps\DataSync\Orient.DataSync.exe push             # send PushTables up
   ```
4. **Push evidence files up** (the tool's push is DB-only), when the Azure share is writable:
   ```powershell
   robocopy D:\OrientEvidence \\orient-one.tail87ddea.ts.net\OrientData\Evidence /S /XO
   ```
5. **Resume normal operation** — set `"Mode": "Mirror"` and re-enable the scheduled pull.

## Honest limits
- `push` is **insert-only**: new rows captured locally are added to Azure; it never updates or deletes Azure rows, so
  it can't corrupt Azure — but an *edit* made to an existing row during the outage won't propagate (rare for field
  data; the GUID-keyed uploads are all new rows).
- Don't edit the **same master/config record** (vehicles, employees, settings) on both sides during an outage — make
  those changes on whichever instance is live.
- **Rehearse it** once end-to-end (a planned DNS repoint during a quiet window) before relying on it in a real outage.
- Opening 5443 to the internet is a deliberate, temporary exposure during failover only; keep it closed otherwise.
