# Pilot test guide — orientai.orientfashions.com

Server: OFPL1397 / 172.16.26.107. Portal **https://orientai.orientfashions.com/** · Phone server address
**https://orientai.orientfashions.com:5443/** (certificate: Sectigo, trusted by Android — nothing to install on phones).
The firewall allows only internal networks: test phones must be on the **office Wi-Fi** (or VPN). Mobile-data access needs
IT to publish port 5443 through the firewall/reverse proxy.

Record every test in the sheet at the end: phone model, Android version, result, screenshot of anything wrong.
Detailed expected behaviour for each phone step: docs/MOBILE.md §12 (steps 1–22). Portal procedures: docs/ADMIN_PORTAL.md §9.

---

## Part A — One-time setup (portal, ~1 hour)

1. **First admin** — finish the installer window (employee code, name, temporary password). Open the portal, sign in,
   change the password.
2. **Settings → Company Profile** — name EN/HI, logo, support contact.
3. **Masters** — Departments, Units, Reporting Locations (the office/plant coordinates and geofence radius), Vehicles.
4. **Leave Masters** — holidays for 2026–27, leave policies, purposes, maternity eligibility, approval hierarchy.
5. **Create test employees** (Employee Management → New employee). Hand out each temporary password personally.

   | Code | Role(s) | Purpose |
   |---|---|---|
   | T-EMP1 | Employee | field employee, reports to T-SUP1; assign a vehicle |
   | T-EMP2 | Employee | second team member (for "other employee" tests) |
   | T-EMP3 | Employee, in **another department**, not under T-SUP1 | out-of-scope tests |
   | T-SUP1 | Employee + **Supervisor** | manager of T-EMP1/T-EMP2 (approvals, team broadcast) |
   | T-HR1 | HRManager (+ Employee if they use the app themselves) | HR override, leave balances, salary slips |

   Mark all of them *Mobile user*. Set card number, date of birth and date of joining (Salary Slip Mapping / Employee) for
   T-EMP1 and T-EMP2.
6. **Salary slips** — make two test PDFs named `<CardNumber>_2026-10.pdf` for T-EMP1 and T-EMP2, zip them, Salary Slips →
   *Import a zip file* → batch report shows both *Imported*.
7. **Leave balances** — CSV import for T-EMP1 only (so T-EMP2 shows "Not maintained").

## Part B — Build and install the app

1. Build the signed APK (first run creates the signing key — keep it and its password in the vault):
   ```
   powershell -ExecutionPolicy Bypass -File D:\OrientApps\Build-Apk.ps1 -VersionCode 1 -VersionName 1.0.0
   ```
   Result: `D:\OrientApps\Releases\OrientOne-1.0.0-1.apk` (signature verified by the script) and `signer-sha256.txt`. Give the SHA-256 to IT so
   `Portal__ReleaseSignerSha256__0` is set (needed only for in-app updates, test U-1).
2. Copy the APK to each test phone (USB / shared folder), open it, allow "Install unknown apps" for that one install, then
   turn it off again. **"App not installed" with no reason** means either (a) an older test copy signed with another key
   is still on the phone — uninstall it first (Settings → Apps → OrientOne / Orient Field Force → Uninstall), or (b) the
   APK is unsigned — use only APKs produced by `Build-Apk.ps1`, which verifies the signature.
