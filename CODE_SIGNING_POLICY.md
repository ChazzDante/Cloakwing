# Code signing policy

Cloakwing releases are code-signed with [Azure Artifact Signing](https://learn.microsoft.com/azure/artifact-signing/),
Microsoft's managed signing service. The certificate is issued to the project's maintainer,
**Chazz Jeremie**, after Microsoft verified his identity. That is the publisher name Windows shows
when you install Cloakwing.

## What gets signed

Each release on the [Releases page](https://github.com/ChazzDante/Cloakwing/releases) ships one
Windows installer, `Cloakwing-x.y.z.msi`. Every program and library inside it is signed, then the
installer itself. That includes Cloakwing's own files (`Cloakwing.exe`, `Sa.Host.exe`,
`cloakwing-cli.exe`, `cloakwing-mcp.exe`, the Word/Excel add-in and the `Sa.*` libraries) and any
bundled third-party library that didn't already carry its maintainer's signature (see
[THIRD-PARTY-NOTICES](legal/THIRD-PARTY-NOTICES.md)). Files that were already signed, such as
Microsoft's .NET runtime, keep their original signature.

## How a signed release is made

1. A version tag (`vX.Y.Z`) is pushed to this repository.
2. The [Release workflow](.github/workflows/release.yml) starts on a GitHub-hosted Windows runner
   and waits until the maintainer approves it in GitHub (the protected `release` environment).
3. It builds the installer from that tag. Nothing built on a personal computer is signed for
   release.
4. It signs in to Azure with a short-lived GitHub token that Azure accepts only from this
   repository's `release` environment. No signing key or password is stored in GitHub or on any
   computer; the key never leaves Microsoft's hardware security modules.
5. Every file is signed with SHA-256 and timestamped, so the signature stays valid after the
   certificate's short lifetime ends.
6. The workflow checks the signature and attaches the installer and its SHA-256 hash to a draft
   release, which the maintainer reviews and publishes.

You can check a download yourself in PowerShell:

```powershell
Get-AuthenticodeSignature .\Cloakwing-2.0.1.msi | Format-List Status, SignerCertificate
Get-FileHash .\Cloakwing-2.0.1.msi -Algorithm SHA256
```

`Status` should be `Valid` and the signer should be Chazz Jeremie. The hash should match the one
listed on the release. If either doesn't match, don't install it, and report it (see below).

## Team roles

| Role | Who | What they do |
|---|---|---|
| Committers and reviewers | [ChazzDante](https://github.com/ChazzDante) | Write and merge changes; review every pull request from outside contributors before it is merged. |
| Approvers | [ChazzDante](https://github.com/ChazzDante) | Approve each release run and publish the release. |

All team members use multi-factor authentication on GitHub and on Microsoft Azure. Outside contributions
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
