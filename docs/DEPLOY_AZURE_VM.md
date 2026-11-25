# Going live on one Azure VM (Option B) — step by step

A single Windows VM in India that runs everything, just like your current office server — but in a datacentre with
better uptime, bandwidth and automatic backups. Do it **one stage at a time**; don't rush. Ask me at each stage.

> **What you do vs. what I help with:** you create the account and the VM (your card, your passwords — I can't and
> shouldn't enter those). I prepare the deployment package here, give you the exact commands, and troubleshoot each
> stage with you.

---

## What you'll end up with
- One Windows Server VM in **Central India** running IIS (API + portal), SQL Server, Ollama OCR and the Workers service.
- Only **HTTPS (443)** open to the internet; database and OCR stay internal.
- Automatic daily VM backups.
- `orientai.orientfashions.com` pointing at the VM.

---

## Stage 1 — Create the Azure account
1. Go to **https://azure.microsoft.com** → **Start free** (or **Pay as you go** if you already have a Microsoft account).
2. Sign in with a company Microsoft account (or create one). Use a **company email**, not a personal one.
3. Azure asks for a **phone number** and a **card for identity verification**. New accounts get free credit; you are not
   charged beyond free limits without explicitly upgrading. *(You do this step — I can't enter your card.)*
4. Turn on **multi-factor authentication** for the account (Microsoft prompts you). Keep the login safe.

**Cost note:** the main monthly cost is the VM itself. SQL Server **Express is free** (fine while the database is under
~10 GB — your photos are stored as files, not in the DB, so this lasts a while). Check current Central India prices in
the portal's price estimate before you create the VM.

---

## Stage 2 — Create the VM
In the Azure portal → **Virtual machines → Create → Azure virtual machine**:
- **Region:** Central India (Pune).
- **Image:** Windows Server 2022 Datacenter.
- **Size:** at least **4 vCPU / 16 GB RAM** (e.g. D4s_v5). The OCR model needs ~10 GB RAM; go to 8 vCPU / 32 GB if OCR
  feels slow later.
- **Administrator account:** pick a username and a **strong password** (you set these; keep them safe — not in chat).
- **Inbound ports:** allow **RDP (3389)** and **HTTPS (443)** for now.
- **Disks:** add one **Data disk** (e.g. 128 GB, Premium SSD) — this will hold the app, data and evidence (your `D:` drive).
- Create a **Static public IP** (so the address doesn't change) and give the VM a DNS label.
- Review + Create.

**Right after it's created — lock down RDP:** in the VM's **Networking**, edit the RDP rule so **Source = your office IP
only** (not "Any"). Better still, enable **Just-in-time VM access** so RDP is closed except when you open it. Leaving RDP
open to the whole internet is the #1 way these servers get attacked.

---

## Stage 3 — Prepare the VM (install the prerequisites)
RDP into the VM, then install, in order:
1. **The data disk:** open Disk Management, bring the new disk online, format it as **D:**.
2. **SQL Server** — **Express** (free) is fine to start: download "SQL Server 2022 Express", install, then install
   **SQL Server Management Studio (SSMS)**. *(We can move to Azure SQL later without touching the app.)*
3. **IIS + .NET hosting:** install the **IIS** role, then the **.NET 10 ASP.NET Core Hosting Bundle** (from dotnet.microsoft.com).
4. **Ollama:** install from **ollama.com/download/windows**, then in a terminal: `ollama pull qwen2.5vl:7b`.
5. *(Only if you'll also build APKs on this VM — not required; you can keep building them on your current machine.)*

I'll give you the exact download links/commands for each when you reach this stage.

---

## Stage 4 — Deploy OrientOne
1. I package your current deployment here into a single zip (your `D:\OrientApps` — the apps + `Install-Orient.ps1`).
2. Copy that zip to the VM's `D:\`, unzip to **`D:\OrientApps`**.
3. Run **`Install-Orient.ps1`** on the VM (the same installer you already use). It creates the database, the IIS sites
   (API + portal), the Workers service, and sets the connection string and keys.
4. Point the app's Ollama setting at the local engine: `http://localhost:11434`.
5. Create the admin account with the bootstrap step (I'll give you the command).

---

## Stage 5 — Make it secure and public
1. **Firewall:** in Azure Networking keep only **443** public. Do **not** open 1433 (SQL) or 11434 (Ollama) to the internet.
2. **TLS certificate:** bind your **Sectigo** certificate to the IIS site on 443 (same as now).
3. **DNS:** at your domain provider, point `orientai.orientfashions.com` (A record) to the VM's **static public IP**.
4. **Ollama over TLS or localhost only:** since Ollama is on the same VM, keep it on `localhost` (not exposed) — this also
   fixes the plain-HTTP gap.
5. **Windows Firewall** on the VM: allow 443 in; block the rest from outside.

---

## Stage 6 — Backups & safety net
1. Turn on **Azure Backup** for the VM (daily, keep ~30 days).
2. Schedule a nightly **SQL backup** to the data disk / a storage account as well.
3. Copy the **signing keystore** (`orient-release.keystore` + password) to a vault and a second safe place.
4. **Test a restore once** so you know it works.

---

## Stage 7 — Go live
1. From a **real phone**, install the app and test: login, attendance, a fuel entry, a selfie — end to end.
2. Check the portal opens over `https://orientai.orientfashions.com`.
3. Watch it for a day, then it's live. Decommission the old office server (or keep it as a cold spare) once you're happy.

---

## Later (optional, cheaper/stronger)
- Move the **database to Azure SQL** (managed backups, no SQL patching) — Option C, no app change.
- Move **evidence/APK files to Blob Storage**.
- Put **Azure Front Door (WAF)** in front for extra protection.
- If OCR volume grows, add a **GPU** or move OCR to a dedicated box.

---

### Which cloud?
This runbook uses **Azure** because your stack is Microsoft. **AWS (Mumbai)** works the same way (EC2 Windows + RDS/SQL).
A local Indian host with Windows VMs is also fine — the steps inside the VM are identical; only the "create the VM" screen differs.
