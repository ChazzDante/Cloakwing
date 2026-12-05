# 7. Office Add-in & Explorer Integration within MSIX

The highest-risk packaging area is the Office COM add-in under MSIX. This doc designs both the
Office integration and the Explorer context menu, with explicit packaging guidance.

---

## 1. Office integration strategy

| Surface | Technology | Offline | Distribution | Notes |
|---------|-----------|---------|--------------|-------|
| Desktop Word/Excel/PowerPoint/Outlook | **COM add-in** (primary) | Yes | MSIX COM extension + per-user MSI fallback | Works fully offline; the only true in-app ribbon + task pane. |
| Microsoft 365 web clients | **Office.js add-in** | Yes (calls local service via a loopback-permitted host) | AppSource | Web clients can't host COM; loopback via the browser extension or a localhost bridge. |

### 1.1 COM add-in architecture

```
Word/Excel/PPT/Outlook
   └── Cloakwing.AddIn.dll  (IDTExtensibility2, .NET 8, netstandard2.0-compatible COM)
         │  talk to local service via named pipe
         ▼
   Cloakwing.Service (engine + vault)
```

- **Ribbon tab "Cloakwing"**: `Scan`, `Review`, `Mask`, `Export Masked Copy`, `Rehydrate`.
- **Task pane**: hosts the review UI (WPF/WebView2) so users see the side-by-side detection review.
- **Run-splitting**: the add-in reads runs via the Word object model, reconstructs logical text
  across runs, sends spans to the service, and writes placeholders back **into the original runs**
  (inserting placeholder text run-by-run) so formatting survives. Same pattern for Excel (cells) and
  PowerPoint (shapes).
- **Embedded images / scans**: extracted, sent to the service for OCR redaction, re-inserted as the
  redacted flat image.
- **Outlook**: mask the body (HTML-aware span replacement) and redact attachments (PDFs/images)
  before forwarding or pasting into an LLM.

### 1.2 MSIX packaging of the COM add-in

MSIX supports COM registration via the manifest (`com:Extension`, `com:ComServer`,
`com:ExeServer`/`com:InProcessServer`, `com:Class`, `com:ProgId`). The add-in's CLSID/ProgID must be
declared there.

**Known risks (flag per spec):**

1. Office historically reads add-in registration from per-user `HKCU\Software\Microsoft\Office\...`
   and `HKCU\Software\Classes`. MSIX virtualizes the registry, so the add-in's ProgID must be
   declared in the manifest **and** the Office `LoadBehavior` key written on first run (a small
   registration step the add-in performs, or a `Package Support Framework` shim).
2. **The Store may require justification** for a COM add-in that injects into Office. Validate with a
   Partner Center consult in MVP. If blocked, ship the COM add-in via the **MSI** for desktop Office
   and the **Office.js add-in** via AppSource for web clients.
3. `runFullTrust` is required (COM in-proc server + named-pipe client). Declared + justified.

### 1.3 Office.js fallback

- Manifest (AppSource), task pane + ribbon via `Office.AddinCommands`.
- Because web clients run in a browser, the add-in talks to the local service through the **browser
  extension's native-messaging bridge** (or a loopback `https://127.0.0.1` with CORS) — the same
  pattern as the browser extension. Web-client loopback permissions are a per-tenant config step.

---

## 2. File Explorer context menu

| Feature | Mechanism | Packaging |
|---------|-----------|-----------|
| Right-click → "Create masked copy" / "Create redacted copy" | Modern context menu (`IExplorerCommand` / `desktop7:Extension` in MSIX, or classic shell extension) | MSIX `desktop:Extension` + `desktop7:Extension` |
| Batch masking of folders | Same command, enumerating the folder | Runs in the service; progress via toast/notification |

**MSIX notes:**

- Modern context-menu extensions are supported in MSIX via `desktop7:Extension Category="windows.contextMenuHandler"`.
- The extension is a thin shim that shells out to `cloakwing-cli.exe mask <path>` (app-execution alias) so the
  heavy work stays in the service.
- **Windows 11 modern menu** requires the `Identity`/sparse-package registration that MSIX provides;
  the classic (IExplorerCommand) path is also available for Windows 10.

---

## 3. Share target / Send To

- **Share target** is declared in the MSIX manifest (`uap:ShareTarget`). "Share → Cloakwing"
  produces a masked/redacted copy in the app's output folder.
- **Send To**: a shortcut in `shell:sendto` pointing at the app-execution alias `cloakwing mask %1`.

---

## 4. App-execution aliases (thin clients)

Declared in the MSIX manifest as `AppExecutionAlias`:

| Alias | Executable | Purpose |
|-------|-----------|---------|
| `cloakwing` | `cloakwing-cli.exe` | CLI + PowerShell module backend |
| `cloakwing-mcp` | `Cloakwing.Mcp.exe` | MCP server (clients launch by name) |
| `sa-native` | `Cloakwing.NativeMsg.exe` | Browser-extension native-messaging host |

---

## 5. Native-messaging host registration (browser extension)

The browser extension talks to the local engine via **native messaging only** (no network). MSIX
virtualizes the registry where the native-messaging host manifest (`HKCU\...\NativeMessagingHosts`)
is registered. **On first run**, the app writes the manifest key to the real registry (via the
`runFullTrust` app), pointing at the app-execution alias. Document this as a first-run step in the
extension install flow. Flag: this is a known MSIX friction point; verify during MVP.

---

## 6. Packaging topology summary

```
Cloakwing.msix
 ├── Cloakwing.exe           (WPF shell)
 ├── Cloakwing.Service.exe   (engine; on-demand)
 ├── Cloakwing.AddIn.dll     (COM add-in; com:Extension)
 ├── Cloakwing.Mcp.exe       (alias cloakwing-mcp)
 ├── cloakwing-cli.exe                          (alias cloakwing)
 ├── Cloakwing.NativeMsg.exe (alias sa-native)
 ├── models/bert-ner/bert-ner-int8.onnx
 ├── tessdata/eng.traineddata
 └── rules/*.yaml  (bundled, signed)

Cloakwing.LangPack.zh.msix (optional package: tessdata_best zho + BERT variant if any)
Cloakwing.msi  (enterprise; per-machine, same binaries)
```
