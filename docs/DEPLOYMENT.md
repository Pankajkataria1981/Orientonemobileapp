# Orient Smart Field Force — Deployment Guide

Target: in-house Windows Server at **172.16.26.105** (or a separate app server on the same LAN), SQL Server 2014,
Ollama on 172.16.26.105, Android phones on the corporate Wi-Fi / VPN / mobile data.

```
Phones ──HTTPS 5443──▶ IIS: Orient.API ──▶ SQL Server 2014 (1433, LAN only)
Browsers ──HTTPS 443──▶ IIS: Orient.Admin ─┘        ▲
                        Windows Service: Orient.Workers ──▶ Ollama :11434 (LAN only)
                        Evidence folder D:\OrientData\Evidence (shared by API, Admin, Workers)
```

**Never expose SQL Server (1433) or Ollama (11434) outside the LAN.** Only the API port is published to phones. If
phones must reach the API from the public internet, publish it through a reverse proxy/firewall with TLS, not by
opening SQL or the server directly.

---

## 1. Prerequisites

| Component | Requirement |
|---|---|
| OS | Windows Server 2016+ (2019/2022 recommended) |
| IIS | Web Server role + **WebSocket Protocol** feature (SignalR live map) |
| .NET | **ASP.NET Core 10 Hosting Bundle** (installs runtime + ANCM). Restart IIS after install (`net stop was /y; net start w3svc`) |
| SQL Server | SQL Server 2014 **SP3 or later** (TLS 1.2 support needed by Microsoft.Data.SqlClient 7). Database collation: default is fine (all text is NVARCHAR) |
| Ollama | Running on 172.16.26.105:11434 with `qwen2.5vl:7b` pulled (`ollama pull qwen2.5vl:7b`) |
| Certificate | TLS certificate for the API/Admin host name, issued by your internal CA (recommended) or a public CA |
| Disk | Evidence: ~0.3–0.6 MB per photo. Example: 500 employees × (1 attendance + 3 visit + 0.3 fuel×5) photos/day ≈ 2.7k photos/day ≈ 1.2 GB/day → size with `PhotoRetentionDays` (default 400) |

## 2. Database (SQL Server 2014)

1. Build the runner on a build PC: `dotnet publish src/Orient.Database -c Release -o out\dbtool`.
2. Copy `out\dbtool` to a machine that can reach SQL Server, then as a **sysadmin/dbcreator** account:
   ```
   Orient.Database.exe lint
   Orient.Database.exe migrate --connection "Server=SQLHOST;Integrated Security=true;Encrypt=true;TrustServerCertificate=false" --create-db OrientFieldForce --compat 120
   ```
   Re-running `migrate` is safe (checksummed; only new/changed scripts are applied).
3. Create logins and map them to the roles: edit `Scripts/manual/CreateLogins.sql`, replace every `<<SET_STRONG_PASSWORD>>`
   (or switch to Windows/gMSA logins), run it. Logins: `orient_api` → `orient_app_role`, `orient_admin` →
   `orient_portal_role`, `orient_worker` → `orient_worker_role`, `orient_report` → `orient_report_role`.
   **No runtime login is sysadmin or db_owner.**
4. Create the first administrator (password is prompted, never stored in scripts):
   ```
   set ORIENT_BOOTSTRAP_PASSWORD=   (leave unset to be prompted without echo)
   Orient.Database.exe bootstrap-admin --connection "<sysadmin connection>" --code ADM001 --name "IT Administrator"
   ```
   The admin must change this password at first portal login.
5. Recovery model **FULL**; backups and index maintenance per docs/DATABASE.md (FULL weekly, DIFF daily, LOG every
   15 min; `Scripts/manual/IndexMaintenance.sql` weekly via SQL Agent). Test a restore before go-live.

## 3. Evidence & log folders

```
D:\OrientData\Evidence      API: Modify   Admin: Modify (logo, APK releases)   Workers: Modify (retention deletes)
D:\OrientData\Logs\Api | Admin | Workers
```
Not under any `wwwroot`. Remove inherited `Users` read access. Include `D:\OrientData\Evidence` in the file backup
(the database stores only paths + SHA-256 hashes; evidence integrity can be re-verified from the hashes).

## 4. API (IIS site, HTTPS port 5443)

1. `dotnet publish src/Orient.API -c Release -o out\api`
2. IIS: new App Pool `OrientApi` (No Managed Code, Integrated, Start Mode AlwaysRunning, Idle Time-out 0), new site
   `OrientApi` → `out\api`, binding **https :5443** with the certificate. No http binding.
