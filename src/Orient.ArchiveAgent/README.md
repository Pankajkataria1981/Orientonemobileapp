# Orient Archive Agent (office-side)

Small Windows service that runs **on an always-on PC in your office**. It pulls every evidence photo from the
OrientOne server into a local, append-only archive, **re-verifies each file's SHA-256**, and tells the server it
holds a verified copy. Only then will the server delete its own copy (Option B photo offload). The agent also
pushes a file back when an admin clicks **Request restore** in the portal.

The agent **never deletes** anything from the local archive.

## 1. Generate the API key (once)

Pick a long random key (e.g. `openssl rand -hex 32`, or any 40+ random characters). The **server** stores only its
SHA-256 hash; the **agent** holds the plaintext key.

Compute the hash to put on the server:

```powershell
$key = "PASTE-YOUR-RANDOM-KEY-HERE"
[BitConverter]::ToString([System.Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($key))).Replace("-","").ToLower()
```

On the **server**, put that hash in `Orient.API` `appsettings.json` (or an env var) and restart the API:

```json
"ArchiveAgent": { "ApiKeyHash": "<the-64-char-hash>" }
```

Leaving `ApiKeyHash` empty disables all `/api/v1/archive` endpoints (the feature is off by default).

## 2. Configure the agent

Edit `appsettings.json`:

- `ServerBaseUrl` — always `https://…` (the DNS name, not an IP, so the certificate validates).
- `ApiKey` — the plaintext key from step 1.
- `ArchiveRoot` — a local folder on a disk with plenty of room, e.g. `E:\OrientArchive\Evidence`. **Back this folder up** (it becomes the master copy of your photos).
- `PollIntervalSeconds` — how often to sync (default 300).

## 3. Run it

Foreground (testing):

```powershell
dotnet run --project src/Orient.ArchiveAgent
```

As a Windows service (production):

```powershell
dotnet publish src/Orient.ArchiveAgent -c Release -o C:\OrientAgent
New-Service -Name OrientArchiveAgent -BinaryPathName "C:\OrientAgent\Orient.ArchiveAgent.exe" -StartupType Automatic
Start-Service OrientArchiveAgent
```

## 4. Turn offload on (only after the archive is built)

1. Let the agent run until the portal's **Photo Archive** page shows photos "Confirmed by office" and a recent
   "Last office confirmation" time.
2. Only then, in **Portal → Settings → Retention**, set **PhotoOffloadEnabled = true** and
   **PhotoOffloadAfterDays** (default 30). The nightly job then removes confirmed photos older than that from the
   server. Nothing is ever deleted that the office has not verifiably received.

## Safety notes

- The server never deletes a photo unless this agent has confirmed a checksum-matched copy.
- If a download checksum does not match, the agent logs it and does **not** confirm — so that photo stays on the server.
- Keep the TLS certificate valid on the server; if you use an internal CA, install that CA on the office PC rather
  than disabling certificate validation.
