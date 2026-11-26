# Publishing OrientOne on Azure + syncing photos back to your office

A complete, go-slow runbook: from creating the Azure account, through API + database + OCR,
to the part you asked about — **how photos reach your own office machine and get removed from the
cloud server so the cloud disk stays small.**

> **Golden rule on who does what:** *you* create the account, the VM and all passwords/cards —
> I can't (and must never) enter those. I build the deployment package here, give you the exact
> commands, and troubleshoot each stage with you. **Do one stage, confirm it works, then the next.**

This runbook replaces nothing you've already done on-premise; it moves the same stack to a cloud VM
and then adds the photo-offload piece. It assumes **one Windows VM runs everything** (API, portal,
SQL Server, Ollama OCR, Workers) — the simplest model and the closest to your current office server.

---

## Part 0 — Understand the shape before you build

Your app stores two kinds of data:

| Data | Where it lives | Size growth |
|------|----------------|-------------|
| Records (attendance, fuel, visits, GPS, users) | **SQL Server database** | Slow — small rows |
| **Photos / selfies / fuel bills / audio** ("evidence") | **Files on the data disk**, under `…\Evidence\{year}\{month}\{kind}\{id}.jpg`. The database only stores the *path + checksum + size*, not the image bytes. | **Fast — this is what fills a disk** |

So "save space on the server" is almost entirely about the **evidence files**, not the database.
Knowing this makes the plan simple: **keep the database on the server; stream the photo files off to
your office; let the server keep only a recent window of photos.**

**One thing you must decide up front** (it changes the plan) — see *Part 6*. Your app already has a
built-in cleanup that deletes old evidence files automatically, but **it will not delete anything
younger than 1 year** (a deliberate safety/legal guard) and only for closed transactions. If a
1‑year window on the cloud is fine, Part 6 **Option A** needs *no code and no risk*. If you insist on
deleting photos from the cloud much sooner, that's **Option B**, which has a real downside (the portal
can no longer show those photos). Read Part 6 before you buy a big disk.

---

## Part 1 — Create the Azure account

1. Go to **https://azure.microsoft.com** → **Start free**, or **Pay as you go** if you already have a
   Microsoft account. Use a **company email**, never a personal one.
2. Azure asks for a **phone number** and a **card for identity verification**. New accounts get free
   credit and are not charged beyond free limits unless you explicitly upgrade. *(You do this — I can't
   enter card details.)*
3. **Turn on multi-factor authentication (MFA)** when Microsoft prompts. This single setting stops the
   majority of account takeovers. Keep the login in your password manager, not in a browser only.
4. Create a **Resource Group** named e.g. `rg-orientone-india` — a folder that holds everything, so you
   can see all costs and delete it cleanly later if needed.

**Cost orientation (check live prices in the portal before creating anything):** the VM is the main
monthly cost. **SQL Server Express is free** and fine while the database is under ~10 GB — and since
photos are files (not in the DB), the DB stays small for a long time. A static IP and backups are a
few dollars/month.

---

## Part 2 — Create the VM

Portal → **Virtual machines → Create → Azure virtual machine**:

- **Resource group:** `rg-orientone-india`.
- **Region:** **Central India (Pune)** — lowest latency for your phones.
- **Image:** **Windows Server 2022 Datacenter**.
- **Size:** at least **4 vCPU / 16 GB RAM** (e.g. `D4s_v5`). The OCR model needs ~10 GB RAM; move to
  **8 vCPU / 32 GB** if OCR feels slow later.
- **Administrator account:** pick a username and a **strong password** (you set and keep these — not in
  chat).
- **Inbound ports:** allow **RDP (3389)** and **HTTPS (443)** only.
- **Disks:** OS disk (default), plus **one Data disk** — this becomes your **`D:` drive** and holds the
  app, SQL data and **all evidence photos**. Size it from Part 6 once you've chosen Option A or B (start
  128 GB Premium SSD if unsure; you can grow it later).
- **Networking:** create a **Static public IP** (so the address never changes) and give the VM a DNS
  label.
- **Review + Create.**

### Immediately after it boots — lock down RDP (most important security step)
In the VM's **Networking**:
- Edit the **RDP (3389)** rule so **Source = your office public IP only**, never "Any".
- Better: enable **Just-in-time (JIT) VM access** so RDP is closed except for a short window you open
  on demand. **RDP open to the whole internet is the #1 cause of these servers being hacked.**

---

## Part 3 — Prepare the VM (prerequisites, in order)

RDP in, then install:

1. **Data disk:** Disk Management → bring the new disk **Online** → **Initialize (GPT)** → format as
   **`D:`** (NTFS).
2. **SQL Server 2022 Express** (free) → then **SQL Server Management Studio (SSMS)**. *(You can move to
   managed Azure SQL later with no app change — Part 9.)*
