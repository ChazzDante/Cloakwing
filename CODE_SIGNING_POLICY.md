# Code signing policy

Cloakwing releases are signed with [Microsoft Azure Artifact Signing](https://azure.microsoft.com/products/artifact-signing)
(formerly Trusted Signing). The certificate is issued by Microsoft to the publisher after Microsoft
has verified the publisher's identity, and it chains to the Microsoft Trusted Root Program.

## What gets signed

Each release on the [Releases page](https://github.com/ChazzDante/Cloakwing/releases) ships one
Windows installer, `Cloakwing-x.y.z.msi`. Inside it, Cloakwing's own programs and libraries are
signed (`Cloakwing.exe`, `Sa.Host.exe`, `cloakwing-cli.exe`, `cloakwing-mcp.exe`, the Word/Excel
add-in and the `Sa.*` libraries), and then the installer itself is signed. Every signature carries
an RFC 3161 timestamp, so it stays valid after the short-lived signing certificate expires.

Third-party libraries bundled with Cloakwing (ONNX Runtime, Tesseract, SQLCipher and the others
in [THIRD-PARTY-NOTICES](legal/THIRD-PARTY-NOTICES.md)) are not signed with this certificate.
They carry their own maintainers' signatures where those exist.

## How a signed release is made

1. A version tag (`vX.Y.Z`) is pushed to this public repository.
2. The [Release workflow](.github/workflows/release.yml) builds the installer from that tag on a
   GitHub-hosted Windows runner. Nothing built on a personal computer is ever signed.
3. The workflow signs in to Azure with a short-lived OIDC token that Azure accepts only from this
   repository's `release` environment. No signing key or password is stored in GitHub, and the
   private key never leaves Microsoft's hardware security modules.
4. Cloakwing's own files are signed, the installer is built from them, and the installer is
   signed. The workflow refuses to publish if any signature is not valid.
5. The signed installer and its SHA-256 hash are attached to the release, and the
   [download page](https://pantelis.us/cloakwing/download/) serves it straight away.

You can check a download yourself in PowerShell:

```powershell
Get-AuthenticodeSignature .\Cloakwing-2.0.1.msi | Format-List Status, SignerCertificate
Get-FileHash .\Cloakwing-2.0.1.msi -Algorithm SHA256
```

`Status` should be `Valid` and the signer should be the publisher named on the release. The hash
should match the one listed on the release.

## Team roles

| Role | Who | What they do |
|---|---|---|
| Committers and reviewers | [ChazzDante](https://github.com/ChazzDante) | Write and merge changes; review every pull request from outside contributors before it is merged. |
| Approvers | [ChazzDante](https://github.com/ChazzDante) | Approve each signing request. |

All team members use multi-factor authentication on GitHub and on Azure. Outside contributions
come in only through pull requests, which a committer reviews before merging.

## Privacy

This program will not transfer any information to other networked systems unless specifically
requested by the user or the person installing or operating it.

Cloakwing makes no network connections. The only exceptions are the **Donate** and **Source**
buttons, which open a page in your web browser when you click them. See the full
[privacy policy](legal/PRIVACY-POLICY.md).

## Changes to your system

The installer runs for your Windows user only and needs no administrator rights. It:

- installs to `%LOCALAPPDATA%\Programs\Cloakwing` and adds a Start menu shortcut;
- registers the Word/Excel sidebar, switched **off** until you turn it on in the app;
- adds **Review with Cloakwing** to the File Explorer right-click menu and a **Send to** shortcut;
- starts the Cloakwing engine when you sign in to Windows;
- adds the `cloakwing` and `cloakwing-mcp` commands to your user PATH.

You can turn the Explorer entry off in the app (**Policy & audit**) and the startup entry off in
**Windows Settings → Apps → Startup**.

## Uninstalling

Remove Cloakwing from **Windows Settings → Apps → Installed apps**, or run
`msiexec /x Cloakwing-x.y.z.msi`. That undoes everything listed above. Your vault and audit log in
`%LOCALAPPDATA%\Cloakwing` are kept so you can still restore old documents; add `DELETEDATA=1`
to the `msiexec` command to remove them too.

## Reporting a problem

If you think a signed Cloakwing file was misused or did something it shouldn't, see
[SECURITY.md](SECURITY.md).
