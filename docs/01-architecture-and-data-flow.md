# 1–2. Architecture & Data Flow

This covers deliverable 1 (component breakdown) and deliverable 2 (data flow, with proof that no
unmasked data leaves the device).

---

## 1. Design principles (recap)

1. **One core engine, many thin clients.** Detection, masking, vault, rehydration, and audit all
   live in a single local service. Integrations are thin adapters.
2. **Deterministic core, ML safety net.** The rules engine is the validated, deterministic,
   auditable core. BERT NER is a recall-maximizing safety net whose *model-only* hits are flagged
   for review. OCR text feeds both layers like any other text.
3. **Nothing unmasked crosses the boundary.** The only outbound path is a user-invoked integration,
   and only masked/redacted output passes through it.
4. **Audit everything.** Append-only, hash-chained log.

---

## 2. Component breakdown

```
┌─────────────────────────────────────────────────────────────────────────────┐
│                              INTEGRATIONS (thin clients)                     │
│                                                                              │
│  MCP server │ Local LLM proxy │ Browser ext │ Clipboard guard │ Office add-in│
│  (exec)     │ (127.0.0.1:port)│ (native msg)│ (global hotkey) │ (COM + JS)   │
│  CLI / PS   │ Explorer ctx menu│ Share target │ Copilot connector │           │
└──────────────┬───────────────────────────────────────────────────────────────┘
               │  Named pipe  \  HTTP 127.0.0.1 + per-session token
┌──────────────▼───────────────────────────────────────────────────────────────┐
│                        CLOAKWING LOCAL SERVICE                        │
│                                                                               │
│  ┌─────────────┐   ┌──────────────┐   ┌──────────────┐   ┌────────────────┐  │
│  │  Transport  │──▶│  Auth / RBAC │──▶│   API layer  │──▶│  Orchestrator  │  │
│  └─────────────┘   └──────────────┘   └──────────────┘   └───────┬────────┘  │
│                                                                   │           │
│   ┌─────────────────────────── Detection pipeline ─────────────────▼────────┐ │
│   │                                                                         │ │
│   │  document_parser ──▶ ocr_layer ──▶ rules_engine ──▶ bert_lite ──▶ resolver│ │
│   │   (formats)          (Tesseract)   (deterministic)  (ML safety) (merge)  │ │
│   └─────────────────────────────────────────────────────────────────────────┘ │
│                                    │                                          │
│   ┌───────────────────────────────▼─────────────────────────────────────────┐ │
│   │  MASKING / REDACTION            VAULT (SQLCipher+DPAPI)   AUDIT (hash-ch)│ │
│   │  pseudonymizer · image blackout │ sessions · mappings     append-only    │ │
│   │  true PDF redaction             │ policies · expiries      tamper-evident │ │
│   └─────────────────────────────────────────────────────────────────────────┘ │
└───────────────────────────────────────────────────────────────────────────────┘
```

### 2.1 `document_parser`

Extracts text while preserving structure + formatting, and maps replacements back. Responsibilities:

- **Word `.docx`**: reconstruct logical text across runs (run-splitting), detect, then write
  placeholders back into the *original runs* so formatting survives. Traverse headers, footers,
  comments, tracked changes, footnotes/endnotes, text boxes, and `docProps` (author, last-modified-by,
  custom properties are stripped or masked).
- **Excel `.xlsx`**: sheet names, cell values, cell comments, hidden sheets, defined names.
- **PowerPoint `.pptx`**: slides, speaker notes, comments, text boxes, and embedded images.
- **PDF**: classify each page as text-layer / image-only / mixed. Text pages → text extraction with
  glyph bboxes. Image/mixed pages → `ocr_layer`. Preserve a per-page, per-span mapping for redaction.
- **Email `.eml`/`.msg`**: headers (subject, from/to/cc are themselves PII), body, and attachments
  (attachments are recursively parsed; PDFs/images redacted).
- **Images** (`png/jpg/tiff/bmp`): routed to `ocr_layer`; EXIF/XMP/IPTC/GPS stripped from output.
- **Embedded images** inside docx/xlsx/pptx/eml are extracted, OCR'd, and replaced with redacted
  versions in the output.
- **Plain text**: `txt`, `csv`, `md`, clipboard text.

Key invariant: every extraction produces a **span table** `(offset, length, run/box reference)`
so detections can be written back losslessly for text formats, or mapped to pixels for redaction.

### 2.2 `ocr_layer`

Tesseract 5 LSTM (OEM 1). Produces text + word/char bounding boxes + confidence. Feeds rules and
BERT NER. Detailed in [`docs/03`](03-ocr-and-redaction-pipeline.md).

### 2.3 `rules_engine`

Deterministic detectors (regex + checksum validators, HIPAA Safe Harbor 18, GxP identifiers,
editable dictionaries, context keywords, OCR-tolerant matching). The **validated core**. Detailed in
[`docs/02`](02-rule-pack-schema.md).

### 2.4 `bert_lite_model`

ONNX Runtime (CPU, INT8), token-classification NER for names/orgs/locations/facilities. Model-only
hits are `needs_review`. Detailed in [`docs/04`](04-bert-lite-model.md).

### 2.5 `resolver`

Merges overlapping spans across layers, picks the entity type, assigns confidence, applies
allow-lists (public drug names, regulator names) to cut false positives, and ranks items for review
using OCR confidence × detection confidence.

### 2.6 Masking / redaction

- **Pseudonymization** (text): consistent, format-preserving surrogates ([`docs/02`](02-rule-pack-schema.md) §pseudonymization rules and `Pseudonymizer`).
- **Image blackout**: opaque boxes burned into pixels; destructive, non-rehydratable; optional
  `[PERSON_A]` label drawn beside/inside the box.
