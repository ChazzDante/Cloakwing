# 9. Phased Roadmap

Three phases with explicit scope, exit criteria, and store/validation gates.

---

## MVP — "single-user, prove the engine"

**Goal:** deterministic rules + OCR redaction + core masking/rehydration, usable end-to-end by one
analyst.

| # | Scope | Details |
|---|-------|---------|
| 1 | Engine core | `document_parser` (docx/xlsx/pptx/txt/csv/md), `rules_engine`, `resolver`, `pseudonymizer`, vault (SQLCipher+DPAPI), hash-chained audit. |
| 2 | PDF + image OCR redaction | Tesseract LSTM, preprocessing, offset→bbox mapping, image blackout, true PDF redaction (commercial lib), post-redaction verify. |
| 3 | Review UI | WPF side-by-side review; approve/reject; auto-approve rule-only hits. |
| 4 | Local service | Named pipe + 127.0.0.1 HTTP; JSON-RPC API (§6). |
| 5 | Integrations (first wave) | **Clipboard guard** (global hotkeys), **MCP server** (Claude Desktop/Code, VS Code), **CLI** (`cloakwing mask/redact/rehydrate/scan`). |
| 6 | BERT NER v0 | MobileBERT fine-tune + ONNX int8 export; `needs_review` flagging only. |
| 7 | Validation scaffold | Synthetic corpus, per-entity recall/precision reports, redaction-leak tests. |

**Exit criteria:** masked/redacted output verified leak-free on the corpus; audit log complete; MCP +
clipboard + CLI working on a clean Windows 10/11 x64 box with 8 GB RAM, no GPU.

**Gates:** Office COM-add-in **MSIX feasibility spike** runs here (highest risk). PDF library
licensing decision locked. WACK passes.

---

## v1 — "multi-surface, Store release"

| # | Scope | Details |
|---|-------|---------|
| 1 | Office add-in | Word/Excel/PPT/Outlook COM add-in (ribbon + task pane); embedded-image OCR redaction; Outlook attachment redaction. Office.js fallback published to AppSource. |
| 2 | Browser extension | Edge/Chrome/Firefox; intercept paste/upload on chatgpt.com/claude.ai/gemini.google.com/copilot.microsoft.com + admin domains; rehydrate-on-demand; native-messaging host. |
| 3 | Local LLM proxy | OpenAI- and Anthropic-compatible endpoints; mask-out / rehydrate-in; image attachments OCR-redacted. |
| 4 | Explorer + Share | Context menu, batch folder masking, Share target, Send To. |
| 5 | Microsoft Store release | MSIX + MSI; privacy policy; `runFullTrust` justification; THIRD-PARTY-NOTICES. |
| 6 | BERT NER v1 | QAT (if needed), DirectML optional variant, allow-list hard negatives integrated. |
| 7 | Admin/policy | Signed editable rule packs, admin-locked policies (GPO/registry/Intune), role-based access (user/reviewer/admin). |

**Exit criteria:** all integrations work from an MSIX (Store) install; native-messaging + COM add-in
registration verified; Store listing live.

---

## v2 — "enterprise + broader coverage"

| # | Scope | Details |
|---|-------|---------|
| 1 | Copilot Studio | Masking as a Copilot Studio connector/MCP tool + a declarative agent. Document the "cannot intercept Copilot internal tenant access" limitation. |
| 2 | Extra OCR languages | Signed offline language packs (bundled tessdata_best). |
| 3 | Handwriting/signature/stamp/barcode | Region detection + policy (redact or flag); barcode/QR decode → treat payload as text. |
| 4 | Enterprise policy management | Central policy distribution via Intune/GPO; policy/rule pack version pinning; org dictionaries sync (offline). |
| 5 | Validation package | Full URS/FRS/risk assessment/IQ/OQ/traceability matrix; labeled corpora (clean scans, low-quality scans, photos); redaction-leak proof. |
| 6 | Hardening | DirectML/NPU path, multi-user scenarios, VDI/RDS, long-term vault retention/secure-wipe policies. |

**Exit criteria:** enterprise deployable (Intune silent), full validation package delivered, v2 model
+ OCR languages ship as optional packages.

---

## Dependency & risk ordering

1. **Lock the PDF redaction library** (licensing) — blocks the PDF redaction/verify path.
2. **MSIX + Office COM-add-in spike** — highest packaging risk; de-risks v1.
3. **BERT NER export pipeline** — de-risks the ML safety net and determinism story.
4. **Corpus + redaction-leak harness** — validation is a product, not an afterthought.
