# Orient Smart Field Force — Employee Privacy Notice (draft for HR/legal approval)

> This is a draft prepared with the system. It must be reviewed by Orient Fashions HR and legal counsel against the
> Digital Personal Data Protection Act, 2023 (India) and internal policies before roll-out. Employees should
> acknowledge it in writing before their account is activated.

## 1. Purpose
Orient Fashions uses the Orient Smart Field Force app and portal to record attendance, duty time, official visits
and company-vehicle fuel purchases, and to verify those records against fraud. Data is used only for these
business purposes.

## 2. What is collected, when, and why

| Data | When | Purpose |
|---|---|---|
| Employee code, name, department, mobile, role | Account creation | Identification, permissions |
| Device model, OS/app version, device ID | Login / registration | Device trust, support, preventing account sharing |
| Location (GPS) with accuracy, speed, heading, battery | **Only** when marking attendance, starting/ending duty, visit check-in/out, fuel entry, **and at the configured interval while a duty session is active** | Attendance verification, field-duty route, visit and fuel verification |
| Selfie photograph | Attendance, visit check-in, fuel entry (as configured) | Proof that the employee personally performed the action |
| Vehicle plate, odometer, pump display, receipt photos | Fuel entry | Fuel expense verification |
| Visit notes, photos, documents, voice notes | When the employee adds them | Visit reporting |
| Mock-location / rooted-device / time-setting signals | With each transaction | Fraud risk signals (never treated as proof on their own) |

**No location is collected outside an active duty session or the moment of an explicit action.** The phone shows a
permanent notification "duty tracking active" while tracking runs. Ending duty stops tracking.

## 3. Face verification
Selfies are checked for image quality and that exactly one face is present. Where face verification is enabled, the
selfie may be compared with the employee's reference photo by the in-house verification service. **Biometric
templates are not stored by the app**; fingerprint/face unlock of the app uses the phone's own operating-system
biometrics, which never share biometric data with Orient. Automated results only raise flags; a human reviewer decides.

## 4. Where data is stored
On the phone: in an encrypted database and encrypted files until uploaded. On the server: on Orient's in-house
server (172.16.26.105 network) — photographs in a protected folder, records in SQL Server. AI/OCR verification runs
on in-house servers; **no photographs are sent to external cloud services.**

## 5. Who can see it
Access is role-based: supervisors see their team; HR, fleet, admin and audit roles see what their function needs.
Views of employee locations and evidence photos by administrators are logged (data-access log) and reviewable.

## 6. Retention (configurable by administrators)
| Data | Default |
|---|---|
| Attendance, visit, fuel transactions and their audit history | ≥ 1 year (400 days default) |
| Raw GPS points | 180 days (then archived/deleted) |
| Route history summaries | 365 days |
| Photographs/evidence | 400 days, except records under review or dispute |
| Security & audit logs | as per IT security policy (recommended ≥ 1 year) |

## 7. Employee rights
Employees may view their own attendance, visits, fuel entries and route in the app, request correction of incorrect
records through their supervisor/HR (corrections are audited), and raise concerns with HR. Flagged records are
reviewed by a person before any action.

## 8. Security
Encryption on the device, HTTPS for all transfers, strong password hashing (Argon2id), device registration and
revocation, tamper-evident audit logs, least-privilege database access. Incidents are handled per the incident
response procedure in docs/SECURITY_REVIEW.md.

## 9. Contact
HR department / Data Protection contact: _to be filled by Orient Fashions_.
