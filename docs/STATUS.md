# Project status and next steps

Last updated 2026-11-16. One page: what exists, what was just added, what is still open.

## v1.0 work started 2026-11-16 (this folder)

This folder is a copy of the previous version, which stays untouched in `Documents\Cloakwing`.
It follows `cloakwing-dotnet-build-spec.md`. The spec assumes the old version was Python; it
was already C#, so "port the engine" became "fix and restructure the engine".

### Done and tested

| Change | Where | How it was checked |
|---|---|---|
| Tables are read column by column: header row found under banner lines, identifier columns masked whole and named after the header, clinical columns kept, label/value sheets read row by row, nothing crosses a cell | `Detection/TableAnalyzer.cs` | `tests/accuracy/run.sh` |
| Pasted CSV / tab-separated text is recognised as a table (same logic as .xlsx and .csv files) | `ReviewDocument.FromText`, `SniffDelimiter` | `run.sh` (paste), `pipe_test.py` |
| Model hits cleaned: labels, clinical terms, single letters and ALL-CAPS banners dropped | `Detection/DetectionCleaner.cs` | `run.sh` |
| Found once, masked everywhere: a masked value, and a person's surname, are masked wherever they recur, including free-text cells | `DetectionCleaner.Propagate` | `run-stress.sh` |
| Word: headers, footers, footnotes, comments, hyperlinks, content controls, text boxes, tracked insertions and deletions, field codes, tabs and line breaks are read and masked; authors, document properties, mailto targets and the thumbnail are cleared | `Document/DocxTextEditor.cs` | `run-stress.sh` (searches every XML part) |
| Excel: cell comments masked; unused shared strings blanked on save; authors and properties cleared | `Document/XlsxTextEditor.cs` | `run-stress.sh`; the shared-string clean-up has no test file yet |
| Overlapping hits no longer unmask text (the lower-priority remainder is kept) | `Detection/Resolver.cs` | self-test, `run.sh` |
| Rule fixes: patterns no longer run across lines or cells; names with initials and hyphens; more street types, suite/floor; name written before a phone or e-mail; `DEV-2026-0142` matched whole | `rules/*.yaml` | `run.sh`, `run-stress.sh` |
| Complete, repeatable analysis for `mask_file` and the command line (no time limit on the name check); text files keep their encoding on that path | `MaskingEngine.AnalyzeFull`, `MaskFileBytes` | two runs give identical output |
| Host is pipe-only: no HTTP listener, no token on stdout; pipe `Cloakwing-<user SID>`, message size capped (spec D4) | `Cloakwing.Service/Program.cs`, `Client/PipeNames.cs` | `pipe_test.py`; nothing listens on 47100 |
| Rule packs are hash-locked: an edited pack is refused; fingerprint recorded in the policy | `Model/RulePackLoader.cs`, `rules/*.sha256` | `cloakwing policy show` after editing a pack |
| Command line `sa` (`scan`, `mask`, `policy show`, `policy lock`) | `src/Sa.Cli` | used by all tests |

Results on the synthetic INBA109203 files (`shared/corpus/inba109203`), default settings:

| File | Identifiers that must be masked | Leaked | Content that must stay | Changed |
|---|---|---|---|---|
| Data transfer .xlsx (7 sheets) | 889 | 0 | 11,497 | 0 |
| Analysis plan .docx | 57 | 0 | 52 | 0 |
| Demographics CSV, pasted | 624 | 0 | 460 | 0 |

Before the changes the same files gave: xlsx 501 kept values wrongly masked (the header row and
whole rows), pasted CSV 62 wrongly masked and 1 name leaked, docx 2 leaks and 7 labels masked.
The hold-out set (`run-stress.sh`) has no leaks. Self-test: 67 of 67.

### Project split (2026-11-16)

The code is now laid out as the build spec asks (`RUN.md` lists the projects):

- **`Sa.Core` is netstandard2.0 and pure managed.** It holds the rules, resolver, table logic,
  placeholders and the engine. It knows Word/Excel and the name model only through interfaces
  (`ReviewDocument.RegisterFormat`, `INameDetector`), so it loads on .NET Framework 4.8.
- **Conformance test.** `tests/Sa.Conformance` runs the core, rules only, over six text files and
  compares 3,597 lines of detections and placeholders with `shared/corpus/golden/rules-only.txt`.
  It passes with identical output on .NET Framework 4.8 and .NET 11.
- **Audit log on disk.** The host writes `audit.jsonl`, append-only and hash-chained;
  `cloakwing audit verify` recomputes the chain and names the first line that was changed.
