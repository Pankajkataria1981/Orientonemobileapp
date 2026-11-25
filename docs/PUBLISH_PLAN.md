# OrientOne — Publish & Hosting Plan

A practical guide to where to publish each part of the system and how to do it safely.
Audience: whoever sets up and runs the servers. Written 23 Nov 2026.

---

## 1. What you are publishing (the parts)

| Part | What it is | Who connects to it |
|------|-----------|--------------------|
| **Mobile app (APK)** | The Android app your drivers/employees use | Employee phones |
| **API** | The backend the phones talk to | Employee phones (over the internet) |
| **Admin portal** | The website managers/admins use | Admin/manager browsers |
| **Database** | SQL Server — all the data | API + portal only (never the phones) |
| **OCR engine** | The Ollama vision model that reads photos | API only (internal) |
| **Workers service** | Background jobs (retention, reminders) | Internal only |

**Golden rule:** phones only ever reach the **API**. The **database and OCR engine are never exposed to the internet** — only the API and portal are reachable from outside, over HTTPS.

---

## 2. Where to publish — recommendation

Your data is sensitive (location, selfies, salary) and Indian, so **host in an India region** (for the DPDP Act). Three options, cheapest to most managed:

### Option A — Stay on-premises, hardened (cheapest)
Keep the current office server. Put it behind a firewall/reverse proxy so only 443 (HTTPS) is exposed; keep SQL Server and Ollama on the internal network; add automatic offsite encrypted backups and a UPS.
- **Pros:** no monthly cloud bill; data stays in your building.
- **Cons:** you own all security, patching and uptime; office internet/power reliability affects whether field phones can reach it 24×7.

### Option B — One cloud VM in India (simple, low cost) — *good pragmatic choice*
Lift the whole stack onto a single Windows VM (Azure VM, AWS EC2 Mumbai, or a reputable Indian host). Same setup as today, but in a datacentre with better uptime, bandwidth and automatic snapshots/backups.
- **Pros:** minimal change; one bill; far more reliable than office hardware; easy backups.
- **Cons:** you still patch and secure that one VM.

### Option C — Managed Azure (safest, least day-to-day work) — *recommended if you want "set and forget"*
- **API + Portal** → **Azure App Service** (Microsoft manages the servers, patching and HTTPS).
- **Database** → **Azure SQL Database** (managed, automatic encrypted backups; also a good reason to move off SQL Server 2014, which is end-of-life).
- **Evidence photos + APK files** → **Azure Blob Storage** (encrypted at rest).
- **Region** → **Central India (Pune)**.
- **Front door** → **Azure Front Door / Application Gateway with WAF** (firewall + rate limiting).
- **OCR engine** → keep the **Ollama box on-premises** (connected to Azure over a VPN) *or* a single cloud GPU VM.

**Recommendation:** If you want the least ongoing maintenance and strongest safety, go **Option C** in **Central India**. If budget and simplicity matter more and you're comfortable running one server, **Option B** is the pragmatic, cheaper path. **In all cases, keep the OCR/Ollama box on-premises** — a cloud GPU is the single most expensive item, and keeping it local also means evidence photos never leave your network.

**Why not AWS?** AWS (Mumbai region) can do all the same things. We lean Azure only because your stack is Microsoft (.NET + SQL Server), so there is less to learn and less to configure.

---

## 3. How to publish the mobile app — no Google Play needed

Your app already has a **built-in update channel**, so this is the easy part:

1. Build the **signed APK** (`D:\OrientApps\Build-Apk.ps1 -VersionCode N -VersionName x.y.z`). Always raise the version code.
2. In the **Admin portal → App Releases**, upload the APK with its version code, release notes (English + Hindi), and a **Minimum Supported Version** if you want to force old phones to update.
3. Phones check `api/v1/app/latest` on their own and **prompt the employee to download and install** the new version. No store, no manual copying.

**Keep the signing keystore safe** (`D:\OrientSecure\orient-release.keystore` + its password): store a copy in a vault/second location. If it is ever lost, installed apps can never be updated again — you'd have to reinstall from scratch on every phone.

**Optional — company-owned phones:** if you give drivers company phones, an **MDM** (Microsoft Intune, or an Indian option like Scalefusion/Hexnode) can push the app and updates to all phones centrally and lock the phone down to just this app. This is a paid, per-phone add-on — only worth it if you manage the devices.