3. **IIS role** → then the **.NET 10 ASP.NET Core Hosting Bundle** (dotnet.microsoft.com). The bundle is
   what lets IIS run the API and portal.
4. **Ollama** (ollama.com/download/windows) → in a terminal: `ollama pull qwen2.5vl:7b`. Keep Ollama on
   **localhost only** — never expose port 11434.

I'll give you the exact download links/commands when you reach this stage.

---

## Part 4 — Deploy the API, database and portal

1. I package your current `D:\OrientApps` here (the apps + `Install-Orient.ps1`) into **one zip**.
   *(The signing keystore is never in that zip — it travels separately and privately.)*
2. Copy the zip to the VM's **`D:\`**, unzip to **`D:\OrientApps`**.
3. Run **`Install-Orient.ps1`** on the VM — the same installer you already use. It:
   - creates/migrates the **database** (runs all the SQL scripts),
   - creates the **IIS sites** for the **API** and the **portal**,
   - installs the **Workers** service (this is what runs the nightly retention + e-mail jobs),
   - writes the **connection string**, keys, and the **evidence root path** (your `D:\…\Evidence`).
4. Point the Ollama setting at the local engine: **`http://localhost:11434`**.
5. Create the first admin with the bootstrap command (I'll give it to you).

**Verify the API is alive:** browse `https://localhost/health` on the VM (ignore the cert name warning
locally). You should get a healthy response before going public.

---

## Part 5 — Make it secure and public

1. **Firewall (Azure Networking):** keep only **443** public. **Never** open **1433** (SQL) or **11434**
   (Ollama) to the internet.
2. **Windows Firewall on the VM:** allow 443 inbound; block the rest from outside.
3. **TLS certificate:** bind your **Sectigo `*.orientfashions.com`** certificate to the IIS site on 443
   (the same wildcard cert you already use).
4. **DNS:** at your domain provider, point **`orientone.orientfashions.com`** (A record) to the VM's
   **static public IP**. Wait for it to resolve, then test `https://orientone.orientfashions.com` from a
   phone on mobile data.
   > This also avoids the IP-address connection problem you hit earlier: the app validates the
   > certificate hostname, and the cert is for the **name**, not the IP — so always connect by the DNS
   > name, not the raw IP.
5. **Keep Ollama on localhost** — since it's on the same VM, nothing needs to reach it from outside.

---

## Part 6 — THE PART YOU ASKED ABOUT: photos to your office, then off the server

The goal: **every photo ends up safely on your own office machine, and the cloud server keeps only a
recent window — so the cloud disk never grows forever.**

There are two honest ways to do this. Read both; pick one.

### First, what the app already does (don't fight it)
Your Workers service runs a **nightly retention job**. For photos it uses the setting
**`PhotoRetentionDays`** (Portal → Settings → *Retention*):
- Default **400 days**. **It cannot be set below 365 days** — a deliberate guard so you can't
  accidentally destroy recent evidence.
- It only deletes files for **closed** transactions, marks the row first, deletes the file, then
  confirms — crash-safe.
- When it deletes a file, the **database row stays** (who/when/GPS/checksum remain), but the **image can
  no longer be opened in the portal**.

So the server **already** stops growing without bound: it self-trims to roughly **one year of photos**.
Your job is to make sure a **permanent copy is safely in your office before** that trim happens.

### Option A — Recommended, zero code, zero risk: *mirror down, let the server self-trim*
Keep ~1 year of photos on the cloud (portal can show them), copy everything to your office continuously,
and let the built-in retention delete the server's old copies.

**On your office machine (a Windows PC that stays on, or your current server):**

1. **Install AzCopy** (free Microsoft tool) or use a scheduled **`robocopy` over a secure channel**.
   The simplest robust approach is a nightly **pull** of the evidence folder from the VM to the office,
   mirroring only new/changed files:

   ```powershell
   # Runs on the OFFICE machine, nightly. Pulls new photos down into a permanent local archive.
   # (Connect to the VM's D:\ over a private channel — e.g. an Azure Files share, a VPN, or AzCopy with a SAS token.)
   robocopy "\\<vm-or-share>\Evidence" "E:\OrientArchive\Evidence" /E /COPY:DAT /DCOPY:DAT /R:3 /W:10 /MT:16 /XO /NP /LOG+:E:\OrientArchive\sync.log
   ```
   - `/E` all subfolders, `/XO` skip files already copied, `/MT:16` fast, `/LOG+` keeps a log.
   - This **only ever copies *to* the office** — it never deletes anything in the office. Your office
     archive is append-only and permanent.

2. **Verify the copy** before trusting it: the app stores a **SHA-256 checksum** of every file. Once a
   month, spot-check that a few archived files match (I can give you a tiny verify script that compares
   the archive against the `AppEvidence` checksums).

3. **Let the server trim itself:** leave `PhotoRetentionDays` at e.g. **400**. The cloud disk then holds
   about a year of photos at any time — bounded and predictable. Nothing is ever lost, because the
   office archive already has it.

**Disk sizing for Option A:** estimate *(photos/day) × (avg KB) × 400 days*. Example: 500 photos/day ×
400 KB × 400 days ≈ **80 GB**. A 128 GB data disk is comfortable; grow it in the portal if needed.

> **Why A is the right default:** no code changes, no risk to the portal, the office always has the
> master copy, and the cloud cost stays flat. If an auditor or manager wants a photo from 8 months ago,
> it's right there in the portal.

### Option B — Aggressive cloud savings: *offload early, serve from office*
Only if you truly want the **cloud** to hold just a few weeks of photos (e.g. a tiny/cheap disk) and are
willing to accept the downside.

**The downside, stated plainly:** once a photo is deleted from the cloud, **the portal cannot display
it** — the row remains but the image is gone from the server. To view it you (or a small helper service)
must fetch it back from the office archive. The built-in retention also **won't** delete anything under
365 days, so Option B needs a **custom offload job** rather than the built-in setting.

If you want Option B, we'd add a small, safe offload worker that, for files older than *N* days:
1. confirms the file already exists in the office archive **and the checksum matches**,
2. only then deletes the cloud copy,
3. marks the row so the portal shows "archived — request to restore" instead of a broken image.

This is real work (a new Workers job + a portal "restore from archive" path + tests). I'd scope and
build it as its own task if you choose B. **My recommendation is A unless cloud disk cost is a genuine
problem** — and at ~80 GB for a year, it rarely is.

### A note on the database side (same idea, already built in)
GPS points and logs also self-trim nightly (`GPSDataRetentionDays`, `RouteHistoryRetentionDays`) and are
**archived inside the database** before purge. Your **Azure Backup + nightly SQL backup** (Part 7) is the
"copy to safety" for the database — you don't need a separate DB offload.

---

## Part 7 — Backups & safety net

1. **Azure Backup** on the VM: daily, keep ~30 days. One click in the portal.
2. **Nightly SQL backup** to the data disk *and* to a storage account (I'll give you the SQL Agent /
   script). Databases and VMs can both fail — keep both backups.
3. **Signing keystore** (`orient-release.keystore` + its password): copy to a vault and a second safe
   place, **never** into any shared zip or the VM's public folders.
4. **Test a restore once** — a backup you've never restored is a hope, not a backup.
5. The **office photo archive** (Part 6) is itself a third copy of your evidence — back *it* up too
   (an external drive or a second location).

---

## Part 8 — Go live

1. From a **real phone on mobile data** (not office Wi‑Fi), install the app and test end to end: login,
   attendance, a fuel entry with a photo, a selfie, a visit.
2. Confirm the photo appears in the **portal**, and within a day confirm it also appears in the **office
   archive** folder (Part 6).
3. Open `https://orientone.orientfashions.com` in a browser — portal loads over HTTPS, no cert warning.
4. Watch it for a day. Then it's live. Keep the old office server as a **cold spare** for a couple of
   weeks before decommissioning.

---

## Part 9 — Later (optional, cheaper/stronger)

- Move the **database to Azure SQL** (managed backups, no SQL patching) — no app change.
- Move **evidence to Azure Blob Storage** with a **lifecycle rule** (auto-tier old photos to cheap "cool"
  storage, or auto-delete) — this is the cloud-native version of Part 6 and can replace the office pull
  if you'd rather keep everything in Azure cheaply.
- Put **Azure Front Door (WAF)** in front of the portal for extra protection.
- If OCR volume grows, give the VM a **GPU** or move OCR to a dedicated box.

---

## Quick decision summary

- **Photos fill the disk, not the database.** Plan around the evidence files.
- **The server already self-trims to ~1 year** and won't delete anything newer (safety guard).
- **Do Option A:** nightly mirror photos to the office (permanent, append-only), let the server trim its
  old copies. No code, no risk, flat cloud cost (~80 GB/year in the example).
- **Option B** (delete from cloud within weeks) is possible but means the portal can't show old photos
  without a restore step — a separate build, and only worth it if cloud disk cost is a real problem.
- **Always connect by the DNS name**, keep only **443** public, keep **SQL and Ollama on localhost**,
  and keep the **keystore** out of every zip.

*Tell me which option you want for photos (A or B) and whether the VM runs everything or you want the
database on Azure SQL — I'll turn the chosen path into exact, copy-paste commands for each stage.*
