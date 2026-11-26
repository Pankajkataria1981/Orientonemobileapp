# Move server OCR to the office PC (A + B + C)

**Goal:** take the OCR model off the Azure VM entirely. Ollama runs on your always‑on **office PC**
(the same one that runs the ArchiveAgent), using the **lighter 3B model** that **unloads when idle**, reachable
from Azure only over a **private tunnel** and protected with **TLS + a key**. Evidence images never touch the public
internet and never leave your own hardware.

End state:

```
Azure VM (API + Workers)  ──TLS+key over private tunnel──▶  Office PC: Caddy ─▶ Ollama (127.0.0.1:11434, qwen2.5vl:3b)
   no Ollama here any more                                  idle‑unload, single model
```

Server OCR is **advisory** — it only adds review flags. If the office box is ever unreachable, the VM simply records
`SERVER_OCR_UNAVAILABLE` and carries on; nothing is blocked and nothing is auto‑approved.

---

## Part 1 — On the office PC (the new OCR box)

### 1a. Install Ollama + the lighter model (B)
Install Ollama for Windows (ollama.com/download/windows), then in a terminal:
```powershell
ollama pull qwen2.5vl:3b
```
`qwen2.5vl:3b` uses roughly half the memory of `7b` and is still a capable reader. (`moondream` ~1.7 GB is even
smaller but noticeably weaker — only if the PC is very tight.)

### 1b. Idle‑unload + single model, bound to localhost (A)
Run **as Administrator**, then restart Ollama (quit from the tray and relaunch, or reboot):
```powershell
setx OLLAMA_KEEP_ALIVE "30s" /M
```
```powershell
setx OLLAMA_MAX_LOADED_MODELS "1" /M
```
```powershell
setx OLLAMA_NUM_PARALLEL "1" /M
```
```powershell
setx OLLAMA_HOST "127.0.0.1:11434" /M
```
`OLLAMA_HOST=127.0.0.1` keeps Ollama listening **only on localhost** — the proxy in step 1d is the only thing that
reaches it. Check it unloads when idle with `ollama ps` (empty a few seconds after a request).

> The app now also sends `keep_alive` on every request (default `30s`, setting `Ollama:KeepAlive`), so the model
> unloads even if the env var above is missed. Set both.

### 1c. Private tunnel between Azure and the office (C)
Use a private link so the office PC is **never exposed to the public internet**. Simplest is **Tailscale** (or
WireGuard / an Azure site‑to‑site VPN):
- Install Tailscale on **both** the office PC and the Azure VM, sign in to the same tailnet.
- Note the office PC's tailnet name, e.g. `ocr-pc.yourtailnet.ts.net` (or its `100.x.y.z` address).
- Get a TLS cert for that name: `tailscale cert ocr-pc.yourtailnet.ts.net` (writes a .crt/.key you point Caddy at).

### 1d. TLS + bearer key in front of Ollama (C)
Generate a long random key (keep it secret):
```powershell
[Convert]::ToBase64String((1..32 | ForEach-Object { Get-Random -Maximum 256 }))
```
Install **Caddy** (caddyserver.com) and use this `Caddyfile` (replace the host, cert paths and key):
```
ocr-pc.yourtailnet.ts.net {
    tls C:\caddy\ocr-pc.yourtailnet.ts.net.crt C:\caddy\ocr-pc.yourtailnet.ts.net.key
    @unauth not header Authorization "Bearer PASTE-THE-RANDOM-KEY-HERE"
    respond @unauth "unauthorized" 401
    reverse_proxy 127.0.0.1:11434
}
```
Run Caddy as a service. Now `https://ocr-pc.yourtailnet.ts.net` serves Ollama over TLS and refuses anything without
the key. Nothing is open to the internet; only devices on your tailnet can even reach it.

---

## Part 2 — On the Azure VM (point the app at the office, drop local Ollama)