3. Open the app → **Server setup**: server `https://orientai.orientfashions.com:5443/`, choose an IT setup PIN (6–12
   digits; note it in the vault), *Test connection* → OK.

   **"Cannot reach the server" / "first sign-in needs a connection" although the phone is on Wi-Fi.** The name
   `orientai.orientfashions.com` exists only on the office DNS (172.16.16.16); public DNS (8.8.8.8, 1.1.1.1) says it
   does not exist. Check on the phone, in Chrome: `https://orientai.orientfashions.com:5443/health`.
   - "Site can't be reached / DNS_PROBE…" → the phone is not using the office DNS: Settings → Private DNS = *Automatic*
     or *Off* (not dns.google / a provider), no VPN/ad-blocker app, the Wi-Fi is the staff network (not guest).
     Permanent fix by IT: give that Wi-Fi the office DNS server, or add the record to the public DNS of orientfashions.com.
   - Timeout / "connection refused" → the Wi-Fi network is not allowed to reach 172.16.26.107 port 5443 (network
     firewall/VLAN, or the Windows firewall rule allows only 10.x, 172.16–31.x, 192.168.x and the local subnet).
   - Page shows `Healthy` but the app still fails → send IT the full error text; from version 1.0.1 the app names
     the exact cause (name not found / blocked / no answer / server error).
4. Sign in with T-EMP1 → change password → read the location notice → allow Camera, Location **"Allow all the time"**,
   Notifications, battery optimisation off. On Xiaomi/Oppo/Vivo/Realme/Samsung also set Autostart ON and battery
   *No restrictions* (MOBILE.md §6).

Use at least two phones (T-EMP1 and T-SUP1); a third (T-EMP2) makes the team tests easier.

## Part C — Test cases

### Core field work
| # | Test | Steps | Expected |
|---|---|---|---|
| C-1 | Attendance online | T-EMP1 check-in with selfie at the reporting location | Saved → *Received by server* → later *Verified/Flagged* (only when the server says). Portal → Attendance shows the record and photo |
| C-2 | Selfie checks | Cover camera; two faces in frame | "Too dark" / "more than one face"; not accepted |
| C-3 | Outside geofence | Check in 1 km away | Flag/warning per settings; visible in portal |
| C-4 | Duty + GPS | Start duty, lock phone, travel 30–60 min | Notification stays; My Route shows points; portal Live Map/route shows the path |
| C-5 | Location off | During duty turn location off 10 min | "Location not available" notice; *Location turned off* rows; **no invented points** |
| C-6 | Customer visit | New visit → check-in → activity → photo → check-out | All saved and shown in portal Visits |
| C-7 | Fuel entry | Fuel wizard: number plate, odometer, pump, receipt photos | OCR fills values; editing a value asks a reason; lower odometer → rollback warning; portal Fuel shows risk |
| C-8 | Receipt later | Fuel with "Receipt not available now", then *Attach receipt* | Reminder shown; receipt arrives after the entry |
| C-9 | Offline | Airplane mode → attendance, visit, fuel → kill app → reopen (PIN) → airplane off | All "Saved on device", nothing lost, syncs automatically, **no duplicates** in portal |
| C-10 | Mock location | Enable a fake-GPS app in developer options, try attendance | Blocked / *Suspicious* — never shown as proven fraud |
| C-11 | Hindi | Switch language to हिंदी | All screens and notifications in Hindi |
| C-12 | Device revoke | Portal → Devices → Revoke T-EMP2's phone | App returns to login at next sync; pending items kept |

### Access control
| # | Test | Steps | Expected |
|---|---|---|---|
| A-1 | Menu by role | Compare Home tiles for T-EMP1 and T-SUP1 | T-SUP1 additionally sees Leave Approvals / New Broadcast |
| A-2 | Deny one permission | Portal → Employee Access → T-EMP1 → Fuel = **Deny** with reason | Within one sync the Fuel tile disappears; history shows who/when/reason |
| A-3 | Deny wins | Give T-EMP1 a role that includes Fuel, keep the deny | Still no Fuel |
| A-4 | Block app | Deny `mobile.use` for T-EMP2 | Sign-in refused ("account inactive") |
| A-5 | Restore | Revoke the overrides | Tiles return after next sync |

