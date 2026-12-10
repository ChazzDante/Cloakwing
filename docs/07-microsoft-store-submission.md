# 7. Microsoft Store Submission

Cloakwing goes to the Store as a **signed MSI** (a Win32 app submission in Partner Center).
The MSI is the installer users already get, so every feature works as it does today: the
Word/Excel sidebar, the File Explorer entries, the engine starting at sign-in, and the `sa` /
`cloakwing-mcp` commands.

Why not MSIX: a packaged app's registry writes stay private to the package, and Word and Excel only
load COM add-ins registered in the real registry. Microsoft documents no supported way for an MSIX
to provide an in-process Office COM add-in (`desktop6:RegistryWriteVirtualization` is documented
for certain games only and was ignored in testing; per-key `virtualization:ExcludedKeys` behaved
inconsistently; `com:Extension` covers out-of-process servers only). The MSIX build passed the
App Certification Kit, and its startup task, Explorer verb and command aliases worked, but without
the sidebar it is not worth shipping. That work is kept on the local branch
`experiment/msix-packaged`; `packaging/` and `scripts/package-msix.ps1` remain for reference.

---

## 1. What the Store requires of an MSI (Store policy 10.2.9, MSI/EXE package requirements)

| Requirement | Status |
|---|---|
| The MSI **and every PE file in it** Authenticode-signed with a certificate that chains to the Microsoft Trusted Root Program. The Store does **not** re-sign MSI/EXE files. | Build ready (`-CertThumbprint`, `-PfxPath` or Trusted Signing, see §2). **Needs your certificate.** |
| Silent install, no installer UI (a UAC prompt is allowed). | Yes: `msiexec /i Cloakwing-<version>.msi /qn`, per-user, no admin needed. |
| Standalone installer: nothing downloaded during setup. | Yes: models, rule packs and the .NET runtime are inside the MSI. |
| Hosted at an **HTTPS URL that never changes after submission**; a new version gets a new URL. | **To do** (see §3). |
| Product available to PC devices only. | Yes. |
| **Privacy policy URL** (policy 10.5.1; always required for Win32 apps). | Done: https://github.com/ChazzDante/Cloakwing/blob/master/legal/PRIVACY-POLICY.md |
| Changes to the user's Windows experience use supported methods and have consent (policy 10.2.8). | The engine starts at sign-in (a `Run` entry) and Explorer gets "Review with Cloakwing". Say so in the listing. Users can remove the Explorer entry in the app (Policy & audit) and switch the startup entry off in Windows Settings > Apps > Startup. |
| Clean uninstall (policy 10.2.7). | Uninstall removes the program, the Office add-in, the Explorer entries, the startup entry and the PATH entry. The data folder (encrypted vault, audit log) is kept on purpose so masked documents can still be restored; `msiexec /x ... DELETEDATA=1` removes it too. State this in the listing (the privacy policy already does). |

The Store versions Win32 apps through the installer itself: bump `-Version` in
`scripts/build-installer.ps1` for each release.

## 2. Code signing