Set these so the API **and** Workers use the office OCR box (run **as Administrator**):
```powershell
setx Ollama__BaseUrl "https://ocr-pc.yourtailnet.ts.net" /M
```
```powershell
setx Ollama__ApiKey "PASTE-THE-SAME-RANDOM-KEY-HERE" /M
```
```powershell
setx Ollama__RequireHttps "true" /M
```
```powershell
setx Ollama__VisionModel "qwen2.5vl:3b" /M
```
`RequireHttps=true` makes the app **refuse** to send images over anything but HTTPS — so a mis‑configuration can
never leak evidence images in the clear. The `ApiKey` is sent as `Authorization: Bearer` automatically.

Then apply and reclaim the RAM:
```powershell
Restart-WebAppPool OrientApi; Restart-WebAppPool OrientAdmin
```
```powershell
Restart-Service OrientWorkers
```
Finally **stop/uninstall Ollama on the VM** (it's no longer used there) and keep **11434 closed** in both the Windows
firewall and the Azure NSG. That frees the 6–8 GB the VM was losing to the model.

---

---

## Part 3 — Resilience and efficiency (optional, all on the VM)

Two settings make the system tougher and lighter. Both are **advisory‑safe**: if everything is off or down, nothing
is blocked and nothing is auto‑approved.

### 3a. Fallback to a small local model when the office is down (C)
Keep a **cold** `qwen2.5vl:3b` standby on the VM that only loads during an office outage (its `KeepAlive` unloads it
again). The app tries the office first and fails over automatically. Install Ollama on the VM, `ollama pull
qwen2.5vl:3b`, set `OLLAMA_KEEP_ALIVE=30s` there too, then point the fallback at it (run **as Administrator**):
```powershell
setx Ollama__Fallback__Enabled "true" /M
```
```powershell
setx Ollama__Fallback__BaseUrl "http://127.0.0.1:11434" /M
```
```powershell
setx Ollama__Fallback__VisionModel "qwen2.5vl:3b" /M
```
```powershell
setx Ollama__Fallback__KeepAlive "30s" /M
```
Localhost is exempt from the HTTPS rule, so the fallback needs no cert. (If you'd rather keep the VM **completely**
Ollama‑free, skip 3a — an office outage then just defers the second opinion, which is already handled.)

Optional: also fail over on a **low‑confidence** office read, not only an outage —
`setx Ollama__FallbackOnLowConfidence "true" /M` (threshold `Ollama__FallbackConfidenceThreshold`, default 0.5).

### 3b. Only run server OCR where it helps (the big efficiency win)
Skip the server pass for images the **phone already read with high confidence**; it still runs for weak, missing or
manually‑typed values and always for the receipt. This cuts OCR volume sharply — less memory, less office dependency.
On the VM:
```powershell
setx Workers__Verification__ServerOcrConfidenceGating "true" /M
```
```powershell
setx Workers__Verification__ServerOcrSkipDeviceConfidence "0.90" /M
```
Restart the OrientWorkers service after changing these.

---

## Verify
- Office PC: `ollama ps` shows the model load on a request and unload ~30 s later.
- Azure VM: `https://orientone.orientfashions.com:5443/health` → the `ollama` check should read **Healthy** (or
  **Degraded** only if the tunnel is down — never a hard failure).
- Submit a fuel entry from a phone; in the portal the transaction should show a server‑OCR result (or
  `SERVER_OCR_UNAVAILABLE` if the office box is off — both are fine).

## Security checklist
- [ ] Ollama bound to `127.0.0.1` on the office PC; not on any public interface.
- [ ] Office PC reachable from Azure **only** over the private tunnel (Tailscale/WireGuard/VPN) — never a public port.
- [ ] Caddy requires the bearer key and serves TLS; the key lives in environment variables, never in appsettings.
- [ ] `Ollama__RequireHttps=true` on the VM's API and Workers.
- [ ] 11434 closed on the VM firewall and the Azure NSG; Ollama removed from the VM.
- [ ] The key is long and random; rotate it if the office PC is ever reimaged.