3. Configure secrets as environment variables for the app pool (IIS Configuration Editor →
   `system.webServer/aspNetCore/environmentVariables`, or `web.config`). Full list: docs/API.md §Configuration.
   Required:
   | Variable | Value |
   |---|---|
   | `Database__ConnectionString` | `Server=SQLHOST;Database=OrientFieldForce;User ID=orient_api;Password=…;Encrypt=true;TrustServerCertificate=false` |
   | `Jwt__SigningKey` | Base64 of 32 random bytes (generate once; same value on every API node). PowerShell: `$b=New-Object byte[] 32;[Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($b);[Convert]::ToBase64String($b)` |
   | `EvidenceStorage__RootPath` | `D:\OrientData\Evidence` |
   | `Logging__File__Path` | `D:\OrientData\Logs\Api` |
   Optional: `Api__EnableSwagger=true` (only on a test server), `AppUpdate__AllowAnonymousDownload`.
   **Antivirus (on by default):** `Api__AvScannerPath=auto` finds Microsoft Defender's `MpCmdRun.exe` and scans every
   evidence upload; `Api__AvScanFailClosed=true` refuses uploads while the scanner fails (phones keep the data and
   retry). Defender must be **running** on the API server (`Get-MpComputerStatus` → `AntivirusEnabled : True`). The API
   scans a probe file at startup and logs a **Critical** entry if the scanner does not work. With another antivirus
   product, set `Api__AvScannerPath` to its command-line scanner or to an empty value (uploads then are not scanned —
   logged as a warning).
   **Behind a reverse proxy / load balancer:** list its address in `ForwardedHeaders__KnownProxies__0=10.0.5.10` (or a
   subnet in `ForwardedHeaders__KnownNetworks__0=10.0.5.0/28`, /16 or narrower). Otherwise all phones share the proxy's
   login rate limit, and the log shows "carries X-Forwarded-For but that address is not a trusted proxy".
4. Verify: `https://<host>:5443/health` → `Healthy` (Ollama may report `Degraded` without failing).

## 5. Admin portal (IIS site, HTTPS 443)

`dotnet publish src/Orient.Admin -c Release -o out\admin`; separate App Pool `OrientAdmin`; https binding; WebSockets
enabled. Environment variables: `Database__ConnectionString` (login `orient_admin`), `EvidenceStorage__RootPath`
(same folder), `Map__TileUrl` / `Map__Attribution` (self-hosted tile server for production — public OSM tiles are
not permitted for production load). Front-end libraries are served locally (no internet needed). Details:
docs/ADMIN_PORTAL.md.
**Release signing certificate (required before the first app release):** `Portal__ReleaseSignerSha256__0=<sha256>` —
the value printed by `apksigner verify --print-certs orient-release.apk` ("Signer #1 certificate SHA-256 digest") for
the production keystore (§7.1). The portal refuses APKs that are unsigned, whose signature does not verify, or that are
signed with any other certificate. Behind a reverse proxy set `ForwardedHeaders__KnownProxies__0` as for the API.

## 6. Workers (Windows Service)

```
dotnet publish src/Orient.Workers -c Release -r win-x64 --self-contained false -o D:\OrientApps\Workers
sc.exe create OrientWorkers binPath= "D:\OrientApps\Workers\Orient.Workers.exe" start= delayed-auto obj= "DOMAIN\svc-orient-workers$" 
sc.exe failure OrientWorkers reset= 86400 actions= restart/60000/restart/60000/restart/300000
```
Set the service's environment (registry `HKLM\SYSTEM\CurrentControlSet\Services\OrientWorkers\Environment`,
REG_MULTI_SZ) with `Database__ConnectionString` (login `orient_worker`), `EvidenceStorage__RootPath`,
`Ollama__BaseUrl`, `Smtp__*` (optional), `Logging__File__Path`. Jobs and schedules: docs/WORKERS.md.

### 6.1 Protecting the Ollama connection (recommended)
Ollama has no authentication and serves plain HTTP. Evidence images (number plates, odometers, receipts, selfies)
are personal data, so either:
- run the Workers (and API) on the Ollama host and keep `Ollama__BaseUrl=http://localhost:11434` (traffic never leaves
  the machine), **or**
- bind Ollama to `127.0.0.1` on 172.16.26.105 and put a TLS reverse proxy (IIS ARR, NGINX or Caddy) in front of it
  that requires a bearer key; then set `Ollama__BaseUrl=https://ollama.<domain>/`, `Ollama__ApiKey=<key>` (environment
  variable, never appsettings) and `Ollama__RequireHttps=true` on API and Workers.
While `Ollama__BaseUrl` is plain `http://` to another host, the services log a warning once per start. Server OCR is
advisory: it can only add review flags, so a disabled or unreachable Ollama never auto-approves anything.
Run **one** Workers instance per environment (multiple instances are safe but unnecessary).

## 7. Android app

