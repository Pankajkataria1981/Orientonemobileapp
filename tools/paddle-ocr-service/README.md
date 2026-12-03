# OrientOne fast OCR tier (PaddleOCR)

A tiny HTTP OCR service that reads fuel-wizard photos (number plate, odometer, pump display, receipt) with
**PaddleOCR** and returns the **same JSON** the server's Ollama vision client already understands. It is the **fast
middle tier** in the three-tier OCR pipeline:

| Tier | Where | Speed | Role |
|---|---|---|---|
| 1 — ML Kit | on the phone | instant | first read; trusted when the plate matches the vehicle master |
| **2 — PaddleOCR (this)** | **office PC (same box as Ollama)** | **~0.3–2 s on CPU** | fast server read when the phone can't, or the plate isn't in the master |
| 3 — Ollama vision | office PC | 40–120 s | deep read for the hard photos tier 2 is unsure about |

The server calls tier 2 first and only falls through to tier 3 (Ollama) when this service is **down** or reads with
**low confidence** (`PaddleOcr:FallbackOnLowConfidence`, default true). Nothing on the phone changes — the APK still
calls `fuel/ocr`; the server does the tiering.

## Privacy (important)
Evidence images are personal data and **must never leave the office network**. This service reads each image
transiently for OCR and **never writes it to disk and never forwards it anywhere**. Run it on the office OCR box and
bind it to the **LAN / Tailscale address only** — never expose it to the public internet. That is exactly why we are
**not** using a cloud OCR (e.g. Google Cloud Vision): it would upload the photos off-network.

## Install (Windows, office PC `ofpl1393`)
Python 3.10–3.12 recommended. From this folder:

```powershell
py -3.12 -m venv .venv
.\.venv\Scripts\Activate.ps1
pip install -r requirements.txt
```

First run downloads the small English detection+recognition+angle models (~15 MB) into `%USERPROFILE%\.paddleocr`.

## Run
```powershell
.\.venv\Scripts\python.exe -m uvicorn app:app --host 0.0.0.0 --port 8099
```

Bind to the Tailscale IP instead of `0.0.0.0` to keep it off other interfaces, e.g. `--host 100.x.y.z`.

- Health: `GET http://<host>:8099/health` → `{"status":"ok","engine":"paddleocr"}`
- Read:   `POST http://<host>:8099/ocr` — multipart `file=<jpeg>`, `kind=NumberPlate|Odometer|PumpDisplay|Receipt`

`SelfieCheck` is **not** handled here (it counts faces, not text) — the server keeps sending that to Ollama.

### Run it as a background service

**Built-in, no download — Task Scheduler at startup as SYSTEM** (recommended):
```powershell
$py  = "C:\OrientApps\paddle-ocr\.venv\Scripts\python.exe"
$dir = "C:\OrientApps\paddle-ocr"
$action    = New-ScheduledTaskAction -Execute "cmd.exe" -Argument "/c `"$py -m uvicorn app:app --host 127.0.0.1 --port 8099 >> $dir\service.log 2>&1`"" -WorkingDirectory $dir
$trigger   = New-ScheduledTaskTrigger -AtStartup
$principal = New-ScheduledTaskPrincipal -UserId "SYSTEM" -LogonType ServiceAccount -RunLevel Highest
$settings  = New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1)
Register-ScheduledTask -TaskName "OrientPaddleOcr" -Action $action -Trigger $trigger -Principal $principal -Settings $settings -Force
Start-ScheduledTask -TaskName "OrientPaddleOcr"
```
The first start as SYSTEM re-downloads the ~15 MB models under the SYSTEM profile; output goes to `service.log`. On the
office standby, change `--host 127.0.0.1` to the box's Tailscale IP.

**Alternative — NSSM** (a third-party download from nssm.org):
```powershell
nssm install OrientPaddleOcr "C:\OrientApps\paddle-ocr\.venv\Scripts\python.exe" "-m uvicorn app:app --host 127.0.0.1 --port 8099"
nssm set OrientPaddleOcr AppDirectory "C:\OrientApps\paddle-ocr"
nssm start OrientPaddleOcr
```

## Point the server at it
In the API (and Workers) `appsettings.json`, enable the `PaddleOcr` section. One endpoint:
```json
"PaddleOcr": {
  "BaseUrl": "http://100.x.y.z:8099",
  "Enabled": true,
  "TimeoutSeconds": 8,
  "RequireHttps": false,
  "FallbackOnLowConfidence": true,
  "FallbackConfidenceThreshold": 0.5
}
```

### Two endpoints (VM primary + office standby)
Run one PaddleOCR on the **VM** (fastest — same box as the API, no Tailscale hop) and one on the **office box** as a
standby, and add a `Fallback`:
```json
"PaddleOcr": {
  "BaseUrl": "http://localhost:8099",            // VM PaddleOCR (primary, fast)
  "Enabled": true,
  "TimeoutSeconds": 8,
  "FallbackOnLowConfidence": true,
  "FallbackConfidenceThreshold": 0.5,
  "Fallback": {                                    // office PaddleOCR (standby)
    "BaseUrl": "http://100.x.y.z:8099",
    "Enabled": true,
    "TimeoutSeconds": 8
  }
}
```
Resulting chain: **VM PaddleOCR → (only if it is DOWN) office PaddleOCR → (down or low-confidence) Ollama**. The two
PaddleOCR boxes run the same model, so the office one is a pure availability standby — a *low-confidence* read from the
VM skips it and goes straight to Ollama (retrying the same model would give the same weak answer). The phone's ML Kit is
still tier 1; this is tiers 2–3; Ollama is the deep tier 4.

Leave `Enabled: false` (or omit the section) to keep the current Ollama-only behaviour. Put a TLS reverse proxy in front
and set `RequireHttps: true` once the images would otherwise cross the network in clear text (same rule as Ollama).

## Notes on accuracy
This tier is tuned to be fast and to **know when it is unsure** — a weak or empty read returns low confidence so the
server hands the photo to the deep Ollama model. The authoritative pass still runs in verification, where a read that
matches the fleet master is auto-corrected regardless of which tier produced it.