- Host renamed `Sa.Host.exe`, MCP server `cloakwing-mcp.exe`. The app exe and the add-in DLL keep their
  names so shortcuts and the add-in registration still resolve.
- One command runs every check: `bash tests/run-all.sh`.

### Pipe methods, sidebar fallback, card numbers (2026-11-16)

- **Spec pipe methods** (`Sa.Core/Service/JsonRpcDispatcher.Spec.cs`): `host.ping`, `scan.units`,
  `scan.file`, `session.start`, `session.end`, `mask.file`, `mask.text`, `rehydrate.text`,
  `redact.file`, `audit.verify`, `policy.get`, `vault.sessions`, `licence.get`. The older names
  (`review_open`, `mask_file`, ...) still work; the app and the sidebar use those.
  - `session.start` copies the file twice (pristine and review) and records its SHA-256;
    `mask.file` with a session masks the pristine copy and warns when the original has changed
    since; `session.end` overwrites and deletes the copies.
  - `scan.units` takes cells or lines the client read itself and answers with offsets per unit and
    a hash of each value, never the value.
  - `rehydrate.text` writes the restored text to a file and returns only the path. The MCP
    `rehydrate` tool now uses it.
- **Sidebar fallback (spec D7).** The request handler moved into `Sa.Core`, so the add-in runs the
  same code in-process when the host cannot be reached within about three seconds: rule packs and
  dictionaries only, no name model, one-way masking that cannot be restored. A yellow note in the
  pane says so. `Sa.Documents` also builds for netstandard2.0 for this. The add-in now lives in
  its own `Addin` folder next to the app. Tested by loading the built add-in from another process
  the way Office does (by path, no config file), 64-bit and 32-bit.
- **Card numbers** are replaced with `[CARD_REDACTED]`, never written to the vault, and cannot be
  restored.
- **OCR and PDF redaction are left out on purpose.** `host.ping` reports `pdfRedaction` and `ocr`
  as false and `redact.file` answers "not included in this build". To add them later: implement
  `IFileRedactor` (in `Sa.Core/Service`) inside `Sa.Pdf` / `Sa.Ocr` and pass it to the host as
  `ServiceInfo.Redactor`; to review a new file type, call `ReviewDocument.RegisterFormat`. The two
  projects stay in the solution (text extraction and Tesseract wrapper only) but the host, the
  app and the add-in do not reference them.

### First-run bar and File Explorer entries (2026-11-16)

- **Bar at the top of the app window** (spec D6). Shown when Word or Excel is installed and the
  sidebar is not on: "Add Cloakwing to Word and Excel? [Enable] [Not now]". Enable
  registers this copy's add-in for the current user, sets it to load at start-up, clears Office's
  "disabled" entry for it (ours only), then says to restart Word and Excel; "Apply now" asks them
  to close (they still offer to save). "Not now" is remembered.
- **Health check.** If Office switched the sidebar off (slow start or crash) the bar comes back
  with "Re-enable", even after "Not now". If Office is loading the sidebar from another copy of
  Cloakwing it offers "Use this version".
- **Policy & audit page** shows the state per app and has "Turn the sidebar on / off".
- **File Explorer** (HKCU only): right-click "Review with Cloakwing", an "Open with" entry
  that shows the product name, and "Send to > Cloakwing - masked copy" (writes the copy to
  Documents\Cloakwing\Masked without a review, and says so). Defaults for file types are
  not changed. The previous version's right-click entry is removed when these are added.
- **One window per user.** A second launch hands its file to the open window and exits.
- **CSV and TSV open in the app's review** again (Excel would reformat IDs and dates); only .docx
  and .xlsx go to Word and Excel.
- `scripts/register-office-addin.ps1` now registers the add-in switched off unless `-Enable` is
  passed, the way an installer should leave it.
- Tested with `tests/Sa.App.IntegrationTest` (32 checks in a scratch registry key, never the real
  Office keys) and by rendering the window to pictures with `bash tests/ui-snapshots.sh`
  (`--snapshot` is a new app switch for that). The pictures were looked at: the bar, the
  integration card and the CSV review grid render correctly.

### Installer (2026-11-16)

- **Per-user MSI, unsigned**: `installer\out\Cloakwing-1.0.0.msi`, about 130 MB, built by
  `scripts\build-installer.ps1`. Self-contained, so the target PC needs no .NET runtime. Installs
  to `%LOCALAPPDATA%\Programs\Cloakwing` without administrator rights and adds a Start
  menu shortcut. Silent: `msiexec /i <msi> /qn`.
