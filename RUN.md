# Build, test and run

Needs the .NET SDK 11 on Windows. The tests also need Python 3 with `openpyxl` and `python-docx`.
All commands run from the repository root.

## Build

```
dotnet build Cloakwing.slnx -c Release
```

## Test

```
bash tests/run-all.sh
```

That runs, in order: the rule-pack lock check, the self-test, the core conformance test on .NET
Framework 4.8 and .NET 11, the accuracy test on the INBA109203 files, the hold-out leak tests, the
sidebar's rules-only fallback (64-bit and 32-bit), and the host over its named pipe. Each part can be run on its own; see the script.

To look at the app without clicking through it, `bash tests/ui-snapshots.sh` renders the window to
PNG files in `tests/accuracy/out/ui` (sandboxed: scratch registry key and data folder).

## Run

| What | Command |
|---|---|
| Desktop app (starts the host itself) | `dotnet run --project src/Sa.App -c Release` |
| Host only | `src\Sa.Host\bin\Release\net11.0-windows\Sa.Host.exe` |
| Command line | `src\Sa.Cli\bin\Release\net11.0\cloakwing-cli.exe` |
| MCP server (stdio, needs the host) | `src\Sa.Mcp\bin\Release\net11.0\cloakwing-mcp.exe` |
| Word/Excel sidebar | build, then `scripts\register-office-addin.ps1` (current user, no admin) |

Command line:

```
cloakwing mask <file> [-o out] [--paste] [--style token|realistic] [--no-ml]
cloakwing scan <file> [--paste] [--values] [--no-ml]
cloakwing text <file>
cloakwing policy show|lock [rules-dir]
cloakwing audit verify [audit.jsonl]
```

`--paste` treats the file's content as text pasted into the app. `--no-ml` runs rules only.

## Installer

```
powershell -ExecutionPolicy Bypass -File scripts\build-installer.ps1
```

writes `installer\out\Cloakwing-2.0.0.msi` (per-user, no administrator rights, not signed).

| What | Command |
|---|---|
| Install silently | `msiexec /i installer\out\Cloakwing-2.0.0.msi /qn` |
| Remove, keep the vault and audit log | `msiexec /x installer\out\Cloakwing-2.0.0.msi /qn`, or Settings > Apps |
| Remove and delete the data too | add `DELETEDATA=1` |
| See what is set up for this user | `powershell -ExecutionPolicy Bypass -File scripts\show-install.ps1` |

`msiexec /x <file>` only works with the same file that was installed; after a rebuild use
Settings > Apps > Cloakwing > Uninstall, or install the rebuilt file first (it replaces
the installed one). Trial installs for testing: `INSTALLDIR=<folder> SASANDBOX=<key under HKCU>`
send the files and every registry write of the set-up step somewhere harmless.

## Where things are kept

- Host data (vault, audit log, learned decisions): `%LOCALAPPDATA%\Cloakwing`. Set
  `SA_DATA_DIR` to use another folder (the tests do).
- The host listens on the named pipe `Cloakwing-<your SID>` only. There is no network port.
- `SA_INSTANCE` (letters and digits) runs a separate host with its own pipe and lock; the tests use
  it so an installed copy is never used or stopped.
- Test switches: `SA_REGISTRY_SANDBOX` (a key under HKCU that takes all registry writes) and
  `SA_FAKE_OFFICE` (`Word,Excel` or `none`) make the app's Office and Explorer integration safe to try.
- Rule packs: `rules\*.yaml`, each with a `.sha256` lock. After editing a pack on purpose, run
  `cloakwing policy lock rules`; an edited pack without a new lock is refused at start-up.

## Projects

| Project | Target | Holds |
|---|---|---|
| `src/Sa.Core` | netstandard2.0 | rules, resolver, table logic, placeholders, engine; no native code |
| `src/Sa.Ipc` | netstandard2.0 | pipe name and pipe client |
| `src/Sa.Documents` | netstandard2.0 + net11.0 | Word and Excel reading and write-back |
| `src/Sa.Ml` | net11.0 | name model (ONNX) |
| `src/Sa.Vault` | net11.0-windows | encrypted vault |
| `src/Sa.Audit` | net11.0 | audit log on disk |
| `src/Sa.Ocr`, `src/Sa.Pdf` | net11.0 | parked: Tesseract wrapper and PDF text extraction only; not referenced by the host (see `IFileRedactor`) |
| `src/Sa.Host` | net11.0-windows | background host, pipe server |
| `src/Sa.App` | net11.0-windows | desktop app (WPF) |
| `src/Sa.OfficeAddin` | net48 | Word/Excel COM sidebar |
| `src/Sa.Cli`, `src/Sa.Mcp` | net11.0 | `sa` command line; MCP server |
| `tests/Sa.SelfTest`, `tests/Sa.Conformance`, `tests/Sa.Addin.FallbackTest`, `tests/Sa.App.IntegrationTest`, `tests/accuracy` | | tests |

The build spec names net8.0; this machine has the .NET 11 SDK only, so the non-core projects
target net11.0. The target is set in one place: `src/Directory.Build.props`.
