# 10. Validation Strategy & Threat Model (STRIDE)

Covers the validation package for GxP/HIPAA use and a STRIDE threat model of the system.

---

## 1. Validation strategy

### 1.1 Frameworks mapped to artifacts

| Framework | What it demands | Where satisfied |
|-----------|-----------------|-----------------|
| HIPAA Safe Harbor | 18-identifier removal baseline | `rules/phipii.yaml` + rules engine + post-redaction verify. |
| 21 CFR Part 11 | Electronic records/signatures integrity, audit trail — **only when deployed in a validated GxP context** | Optional "regulated mode" hash-chained audit log (off by default); Windows-auth sign-off on approvals. |
| EU Annex 11 | Computerized system validation, audit trail, access control | IQ/OQ/PQ scripts, RBAC, controlled policies. |
| GAMP 5 (Cat 4/5) | Configured/custom software validated per risk | URS→FRS→risk→test→traceability. |
| ALCOA+ | Attributable, Legible, Contemporaneous, Original, Accurate (+complete/consistent/enduring/available) | Audit trail captures who/when/what + hashes; detections recorded at time of masking. |
| GDPR | Pseudonymization as a safeguard | Vault-scoped pseudonymization, key separation, retention/expiry. |

### 1.2 Validation package artifacts

1. **URS** (User Requirements Spec) — the 11 deliverables' requirements, traceable.
2. **FRS** (Functional Requirements Spec) — component-level behavior (parser, OCR, rules, resolver,
   masking, vault, audit).
3. **Risk assessment** — FMEA-style per component (detection miss, redaction leak, vault compromise).
4. **IQ** (Installation Qualification) — clean install from MSIX/MSI, no network, model/rule hashes
   present, WACK pass, silent install.
5. **OQ** (Operational Qualification) — per-feature tests: each detector, each format, OCR modes,
   redaction verify, rehydration, audit events.
6. **PQ** (Performance Qualification) — corpus recall/precision, OCR benchmarks on low-end hardware.
7. **Traceability matrix** — URS → FRS → test → result.

### 1.3 Labeled test corpora

| Corpus | Contents | Purpose |
|--------|----------|---------|
| `native_text` | Synthetic clinical notes, lab reports, SOPs, contracts (templated, no real PHI) | Detector recall/precision per entity type. |
| `ocr_clean` | Rendered scans of the above at 300 DPI | OCR-path accuracy. |
| `ocr_low_quality` | Blurred, skewed, low-DPI, JPEG-artifacted scans | OCR-tolerance validation. |
| `ocr_photo` | Photographs of printed documents (perspective, lighting) | Real-world OCR degradation. |
| `embedded_images` | docx/xlsx/pptx/eml with embedded scans | Embedded-image redaction path. |
| `redaction_leak` | Docs with known planted values in text layer + OCR layer + metadata | Prove nothing leaks (below). |

### 1.4 Metrics & thresholds (per entity type)

- **Recall ≥ 0.98** on native text (the spec prioritizes recall).
- **Precision** reported per type; over-masking acceptable, under-masking not.
- **OCR-path recall ≥ 0.95** on clean scans, ≥ 0.85 on low-quality, with the gap flagged for review
  (not silently missed).
- **Redaction-leak rate = 0** across the leak corpus (fail-closed export).

### 1.5 Redaction-leak tests

For each planted value, after export assert:

1. `pdf_extract_text(output)` does **not** contain the value or its OCR-tolerant variants.
2. `ocr(render(output, 300dpi))` does **not** contain the value.
3. No metadata/XMP/annotation/JS/attachment objects carry the value.
4. Image outputs contain no recoverable text in the redacted region (re-OCR the redacted image and
   assert the value is absent).

---

## 2. Threat model (STRIDE)

Assets: original documents/text (A1), vault mappings (A2), audit log integrity (A3), model/rule
integrity (A4), the masked payload in transit (A5).

| # | Threat (STRIDE) | Asset | Likelihood | Impact | Mitigation |
|---|-----------------|-------|-----------|--------|------------|
| S1 | **Spoofing** a client to the local service to read vault mappings | A2 | Med | High | Windows identity + per-session token; pipe ACL to the user SID; 127.0.0.1 bind; token revoked on restart. |
| S2 | **Spoofing** a model/rule pack via unsigned update | A4 | Low | High | Ed25519/RSA signature + pinned public key (GPO/Intune); hash-locked config fingerprint. |
| T1 | **Tampering** with the audit log | A3 | Low | Low | Default is a lightweight activity log (no tamper-evidence). Optional "regulated mode" uses append-only hash-chaining; export is signed. |
| T2 | **Tampering** with an exported masked file to embed originals | A5 | Low | High | Output is user-controlled post-export; the system never writes originals; audit records the output hash. |
| R1 | **Repudiation** of an approval/rejection | A3 | Low | High | Every approval logged with Windows identity + timestamp + hash (Part 11). |
| I1 | **Information disclosure** — vault key exposure | A2 | Low | Critical | DPAPI-scoped key; SQLCipher at rest; key never in a file/registry in plaintext; secure wipe on expiry. |
| I2 | **Information disclosure** — unmasked data leaves via an integration | A1 | Med | Critical | Single egress through the integration; proxy/MCP structurally prevent rehydrated text from being re-sent; "only masked payload leaves" invariant. |
| I3 | **Information disclosure** — OCR text layer leaks originals in a redacted PDF | A1 | Low | Critical | True redaction removes the text layer; hidden OCR layer dropped; post-redaction verify re-OCRs and fails closed. |
| I4 | **Information disclosure** — image EXIF/GPS metadata | A1 | Low | Med | Metadata stripped on ingest and on every output. |
| I5 | **Information disclosure** — side-channel via the localhost HTTP server (CSRF from a webpage) | A2 | Low | High | Bind 127.0.0.1, require `Authorization: Bearer` token, validate `Origin`, per-session token, no CORS. |
| D1 | **Denial of service** — huge file exhausts 8 GB RAM | A1 | Low | Med | Streaming/chunked processing; size caps; per-page OCR with bounded memory. |
| D2 | **Denial of service** — OCR/NER model makes the UI unresponsive | A1 | Med | Low | Service offloads work; progress + cancel; batch queuing. |
| E1 | **Elevation of privilege** — an admin-locked policy edited by a non-admin | A4 | Low | High | RBAC enforced in the service; admin policies locked via GPO/registry/Intune; signature check on policy change. |
| E2 | **Elevation of privilege** — `runFullTrust` app exploited to run arbitrary code | A1/A2 | Low | High | Defense-in-depth: no network capability, least-privilege, WACK + Store review, no scriptable surface exposed. |

### 2.1 Residual risks (honest)

- A **compromised OS** (keylogger, memory scraper) can defeat any local masking — out of scope, but
  noted.
- The **user** is the final trust boundary: they can screenshot/copy original text and paste it into
  an LLM manually. The product reduces risk, it cannot eliminate a determined user's own disclosure.
- **Quasi-identifiers** and **rare conditions** may re-identify even after all 18 identifiers are
  removed. This is a property of the data, not the tool.