`scripts/build-installer.ps1` signs every unsigned `.exe` and `.dll` in the stage folder before the
WiX step (25 files today: the app, engine, CLI, MCP server, Office add-in and the SQLite/YAML
libraries; Microsoft's own .NET files are already signed) and the MSI after it, with SHA-256 and an
RFC 3161 timestamp. `scripts/sign-files.ps1` does the work and can be run on its own.

### Option A: Azure Artifact Signing (formerly Trusted Signing), the cheapest trusted option

This is the option Cloakwing uses. The full setup, including the GitHub release workflow, is in
[10-release-signing.md](10-release-signing.md).

1. In the Azure portal create a **Trusted Signing account** and complete **identity validation**
   (organisation, or individual developer where offered; it takes from hours to days).
2. Create a **Public Trust** certificate profile, and give your user the role
   *Trusted Signing Certificate Profile Signer* on the account.
3. Install the signing client (NuGet package `Microsoft.Trusted.Signing.Client`) and note the path of
   `Azure.CodeSigning.Dlib.dll` (x64).
4. Write `metadata.json` (keep it out of the repository):
   ```json
   { "Endpoint": "https://<region>.codesigning.azure.net/",
     "CodeSigningAccountName": "<account>",
     "CertificateProfileName": "<profile>" }
   ```
5. Sign in with the Azure CLI (`az login`), then build:
   ```powershell
   powershell -ExecutionPolicy Bypass -File scripts\build-installer.ps1 -Version 1.0.1 `
     -TrustedSigningMetadata C:\signing\metadata.json `
     -TrustedSigningDlib C:\signing\bin\x64\Azure.CodeSigning.Dlib.dll
   ```
   Check current pricing and eligibility on Azure before signing up.

### Option B: an OV or EV code-signing certificate from a certificate authority

- Certificate in your store or on a USB token: `-CertThumbprint <thumbprint>`.
- Certificate file: `-PfxPath C:\signing\cert.pfx` with the password in `SA_PFX_PASSWORD`.

### Check a signed build

```powershell
Get-AuthenticodeSignature installer\out\Cloakwing-1.0.1.msi | Format-List Status, SignerCertificate
```
`Status` must be `Valid`. The pipeline was tested end to end with a local test certificate (which
Windows reports as untrusted, as expected): all 25 files and the MSI were signed, and the signed
build installed and ran normally.

## 3. Hosting the installer

The Store downloads the MSI from your URL, so it must be public, HTTPS, and never change. The
`ChazzDante/Secure-Automation` repository is private, so its GitHub Releases cannot serve it.
Options:

- **GitHub Release on a public repository** (for example a public `cloakwing-releases`
  repo): one release per version, URL like
  `https://github.com/<owner>/<repo>/releases/download/v1.0.1/Cloakwing-1.0.1.msi`.
  Release files may be up to 2 GB; the MSI is about 132 MB.
- **Cloudflare R2** (already used for pantelis.us DNS) with a custom domain such as
  `downloads.pantelis.us`, one path per version.

The pantelis.us Pages site itself is not suitable: Git hosting limits single files to 100 MB.

## 4. Partner Center listing

- **Privacy policy URL:** https://github.com/ChazzDante/Cloakwing/blob/master/legal/PRIVACY-POLICY.md
- **Support contact:** customer.support@pantelis.us (the address the site publishes).
- **Description:** offline, no telemetry, no account; what is masked; that the engine starts at
  sign-in (switch it off in Windows Settings > Apps > Startup) and adds a right-click entry
  (removable in the app); that the data folder is kept on
  uninstall so masked documents can be restored.
- **Screenshots:** `packaging/store-screenshots/` has ten PNGs, 1920 pixels wide (the Store
  minimum is 1366x768), synthetic data only, numbered in upload order. The app shots are rendered
  with `Cloakwing.exe --snapshot <file> [--tab ...] --size 1920x1080 --scale 1`; the
  Word and Excel ones are maximized windows on a 1920x1080 screen.
- **Box art logo (1:1):** required for MSI listings; render it from the app icon.
- **Age rating:** answer the IARC questionnaire (no user-generated sharing, no ads, no purchases).
- **Third-party notices:** shipped in `legal/` (ONNX Runtime, SQLCipher, YamlDotNet, the BERT
  model and others). Keep it current with each release.
- **Disclaimer** (also in the app): masking reduces but does not eliminate re-identification risk;
  detection can miss values; review is required.

## 5. App Certification Kit results (MSI, desktop app tests)

Run before submitting: `appcert test -apptype desktop -setuppath <msi> -setupcommandline "/qn"
-appusage peruser -reportoutputpath <report.xml>` (elevated; it installs and then uninstalls the
app).

Last run (version 1.0.0, unsigned): overall WARNING, no failures. Fixed since: unsigned files
(signing above), missing `requestedExecutionLevel` and legacy `dpiAware` in the app manifest.
Expected to remain, by design:

- *Install to Program Files*: the MSI installs per user to `%LOCALAPPDATA%\Programs` so no admin
  rights are needed.
- *Loading apps on Windows startup*: the engine's `Run` entry.
- *Write to %WINDIR%*: Windows Installer's own `~DF*.TMP` files in `C:\Windows\SystemTemp`.
- *Single user registry check*: the Add/Remove Programs values written during an elevated test
  install.

## 6. Release checklist

1. Bump the version; run `bash tests/run-all.sh`.
2. Build signed: `scripts\build-installer.ps1 -Version <v> <signing option>`; confirm `Status: Valid`.
3. Run the App Certification Kit on the signed MSI.
4. Upload the MSI to its new, permanent URL.
5. In Partner Center: new submission, package URL, `/qn` silent install, listing updates, submit.
