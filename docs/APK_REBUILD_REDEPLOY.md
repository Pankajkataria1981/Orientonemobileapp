# Rebuild and redeploy the phone app (signed APK)

For getting the fuel-wizard reorder + CNG OCR (and any later mobile change) onto the phones. The app version has been
bumped to **1.0.16 / versionCode 16** in `src/Orient.Mobile/Orient.Mobile.csproj` (the in-app update only offers a build
with a higher versionCode than the one installed).

> **Never reuse a versionCode.** The portal rejects a second upload of a code it has already seen (even a withdrawn one),
> and a phone will not install a build whose internal versionCode is not higher than what it already has. A withdrawn
> release still occupies its number, so always move to the next code (15 was burned by a bad upload → ship 16).

> The signing keystore and its password are **yours**. I never handle them. You run the signing command below; the
> keystore stays on your build machine and never goes into the repo or any shared package.

## 1. Build and sign the release APK

Find your key alias once (prompts for the keystore password) — note the **`Alias name:`** it prints:
```powershell
keytool -list -v -keystore D:\OrientSecure\orient-release.keystore
```

Enter the keystore password so it doesn't show on screen or stay in history:
```powershell
$sec = Read-Host "Keystore password" -AsSecureString; $pw = [Runtime.InteropServices.Marshal]::PtrToStringAuto([Runtime.InteropServices.Marshal]::SecureStringToBSTR($sec))
```

Build + sign — this keystore's alias is **`orient`** (confirmed with `keytool`; a wrong or placeholder alias is what
makes `jarsigner.exe` exit with code 1):
```powershell
dotnet publish src\Orient.Mobile\Orient.Mobile.csproj -f net10.0-android -c Release -p:AndroidKeyStore=true -p:AndroidSigningKeyStore=D:\OrientSecure\orient-release.keystore -p:AndroidSigningKeyAlias=orient -p:AndroidSigningStorePass=$pw -p:AndroidSigningKeyPass=$pw
```

Clear the password from the session when done:
```powershell
$pw = $null; [GC]::Collect()
```

The signed APK lands at:
```
src\Orient.Mobile\bin\Release\net10.0-android\publish\com.orientfashions.fieldforce-Signed.apk
```

## 2. Publish it to the phones (no app store — in-app update)

In the admin portal → **App Releases** → **Upload signed APK**:
- **APK file:** the `...-Signed.apk` from step 1.
- **Version name:** `1.0.16`  ·  **Version code:** `16`.
- **Min. supported version code:** leave as is, unless you want to force everyone below a code to update.
- **Release notes (English / Hindi):** e.g. "A framing box helps you line up the plate, odometer and pump so the photo
  reads accurately; the app now reads only the subject inside the box (no more picking up the pump next door), and
  offers to retake a photo that was too blurry or didn't add up instead of saving a wrong value."
- Tick **Mandatory** if every phone must take it; tick **Publish immediately** to offer it now.
- Press **Upload**. The server checks the .apk, computes the **SHA-256** itself, and sends it to phones for
  verification — you don't compute the hash.

Phones then get the update on next sign-in / heartbeat: a dialog with the notes, download to cache, hash check, then
the Android installer (the new APK must be signed with the **same** keystore as the installed app, or Android refuses
it — which is why the keystore must never change).

## If `jarsigner.exe` exits with code 1
The compile succeeded; only signing failed. Usual causes, in order:
1. **Wrong / placeholder alias** — the alias passed isn't in the keystore. Run the `keytool -list` step and copy the
   exact `Alias name`.
2. **Wrong keystore password** — re-run the `Read-Host` step and type it carefully.
3. **Key has its own password** different from the store password — then set `-p:AndroidSigningKeyPass=` to the key's
   password (which may differ from `-p:AndroidSigningStorePass=`).

## If the portal refuses the APK as signed with `CN=Android Debug`
The uploaded file was the **debug-signed** build, not the release-signed one. A plain `dotnet build` (and the APK under
`bin\Release\net10.0-android\` **without** a `publish\` folder) is auto-signed with Android's throwaway debug key. Only
`dotnet publish` with the `AndroidSigning*` parameters above produces the release-signed APK, and it lands in the
**`publish\`** subfolder as `...-Signed.apk`. Upload **that** file. Confirm the signer before uploading:
```powershell
$apksigner = Get-ChildItem "$env:LOCALAPPDATA\Android\Sdk\build-tools","${env:ProgramFiles(x86)}\Android" -Recurse -Filter apksigner.bat -ErrorAction SilentlyContinue | Select-Object -First 1 -ExpandProperty FullName
& $apksigner verify --print-certs "src\Orient.Mobile\bin\Release\net10.0-android\publish\com.orientfashions.fieldforce-Signed.apk"
```
The printed SHA-256 must equal the release cert `54e29b8942ac972163ae9605faf7a9c507fb352dfad48f6684f317c190948d39` — not
a `CN=Android Debug` certificate.

## Notes
- **Same keystore every time.** If this keystore is ever lost, phones cannot update in place — they'd have to
  uninstall/reinstall. Keep `D:\OrientSecure\orient-release.keystore` backed up securely and off the repo.
- Only the **mobile** changes need this. Server-side changes (the Ollama keep-alive, OCR fallback, confidence gating)
  ship via `Update-Orient.ps1` and need no APK.
- Next time, bump `ApplicationDisplayVersion` / `ApplicationVersion` in the csproj again before building.