- After copying the files the MSI runs the app once (`--install-integration`,
  `src/Sa.App/InstallIntegration.cs`) to set up, for the current user: the sidebar registered but
  switched off, the File Explorer entries and Send To shortcut, the host starting at sign-in, and
  `<install folder>\bin` on PATH (`sa`, `cloakwing-mcp`). An update keeps a sidebar the user had on.
- Uninstall reverses all of that. The vault, audit log and settings in
  `%LOCALAPPDATA%\Cloakwing` stay unless `DELETEDATA=1` is passed to `msiexec /x`.
- A rebuilt package of the same version replaces the installed one (no second copy).
- The host is now a windowless program (it starts at sign-in).
- **Checked:** the set-up and removal logic (44 checks in a scratch registry key); the staged
  build's host over the pipe; a silent trial install and uninstall into a test folder (exit code
  0 both ways, folder and shortcut gone afterwards); and the real install made on this PC on
  2026-11-16, read back with `scripts\show-install.ps1`: sidebar registered to the installed copy
  and off in Word and Excel, right-click command, host at sign-in, PATH, Send To and Start menu
  shortcut all present.
- **Not checked:** an upgrade over an older install, uninstalling the real install, and
  `DELETEDATA=1`. Nothing is signed, so Windows will warn about an unknown publisher.
- The host starts at sign-in with no setting in the app to turn that off yet (the spec asks for
  one). Remove the `CloakwingHost` value under
  `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` to stop it.
- Tests no longer share anything with an installed copy: they run their own host under
  `SA_INSTANCE=test` (separate pipe and lock) and stop only the host they started.
- A caution for anyone checking the registry from a sandboxed shell (the AI coding tool used here
  is one): such a shell can show a private, stale copy of keys it has written under before. Use
  `scripts\show-install.ps1`, which reads through Windows' own registry service.

### Fixed: app reopening itself in a loop (2026-11-16)

Opening a .docx from the app handed the file to Windows' default for .docx. On a PC with no
default set, Windows uses the app last picked in "Open with"; here that was Cloakwing, so
each launch handed the file to itself again and windows kept opening. The app now starts
WINWORD.EXE / EXCEL.EXE directly (`src/Sa.App/OfficeLauncher.cs`), refuses to use itself as
Word or Excel, and ignores a repeat request for the same file within 15 seconds. Covered by 9
checks in `tests/Sa.App.IntegrationTest`, and reproduced then confirmed fixed with the real file:
one app window, Word opened. The installed copy was updated in place.

Double-clicking a .docx still opens Cloakwing on that PC (it is Windows' choice, not
changed by the app). To make Word the default: right-click a .docx > Open with > Choose another
app > Word > Always.

### Not done, or not checked

- **Nothing was clicked, and nothing was tried inside Word or Excel.** The app window was checked
  from rendered pictures only (first run, settings page, CSV review). The bar's buttons, "Apply
  now", the Explorer menu entries in real Explorer, Send To and the second-launch hand-over were
  not exercised by hand. The real Office registration on this PC was not changed: it still points
  at the previous version until "Use this version" is clicked in the new app.
- In the CSV review grid the column headings are taken from row 1, so a banner line above the
  real header row shows up as the heading of column A. Masking itself uses the right header row.