### 7.1 Signing key (once — guard it like a password)
```
keytool -genkeypair -v -keystore orient-release.keystore -alias orient -keyalg RSA -keysize 4096 -validity 10000
```
Store the keystore + passwords in the IT password vault and a second secure location. **If the key is lost, installed
apps can never be updated in place** (Android rejects an APK signed with a different key).

### 7.2 Release build (on the build PC; passwords via environment variables, never in the csproj)
```
set ORIENT_KEYSTORE_PASS=...   (and ORIENT_KEY_PASS)
dotnet publish src/Orient.Mobile -f net10.0-android -c Release ^
  -p:AndroidKeyStore=true -p:AndroidSigningKeyStore=C:\secure\orient-release.keystore ^
  -p:AndroidSigningKeyAlias=orient -p:AndroidSigningStorePass=env:ORIENT_KEYSTORE_PASS -p:AndroidSigningKeyPass=env:ORIENT_KEY_PASS ^
  -p:AndroidPackageFormats=apk -p:ApplicationVersion=<N> -p:ApplicationDisplayVersion=<x.y.z>
```
Increase `ApplicationVersion` (integer version code) for every release. Use `-p:AndroidPackageFormats=aab` only if
distributing through Google Play / Managed Play.

### 7.3 First installation on a phone
1. Copy the signed APK to the phone (or open the portal's download link) and allow "Install unknown apps" for the
   browser/file manager **only for this install**, then turn it off again.
2. Open the app → **Server setup** (only available before first sign-in): server URL `https://<host>:5443/`, optional
   certificate SHA-256 pin, IT setup PIN.
3. Employee signs in with Employee Code + temporary password → forced password change → reads the **location
   disclosure** → grants Camera, Location **"Allow all the time"**, Notifications → allow "ignore battery optimisation".
4. If `AutoApproveFirstDevice` is off, an administrator approves the device in the portal (Employee → Devices).
5. OEM battery settings (Xiaomi/Oppo/Vivo/Realme/Samsung): set the app to "No restrictions"/"Autostart on". See
   docs/MOBILE.md §6 — background tracking cannot be guaranteed if these are not set.
6. If the internal CA is used, install the CA certificate on the phone (Settings → Security → Install certificate) or
   configure the certificate pin in Server setup.

### 7.4 Updating the app (in-app update)
1. Build a signed APK with a higher `ApplicationVersion`, same keystore.
2. Portal → Settings → **App Releases** (SuperAdmin only by default) → upload APK, version name/code, minimum supported
   version, mandatory flag, release notes (EN/HI). The portal checks the APK's v2/v3 signature against
   `Portal__ReleaseSignerSha256` and stores the APK, its SHA-256 and the signer fingerprint.
3. Phones check on start/heartbeat, show the notes, download, **verify SHA-256**, check that the APK has the same
   package name and signing certificate as the installed app, and only then launch the Android installer. Android
   verifies the signature again during installation. A mandatory update blocks new work but still allows Pending Uploads to
   sync so no data is lost.

## 8. Company branding
Portal → Settings → **Company Profile**: name (English/Hindi), tagline, address, phone, e-mail, website, support
contact, logo (PNG/JPEG). The app downloads and caches it for offline display.

## 9. Firewall summary
| From | To | Port | Purpose |
|---|---|---|---|
| Phones (VPN/Wi-Fi/Internet via proxy) | API host | 5443/tcp | REST API |
| Admin PCs | Admin host | 443/tcp | Portal + SignalR (WebSockets) |
| API/Admin/Workers | SQL host | 1433/tcp | SQL (LAN only) |
| Workers/API | 172.16.26.105 | 11434/tcp | Ollama (LAN only) |
| Workers | Mail server | 587/tcp | Alert e-mail (optional) |

## 9.1 Installed instance: OFPL1397 (172.16.26.107), installed 2026-11-18
| Item | Value |
|---|---|
| SQL Server | default instance, **SQL Server 2014 Express RTM 12.0.2000.8** (not SP3; Express = 10 GB per database, no SQL Agent) — database **`OrientOneDB`** (renamed from OrientFieldForce on 2026-11-18), migrations 0001–0027 |
| API | IIS site `OrientApi`, pool `OrientApi`, `D:\OrientApps\Api`, https **:5443** |
| Portal | IIS site `OrientAdmin`, pool `OrientAdmin`, `D:\OrientApps\Admin`, https **:443** |
| Workers | Windows service `OrientWorkers` (`NT SERVICE\OrientWorkers`), `D:\OrientApps\Workers` |
| Certificate | `*.orientfashions.com`, thumbprint `94B3D480…F5CF`, expires **17-May-2027** |
| SQL access | Windows logins `IIS APPPOOL\OrientApi` → orient_app_role, `IIS APPPOOL\OrientAdmin` → orient_portal_role, `NT SERVICE\OrientWorkers` → orient_worker_role. No SQL passwords exist. |
| Settings | IIS applicationHost.config (API/portal environment variables, JWT key) and registry `HKLM\SYSTEM\CurrentControlSet\Services\OrientWorkers\Environment` |
| Data | `D:\OrientData\Evidence`, `SalarySlips`, `SalarySlipImport`, `Logs\Api|Admin|Workers` (administrators + service accounts only) |
| Scripts | `D:\OrientApps\Install-Orient.ps1` (first install, re-runnable, elevated), `D:\OrientApps\Update-Orient.ps1` (apply a new version from `D:\OrientApps\_staging`, elevated), `D:\OrientApps\Build-Apk.ps1` (signed APK, always a clean build, refuses an APK whose signature does not verify), `D:\OrientApps\DbTool` (migrations) |
| Temporary IP access | `https://172.16.26.107:5444/` on the OrientApi site: self-signed certificate for the IP (LocalMachine\My, "OrientOne API IP 172.16.26.107", valid to 2029-11-19), phones trust it only by its pin `470ed801e3131ece9a57852f778335b34cf69afaef33b813b4a5707e508d73df` (`D:\OrientApps\Releases\ip-cert-sha256.txt`). Created by `D:\OrientApps\Enable-IpAccess.ps1`; firewall rule "Orient API 5444 (IP)". Remove when DNS works on all phones (commands in the script header). |
| Product names | App **OrientOne**, portal **OrientOne Admin**, API **OrientOne API**, database **OrientOneDB** (code projects keep their `Orient.*` names) |

Known deviations on this machine: Microsoft Defender is off (Seqrite active), so `Api__AvScannerPath` is empty and
uploads are **not** virus-scanned by the API; the portal map uses public OpenStreetMap tiles (pilot only); SQL TLS uses
`TrustServerCertificate=true` (local connection on the same machine). DNS: **orientai.orientfashions.com → 172.16.26.107**
(portal `https://orientai.orientfashions.com/`, phones `https://orientai.orientfashions.com:5443/`; the existing OrientAI
site keeps http :80 on the same name). Pilot test plan: docs/PILOT_TEST_GUIDE.md.

Updating after a code change: publish API/Admin/Workers/Database into `D:\OrientApps\_staging\{Api,Admin,Workers,DbTool}`, then
run `Update-Orient.ps1` elevated (stops pools + service, copies, migrates, restarts, health check; log `D:\OrientApps\update-log.txt`).

**Certificate trust on Android:** `*.orientfashions.com` is issued by Sectigo DV R36, which chains to *Sectigo Public Server
Authentication Root R46*. That root is **missing on Android 14** (checked in the emulator trust store) and older versions,
so phones refused the connection. The app ships that public root as an extra trust anchor
(`Platforms/Android/Resources/xml/network_security_config.xml`; root SHA-256
`7B:B6:47:A6:2A:EE:AC:88:BF:25:7A:A5:22:D0:1F:FE:A3:95:E0:AB:45:C7:3F:93:F6:56:54:EC:38:F2:5A:06`). Nothing else is relaxed.
Browsers on old phones/PCs can hit the same problem; the server-side alternative is to serve the chain through the
cross-signed R46 (issued by USERTrust RSA) — ask the certificate vendor for the legacy-compatible chain.

## 10. Go-live checklist
- [ ] `Orient.Database.exe lint` + `migrate` succeeded on the **production SQL 2014** server; restore drill done.
- [ ] Runtime logins created with strong passwords; none are sysadmin/db_owner.
- [ ] `Jwt__SigningKey` generated and stored in the vault; Swagger disabled in production.
- [ ] `/health` Healthy; portal login works; first admin password changed.
- [ ] Settings reviewed (tracking interval, duty window, geofence radius, retention, offline login expiry).
- [ ] Company profile + logo set; departments, reporting locations, vehicles, employees created.
- [ ] Privacy notice (docs/PRIVACY_POLICY.md) approved by HR/legal and acknowledged by employees.
- [ ] Release APK signed with the production keystore; keystore backed up in two places.
- [ ] `Portal__ReleaseSignerSha256__0` set to the production certificate fingerprint.
- [ ] Antivirus probe OK in the API log (no "Antivirus startup probe" Critical entry).
- [ ] Reverse proxy (if any) listed in `ForwardedHeaders__KnownProxies` for API and portal.
- [ ] Ollama traffic local or behind TLS (§6.1) and `Ollama__RequireHttps=true`.
- [ ] Physical-device test procedure (docs/MOBILE.md) passed on the actual phone models in use.
- [ ] Self-hosted map tile server configured for the portal.
- [ ] Backups (DB + evidence folder) scheduled and monitored.