**Google Play (only if you want it):** a private/closed track on Google Play gives automatic updates too, but it adds a Play Console account, app review, and policy declarations (your app uses background location). The built-in channel above avoids all of that.

---

## 4. Publish steps for the servers (recommended Option C)

1. **Create the Azure resources** in Central India: an App Service plan (API), an App Service (Portal), an Azure SQL Database, a Storage account (Blob), and Front Door/App Gateway with WAF.
2. **Migrate the database:** export the current SQL Server 2014 database and import into Azure SQL (the Data Migration Assistant checks compatibility first). Point the API/portal connection string at it.
3. **Move evidence + releases storage** to Blob Storage; update the evidence storage path.
4. **Deploy the API and portal** to App Service (publish from the build, same binaries you deploy now).
5. **OCR:** leave Ollama on the office box; open a **VPN** between Azure and the office so only the API can reach it. (Or stand up one GPU VM.)
6. **DNS + TLS:** point `orientai.orientfashions.com` at Front Door; install your Sectigo certificate there. Keep the plain-IP access only as a temporary fallback.
7. **Lock it down** (section 5), test end-to-end from a real phone, then switch the phones over.

For a single-VM setup (Option B) the steps are the same as your current install (`Install-Orient.ps1`), just on the cloud VM, with managed backups/snapshots enabled and the firewall set so only 443 is public.

---

## 5. Security checklist — keeping the data safe

- **Only the API/portal are public (HTTPS/443).** The database and Ollama are never reachable from the internet.
- **Real TLS certificate** on the public endpoint (you have Sectigo). Keep the certificate-pinning in the app.
- **A Web Application Firewall** in front (Front Door/App Gateway WAF, or a reverse proxy) with rate limiting.
- **Fix the one known gap:** evidence images currently go to Ollama over plain **HTTP** — put Ollama behind **TLS** (or keep it on an isolated internal network). *(Run the `security-and-hardening` skill on this.)*
- **Encryption:** evidence is already AES-GCM encrypted; enable encryption-at-rest on the DB and storage (Azure does this by default).
- **Automatic encrypted backups** stored in India, and **test a restore** at least once.
- **Least privilege:** the API's database login should be able to read/write data only — not administer the server.
- **Keep secrets out of files:** connection strings and the JWT key already come from environment variables — keep it that way (or use Azure Key Vault).
- **Patching:** managed services (Option C) patch themselves; a VM (A/B) needs a monthly patch window.
- **Already strong in the app:** Argon2 passwords, one-device-per-employee binding, device approval, signed APK, JWT.

---

## 6. Backups & recovery

- **Database:** automatic daily backups (Azure SQL does this; on a VM, schedule SQL backups to blob/offsite). Keep ~30 days.
- **Evidence & APKs:** Blob Storage is redundant by default; on a VM, back up the evidence folder offsite.
- **Keystore:** the signing keystore + password in a vault and a second safe location.
- **Write down the recovery steps** and test them once so a restore is not the first time you try it.

---

## 7. Rough cost & effort

- **Option A (on-prem):** lowest cash cost; highest personal effort and risk.
- **Option B (one cloud VM):** low, predictable monthly cost; moderate effort (you run one server).
- **Option C (managed Azure):** higher monthly cost but least effort and most resilient.
- **The OCR GPU is the biggest single cost in any cloud** — keeping that box on-premises is usually the cheapest safe choice.

*(Exact prices depend on how many employees and photos per day and change over time — check current India-region pricing before committing.)*

---

## 8. Quick-start checklist

- [ ] Decide: managed Azure (C) or single India VM (B); keep OCR on-prem.
- [ ] Create resources in **Central India**.
- [ ] Migrate the database (off SQL Server 2014) and move evidence/APK storage.
- [ ] Deploy API + portal; connect to the DB and (via VPN) the OCR box.
- [ ] Put a WAF + real TLS in front; close everything except 443.
- [ ] Turn on automatic backups and **test a restore**.
- [ ] Fix the Ollama plain-HTTP gap.
- [ ] Upload the signed APK in **Portal → App Releases**; test update + login on a real phone.
- [ ] Switch the phones over.