- Rules-only mode (no model, the spec's fallback): tables are still 100%, but a name in running
  text with no title and no phone or e-mail after it is missed ("the nurse Katarzyna Wojcik").
- Dates are masked as tokens; date shifting per project is still the old per-account behaviour.
- Sheet names, defined names, pivot caches, data validation and chart text in .xlsx are not read.
- The Office.js web add-in (`addin/`) was removed; the COM sidebar replaces it.
  `scripts/smoke-test.ps1` was rewritten for the pipe but has not been run; `tests/run-all.sh` has.
- Non-core projects target net11.0, not the spec's net8.0 (only the .NET 11 SDK is installed).
- The sidebar fallback was not tried inside Word or Excel themselves, and the add-in was not
  re-registered from its new `Addin` folder (`scripts/register-office-addin.ps1` now points there).
- `session.selection` (mask/keep rules held by the host) is not implemented; selection still
  lives in the app. There are no shared request/response types in `Sa.Ipc` yet.
- `licence.get` answers "not part of this build"; nothing is restricted by tier.
- Blocked on tools that are not installed here: the WebView2 / TypeScript UI needs Node.js; a
  VSTO add-in needs the Visual Studio Office build tools; a Store-ready MSI needs a signing
  certificate.
- Spec items not started: selection rules and `[TYPE_N]` planning as a pure `Detect/Plan/Apply` API,
  vault changes (AES-GCM, projects, retention), hotkeys and tray icon, a setting for the host's sign-in start, WebView2 UI, VSTO add-in, signing, licensing. OCR/PDF is
  parked (see above).
- The spec's conformance tests compare against a Python reference that does not exist. The golden
  file was generated from this C# engine, so it guards against change, not against being wrong;
  the accuracy scripts are the check on correctness.

## Earlier status (2026-11-15, previous version)

## What exists and works

| Piece | Where | State |
|---|---|---|
| Engine (rules, BERT names, vault, audit) | `src/Cloakwing.Core` | Self-test: 67 of 67 pass |
| Local service (named pipe + 127.0.0.1 HTTP) | `src/Cloakwing.Service` | Works; API version 3 |
| MCP server (5 tools over stdio) | `src/Cloakwing.McpServer` | Works; `mask_file` not tested |
| Desktop app (review UI, bright/dark, Open/Save/Save as) | `src/Cloakwing.App` | Works; published to `out/app` |
| Office add-in (Word + Excel sidebar) | `src/Cloakwing.OfficeAddIn` | Registered on the dev PC; scan and masked copy tested in Word and Excel |
| Crane logo, app icon, MSIX tile images | `src/Cloakwing.App/Assets`, `packaging/Assets` | Done |

## Added on 2026-11-15

- **Office COM sidebar** for Word and Excel. Home tab > Cloakwing > Mask document opens a
  sidebar: Scan, tick what to mask, Create masked copy. The copy is written next to the original as
  `name.masked.docx/.xlsx` and opened; the original is never changed. Targets .NET Framework 4.8
  because Office loads COM add-ins through that runtime. Install with
  `scripts/register-office-addin.ps1` (current user only, no admin); remove with `-Unregister`.
- **Word grouping** (`Detection/DetectionGrouper.GroupRuns`). Detections that follow each other with
  only spaces or commas between them become one item, and titles/credentials are pulled in, so
  "Dr. Mark Spielberg MD PhD" is a single PERSON. Unrelated identifiers (an SSN next to a date) stay
  separate so the masked text still says what kind of value was there.
- **Excel grouping** (`DetectionGrouper.GroupArrays`). Per sheet it decides whether headers run
  across the first row or down the first column (never both), then masks every cell of a sensitive
  column/row as a whole, named after the header: a DOB column gives `[DOB_1]`, `[DOB_2]`, ...
  A column counts as sensitive when its header is a known sensitive word or half its cells have a
  detection.
- **Encoding-safe text files.** CSV/TXT are read like Notepad does (BOM, then UTF-8, then ANSI) and
  the masked copy is written back in the same encoding. Before, ANSI and UTF-16 files were garbled.
- **Files open in Word/Excel can be read** (shared read) so the sidebar and app work on an open file.
- **Font.** UI text now renders with smooth ClearType instead of pixel-snapped glyphs, using
  Segoe UI Variable. Not checked by eye yet.

CSV and text are unchanged: paste text or open the file in the app, then Copy masked text.

## Known problems

The seven problems found on 2026-11-15 are fixed or improved; see `CHANGES-known-problems.md` for
what changed and the measurements. What remains:

1. The MCP tools `mask_text` and `mask_file` still stop name detection after 12 seconds on very
   large inputs. The app and the Office sidebar check the whole file in the background.
2. Each background step redraws the page; noticeable on pages with thousands of highlights.
3. The deviation/CAPA rule matches `DEV-2026-0142` only as `DEV-2026`.

## Next steps, in suggested order

1. Try the sidebar by hand on real documents (tested so far only on the two sample files).
2. Try the sidebar on a large real document (retested only on the two small samples).
3. Notepad-style review view for CSV/text showing the whole file, and open the masked copy in
   `notepad.exe` rather than the default app (Excel for `.csv`). Decision recorded 2026-11-14.
4. File Explorer entries: "Open with" and right-click "Mask with Cloakwing" (HKCU, no admin).
   Set the exe's file description to "Cloakwing" so Open with shows the right name.
5. Sidebar polish: highlight detections in the document itself, per-window state, dark theme.
6. MSIX packaging and signing; the COM add-in under MSIX is the highest-risk item (`docs/06`).
7. PDF and image redaction, pptx/eml, signed rule packs (see `src/README.md`).

## Open items outside the code

- The spec doc "Cloakwing - Explorer Open with & Right-Click Integration" (Claude Docs) holds
  seven suggestions from the 2026-11-14 review, none accepted yet.
- `src/README.md` and `RUN.md` do not describe the desktop app or the add-in yet.
