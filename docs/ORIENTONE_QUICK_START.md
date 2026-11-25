# OrientOne — Quick Start (setup & run)

*One App. Every Workday.* — short guide for IT and pilot users. Details: `DEPLOYMENT.md`, `PILOT_TEST_GUIDE.md`, `MOBILE.md`, `ADMIN_PORTAL.md`.

## 1. What runs where (server OFPL1397 · 172.16.26.107)

| Part | Address / place | Notes |
|---|---|---|
| **OrientOne Admin** (portal) | https://orientai.orientfashions.com/ | Open on an office PC browser |
| **OrientOne API** (for phones) | https://orientai.orientfashions.com:5443/ — or, temporarily, **https://172.16.26.107:5444/** | Check: add `health` → shows `Healthy` |
| Background jobs | Windows service **OrientWorkers** | Reports, reminders, retention |
| Database | SQL Server 2014 Express, **OrientOneDB** | No passwords: Windows accounts only |
| Files | `D:\OrientData` (evidence, salary slips, logs) | Back up with the database |
| Releases / signing key | `D:\OrientApps\Releases` · `D:\OrientSecure\orient-release.keystore` | Keep the keystore + password in the vault **and** a second copy |

Phones must be on the **office Wi-Fi or VPN** (the server is not on the internet).

## 2. Daily server checks
- Everything starts by itself after a reboot (IIS sites `OrientApi`, `OrientAdmin`; service `OrientWorkers`).
- Health: open `https://orientai.orientfashions.com:5443/health` → `Healthy`.
- If something is down: *Services* → OrientWorkers → Start; *IIS Manager* → Application Pools → OrientApi / OrientAdmin → Start.
- Logs: `D:\OrientData\Logs\Api | Admin | Workers` (admins only).

## 3. First-time setup in the portal (once)
1. Sign in with the SuperAdmin account → change the password.
2. **Settings → Company Profile**: name (EN/HI), logo, support contact.
3. **Masters**: departments, units, reporting locations (GPS + geofence radius), vehicles.
4. **Leave Masters**: holidays, leave policies, approval hierarchy.
5. **Employee Management → New employee**: tick *Mobile user*, set role (Employee / Supervisor / HRManager), card no., DOB, DOJ. Give the temporary password personally.
6. Optional: salary-slip zip import, leave-balance CSV import.

## 4. Build the app (only when there is a new version)
```
powershell -ExecutionPolicy Bypass -File D:\OrientApps\Build-Apk.ps1 -VersionCode 2 -VersionName 1.0.1
```
Type the keystore password when asked. Output: `D:\OrientApps\Releases\OrientOne-<version>-<code>.apk` (signature already verified).
Each new version needs a **higher VersionCode** and the **same keystore**.

## 5. Install on a phone
1. Uninstall any old *Orient Field Force* / test copy first (otherwise: "App not installed").
2. Copy the APK to the phone, open it, allow "Install unknown apps" once, then switch it off again.
3. Open OrientOne → **Server setup** (IT only):

   | | Option A — by name (preferred) | Option B — by IP (temporary) |
   |---|---|---|
   | Server address | `https://orientai.orientfashions.com:5443/` | `https://172.16.26.107:5444/` |
   | Certificate pin | *leave empty* | `470ed801e3131ece9a57852f778335b34cf69afaef33b813b4a5707e508d73df` |

   Tip for B: send the pin to the phone (mail/chat to yourself) and **copy-paste** it — one wrong character and the app
   refuses the server (that is the protection). Use B when the phone cannot resolve the name (DNS).
4. Choose an **IT setup PIN** (6–12 digits, keep it in the vault) → **Test connection** → must say *Server reachable: HTTP 200* → **Save**.
5. Employee signs in with code + temporary password → sets own password → reads the location notice → allows
   **Camera, Location "Allow all the time", Notifications**, battery optimisation **off** (Xiaomi/Oppo/Vivo/Realme/Samsung: Autostart ON).
6. Optional: set a PIN / fingerprint for quick and offline unlock.

## 6. Using the app (employee)
| Feature | How |
|---|---|
| Attendance | Home → Check-in → selfie (one face, good light) at the reporting location; Check-out at the end |
| Duty / GPS route | Start duty → phone can be locked; notification stays on → End duty |
| Customer visit | New visit → check-in → activity + photo → check-out |
| Fuel | Fuel wizard: number plate, odometer, pump, receipt photos (values read automatically, edits need a reason) |
| Leave | Apply (full day / short leave, attachments for medical) → status shows approver |
| Salary slips | Verify with card no. + DOB + DOJ → view / download |
| Messages | Company and team broadcasts; acknowledge important ones |
| No network | Everything is *Saved on device* and uploads automatically later — nothing is lost |
Supervisors additionally see **Leave approvals** and **New broadcast**.

## 7. Portal (admin / HR / supervisors)
Attendance, Live map & routes, Visits, Fuel (risk flags), Leave, Salary slips, Broadcasts (+ report), Employee Access
(roles, allow/deny per feature), Devices (revoke a lost phone), Security dashboard, Audit (verify hash chain),
App Releases (upload a new APK → phones offer the update).

## 8. Troubleshooting
| Problem | Fix |
|---|---|
| "App not installed" | Old copy with another signature on the phone → uninstall it; use only APKs from `Build-Apk.ps1` |
| "Cannot reach server" / "first sign-in needs a connection" | Phone on office Wi-Fi? Open `…:5443/health` in phone Chrome. Name not found → Private DNS *Automatic/Off*, no VPN app, or use **Option B (IP)** |
| Test connection fails with the IP | Pin empty or mistyped → paste it again; address must end with `:5444/` |
| "Account locked" | Wait, or unlock the employee in the portal |
| Location / tracking stops | Location "Allow all the time", battery *No restrictions*, Autostart ON |
| Server not answering | Section 2 checks; then `D:\OrientData\Logs` |

## 9. Updating the server software
Publish the new build into `D:\OrientApps\_staging\{Api,Admin,Workers,DbTool}` → run `D:\OrientApps\Update-Orient.ps1`
as administrator (stops, copies, migrates the database, restarts, checks health).

## 10. When DNS works on all phones
Server setup can only be changed before the first sign-in on a phone. To move a phone to Option A: let *Pending uploads*
reach zero, sign out, then Login screen → Server settings (setup PIN) → Option A with the pin cleared. When no phone
uses the IP any more, remove the IP access as administrator:
```
Remove-WebBinding -Name OrientApi -Protocol https -Port 5444
Remove-NetFirewallRule -DisplayName 'Orient API 5444 (IP)'
```
The IP certificate expires on 19 Nov 2029; if still needed, re-run `D:\OrientApps\Enable-IpAccess.ps1` — it prints a **new pin**.