- **True PDF redaction**: remove underlying text/glyph/image pixels, regenerate/remove OCR text
  layer, strip metadata/XMP/bookmarks/annotations/form fields/attachments/JS, then **post-redaction
  verify** by re-extracting + re-OCR; fail export if any redacted value leaks.

### 2.7 Vault

SQLCipher-encrypted SQLite, DPAPI-protected key, per-user + per-project. Stores sessions, mappings,
detections, policies, expiries. Rehydration queries it. Fuzzy rehydration handled in the API layer.

### 2.8 Audit log

Append-only, hash-chained (each entry embeds the SHA-256 of the previous). Records everything the
compliance section requires. Exportable, and exports are themselves masked.

---

## 3. Data-flow diagram

### 3.1 End-to-end flow (mask → LLM → rehydrate)

```
USER                      DEVICE (local, offline)                          LLM (external)
 │                                                                              │
 │ 1. select text/file/folder                                                  │
 ├──────────▶ document_parser ── span table ──┐                               │
 │              │ (images/PDF→ocr_layer)       │                               │
 │              ▼                             ▼                               │
 │          ocr_layer ── text+bbox+conf ──▶ rules_engine ──▶ bert_lite          │
 │                                            │            │                   │
 │                                            ▼            ▼                   │
 │                                          resolver (merge/allow-list/rank)   │
 │                                            │                                │
 │                                            ▼                                │
 │  2. review UI ◀── detections (source, conf)                                 │
 │  3. approve/reject (or auto-approve rule-only per policy)                   │
 │                                            │                                │
 │                                            ▼                                │
 │                     pseudonymize (text) / redact (image/PDF)                │
 │                          │                       │                          │
 │                          │                       │                          │
 │              mappings → VAULT (encrypted)       │                          │
 │                          │                       │                          │
 │  4. masked copy ────────┴───────────────────────┘                          │
 │                          │                                                  │
 │  5. user invokes integration ── masked payload only ────────────────────────▶│
 │                          │                                                  │
 │  6. LLM response ◀───────────────────────────────────────────────────────────│
 │                          │                                                  │
 │  7. rehydrate (placeholders→originals, local only)                           │
 │                          │                                                  │
 │  8. display to user (never sent back to model)                              │
 │                                                                              │
 │  every step ──▶ AUDIT LOG (hash-chained)                                    │
```

### 3.2 The "nothing unmasked leaves the device" proof

The boundary between "device" and "external world" has exactly **one** egress point: the integration
transport. Everything upstream of it operates on in-memory or vault-stored data, all local.

| Stage | Data state at that stage | Can it leave the device? |
|-------|--------------------------|---------------------------|
| Parse / OCR / detect | Original text + bboxes, in memory | No network API anywhere in these layers. |
| Review | Original text in UI | No. UI is local. |
| Pseudonymize / redact | Original + mapping (mapping → vault) | Mapping never leaves vault. |
| Masked copy on disk | Masked/redacted only | Only if the user deliberately copies/shares it. |
| Integration transport | **Masked payload** | Yes — the *only* sanctioned outbound path. |
| LLM response | Masked placeholders | Already outside (it's the LLM's output). |
| Rehydrate | Original restored from vault | **No.** Rehydrated text is displayed locally and is *never* returned to the model context (MCP `rehydrate` returns to the *client* for local display; the proxy strips it from the outbound request stream). |

**Invariant enforced in code:** the local service exposes `rehydrate` as a separate, audited call
whose result is tagged `local_only`; the proxy and MCP layers are written so rehydrated output cannot
be re-injected into an outbound request. See [`docs/05`](05-local-service-api-and-mcp.md) §security note.

---

## 4. Process / packaging topology

```
Cloakwing.exe            WPF shell (review UI, policy editor, settings)
 └── Cloakwing.Service   local service (the engine) — spawned on demand or run as session service
      ├── named pipe:  \\.\pipe\Cloakwing.{sid}
      └── HTTP:        127.0.0.1:{ephemeral port}  (token in Authorization header)
Cloakwing.Mcp.exe        MCP server (thin client) — app-execution alias "cloakwing-mcp"
cloakwing-cli.exe                          CLI (app-execution alias "cloakwing")
Cloakwing.AddIn.dll      Office COM add-in (thin client)
Cloakwing.NativeMsg.exe  browser-extension native-messaging host (thin client)
```

All of the above live in one MSIX package (plus optional language/model packages). The MSI mirrors
the same set for enterprise per-machine install.

---

## 5. Key architectural decisions & trade-offs

| Decision | Choice | Alternative considered | Why |
|----------|--------|------------------------|-----|
| UI | WPF (.NET 8) | WinUI 3 | Mature COM/Shell interop for Office add-in + Explorer extension + MSIX. |
| Service boundary | Local service + thin clients | In-proc library everywhere | Single vault/audit owner; avoids N processes holding vault keys; supports MCP/proxy/clipboard uniformly. |
| Transport | Named pipe (primary) + 127.0.0.1 HTTP (proxy/other) | HTTP only | Pipes avoid port collisions for same-user clients; HTTP needed for OpenAI/Anthropic-compatible proxy. |
| Detection core | Deterministic rules | ML-first | Auditable, testable, deterministic; ML as recall safety net. |
| PDF redaction | Commercial lib (primary) / custom parser (OSS fallback) | AGPL libs | No AGPL; true destructive redaction required. |
| Vault | SQLCipher + DPAPI key | DPAPI blob store | Relational queries for mappings/sessions/audit. |
| Models | Bundled in package / optional packages | First-run download | Offline-first after install. |
| Determinism | Locked config fingerprint (hash-locked models + rule packs) | Version strings only | Byte-level reproducibility for validation. |