### Leave
| # | Test | Steps | Expected |
|---|---|---|---|
| L-1 | Short leave | T-EMP1 applies 2-hour short leave today | Duration shown; over the limit → rule message |
| L-2 | Full day | 3 days starting Friday (Sunday off, a holiday inside) | To-date skips off-days/holiday |
| L-3 | Medical | Purpose Medical with photo + PDF | Attachments accepted; only HR can open them in portal |
| L-4 | Overlap | Apply again on the same dates | Refused |
| L-5 | Offline apply | Airplane mode → apply → reconnect | "Saved on device" → "Received by office" |
| L-6 | Approve | T-SUP1 approves T-EMP1 | Status Approved, "Approved by T-SUP1" on T-EMP1's phone; balance reduced **once** |
| L-7 | Reject | T-SUP1 rejects without reason, then with reason | Without → refused; with → T-EMP1 sees the reason |
| L-8 | Out of team | T-SUP1 tries to approve T-EMP3 (not in team) | Not listed / refused |
| L-9 | Self-approval | T-SUP1 applies leave | T-SUP1 cannot approve own request |
| L-10 | Balance | T-EMP2 opens My Leave | Balance "Not maintained" |

### Salary slips
| # | Test | Steps | Expected |
|---|---|---|---|
| S-1 | Own slip | T-EMP1 opens Salary Slips → phone unlock → correct card no. + DOB + DOJ | October 2026 slip listed; View opens; Download saves to Downloads |
| S-2 | Wrong details | Wrong DOB | One generic message (does not say which field) |
| S-3 | Another employee's card | T-EMP1 enters **T-EMP2's** card/DOB/DOJ | Refused; T-EMP2's slip never shown; portal Access audit shows the attempt |
| S-4 | Lockout | Fail repeatedly | "Try again after hh:mm"; Security Dashboard shows a lockout |
| S-5 | Expiry | Wait longer than the verification expiry | Asks to verify again |
| S-6 | Missing slips | Portal → Salary Slips → Missing slips (2026-10) | T-EMP3/T-SUP1 listed as missing |

### Broadcast messages (no push service: messages arrive at the next sync, or ≥15 min when the app is closed)
| # | Test | Steps | Expected |
|---|---|---|---|
| B-1 | Company-wide | Admin sends Normal, Important, Emergency to all | Each phone notifies on its own channel/tone after *Sync now*; Emergency shows a red banner until acknowledged |
| B-2 | Team only | T-SUP1 sends to own team | Only T-EMP1/T-EMP2 receive; targeting T-EMP3 is refused |
| B-3 | Offline acknowledge | Airplane mode → Acknowledge → reconnect | Portal report: Acknowledged |
| B-4 | Report | Portal → Broadcasts → Report | Delivered / Read / Acknowledged counts correct; CSV export |
| B-5 | App closed | Close app for >15 min, send a message | Notification arrives (timing decided by Android) |

### Security monitoring and audit
| # | Test | Steps | Expected |
|---|---|---|---|
| M-1 | Connectivity | During duty switch Wi-Fi/data off 10 min, then on | Security Dashboard: "Connectivity interrupted — reason not confirmed" |
| M-2 | Permission revoked | Remove location permission during duty | *PermissionRevoked* event + alert |
| M-3 | No uploads | Switch phone off during duty for > the configured gap | Server raises connectivity/GPS-gap alert |
| M-4 | Investigation | Security Dashboard → Investigate T-EMP1 | Timeline shows the events above |
| M-5 | Audit chain | Security Audit → Verify hash chain | *Chain is VALID* |
| M-6 | Permission audit | Employee Access → Access change history | All A-2…A-5 changes with reason, IP, browser |

### Update
| # | Test | Steps | Expected |
|---|---|---|---|
| U-1 | In-app update | Build `-VersionCode 2 -VersionName 1.0.1`, portal → App Releases → upload, publish | Phones offer the update, verify it and install; data kept |

---

## Result sheet
| Test # | Phone / Android | Tester | Date | Pass / Fail | Notes / screenshot |
|---|---|---|---|---|---|
| | | | | | |

After the pilot, before go-live: delete or deactivate the T-* test employees (do not delete records others depend on —
deactivate), and work through the go-live checklist in docs/DEPLOYMENT.md §10.
