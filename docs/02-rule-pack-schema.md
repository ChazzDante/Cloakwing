# 3. Rule Pack Schema (JSON/YAML)

Rule packs are the **deterministic, auditable, validated core** of detection. They are human-readable,
digitally signed, versioned, and importable by IT admins. The same schema drives native text and OCR
text (OCR text enables the extra `ocr_tolerant` matching knobs).

Two example packs ship with this repo: [`rules/phipii.yaml`](../rules/phipii.yaml) and
[`rules/gxp.yaml`](../rules/gxp.yaml).

---

## 1. Canonical schema (JSON Schema subset)

```jsonc
{
  "$schema": "https://cloakwing.local/schemas/rule-pack/v1.json",
  "pack_id": "com.example.hipaa-safebase",
  "pack_version": "1.4.0",
  "schema_version": 1,
  "name": "HIPAA Safe Harbor baseline",
  "description": "Baseline PHI detectors for the 18 identifiers.",
  "min_engine_version": "1.0.0",
  "locales": ["en-US"],

  "allowlists": {
    "public_terms": ["aspirin", "FDA", "CDC", "hospital"], // lowercased; applied by resolver
    "file": "allowlist.txt" // optional external list (bundled, not remote)
  },

  "dictionaries": [
    {
      "id": "sponsor_names",
      "name": "Sponsor / client names",
      "path": "dict/sponsors.txt", // bundled; one term per line, UTF-8
      "case_sensitive": false,
      "match": "word_boundary",   // "word_boundary" | "substring" | "exact"
      "entity_type": "SPONSOR",
      "category": "org_dictionary"
    }
  ],

  "detectors": [
    {
      "id": "ssn",
      "entity_type": "SSN",
      "category": "phi_safe_harbor",
      "source": "regex",
      "priority": 100,           // higher wins on overlap
      "confidence": 0.99,
      "description": "US Social Security Number",

      "regex": {
        "patterns": [
          "\\b(?!000|666|9\\d\\d)\\d{3}[- ]?(?!00)\\d{2}[- ]?(?!0000)\\d{4}\\b"
        ],
        "flags": ["ignorecase"],   // regex flags
        "validate_checksum": "ssn_area_group",  // optional validator id
        "validators": ["not_all_same_digit", "not_sequential"]
      },

      "context": {
        "require": ["ssn", "social security", "socsec"],  // any-of keyword proximity
        "window_before": 40,
        "window_after": 12,
        "boost": 0.0,               // added confidence if context present
        "mode": "boost_or_require"  // "boost_only" | "require" | "boost_or_require"
      },

      "ocr_tolerant": {
        "enabled": true,
        "confusions": { "0": "[OoQ]", "O": "[0]", "1": "[lI|]", "l": "[1I]", "I": "[1l]", "5": "[S]", "S": "[5]", "8": "[B]", "B": "[8]", "rn": "m" },
        "allow_broken_whitespace": true,
        "extra_patterns": []        // OCR-specific patterns (e.g., leading/trailing noise)
      },

      "policy": {
        "auto_approve": true,       // may be auto-approved (rule-only, high confidence)
        "mask_style": "token",      // "token" | "realistic" | "shift_date"
        "mask_format": "[SSN_{n}]"  // placeholder template (see pseudonymization)
      }
    }
  ],

  "context_rules": [
    {
      "id": "lot_number_context",
      "entity_type": "LOT_NUMBER",
      "keywords": ["lot#", "lot #", "batch", "batch no"],
      "window_after": 24,
      "case_sensitive": false,
      "pattern": "[A-Z0-9]{4,12}",   // candidate capture to apply to
      "confidence": 0.85
    }
  ],

  "entity_types": [
    { "type": "SSN", "label": "Social Security Number", "category": "PHI", "risk": "high" }
  ]
}
```

---

## 2. Field reference

### Top level

| Field | Type | Meaning |
|-------|------|---------|
| `schema_version` | int | Schema version (currently `1`). |
| `pack_id` | string | Reverse-DNS unique ID. |
| `pack_version` | semver | Locked by the config fingerprint. |
| `min_engine_version` | string | Minimum engine version required. |
| `locales` | string[] | Language/locale tags the pack targets. |

### `detectors[]`

| Field | Meaning |
|-------|---------|
| `id`, `entity_type`, `category`, `description` | Identity + classification. `category` groups into PHI / PII / GxP / confidential. |
| `source` | `regex`, `dictionary`, `context`, `checksum`, `composite`. |
| `priority` | Overlap resolution: higher wins. |
| `confidence` | Base confidence (0–1) assigned when matched. |
| `regex.patterns`, `regex.flags` | Patterns evaluated against the text. |
| `regex.validators` / `validate_checksum` | Post-match validators (see §4) that raise/lower confidence or reject. |
| `context` | Keyword-proximity rule that can require or boost. |
| `ocr_tolerant` | Enables OCR confusion/whitespace tolerance on OCR-sourced text only. |
| `policy.auto_approve` | Whether a high-confidence rule-only hit may bypass manual review under policy. |
| `policy.mask_style`, `policy.mask_format` | Placeholder behavior. |

### `dictionaries[]`

Named term lists (editable by admins). Each maps to an `entity_type` and `category`. Dictionaries are
**org-editable** — the admin console writes them back into a signed, versioned pack.

### `allowlists`

Terms that the **resolver** uses to suppress false positives (e.g., public drug names, regulator
names). Lowercased, applied after detection, never before (so an allow-list entry can never hide a
higher-priority hit of a different type).

---

## 3. Example rules (condensed)

### PHI (Safe Harbor) — a representative subset

| Entity | Pattern (native) | Checksum / validator | Mask style |
|--------|------------------|----------------------|------------|
| SSN | `(?!000|666|9\d\d)\d{3}[- ]?(?!00)\d{2}[- ]?(?!0000)\d{4}` | area/group/serial range check + not-all-same | `[SSN_{n}]` |
| MRN | `\b[A-Z]{2,4}\d{5,9}\b` | hospital-format validator | `[MRN_{n}]` |
| Phone | `\b(\+?\d{1,3}[ -]?)?\(?\d{3}\)?[ -]?\d{3}[ -]?\d{4}\b` | — | `[PHONE_{n}]` |
| Email | `\b[\w.+-]+@[\w-]+\.[\w.-]+\b` | TLD allowlist | `[EMAIL_{n}]` |
| Date (PHI) | `\b\d{1,2}[/-]\d{1,2}[/-]\d{2,4}\b` | real-calendar check | shifted per-project offset |
| ZIP | `\b\d{5}(-\d{4})?\b` | — | `[ZIP_{n}]` |
| NPI | `\b[12]\d{9}\b` | Luhn | `[NPI_{n}]` |
| DEA | `\b[A-Z]{2}\d{7}\b` | DEA check digit | `[DEA_{n}]` |
| License/plate | `\b[A-Z0-9]{5,8}\b` + context `license`, `plate`, `ID #` | — | `[LICENSE_{n}]` |

### GxP identifiers

| Entity | Example pattern + context |
|--------|---------------------------|
| Sample ID | `\bSMP[-\s]?\d{4,8}\b` / context `sample`, `specimen` |
| Accession number | `\bACC\d{6,10}\b` |
| Lot/Batch | `\b[A-Z0-9]{4,12}\b` + context `lot#`, `batch`, `lot no` |
| Protocol number | `\bPROT[-\s]?\d{3,6}(?:\.\d{1,2})?\b` |
| Study ID | `\b(?:study|trial)[-\s]?[A-Z0-9-]{3,16}\b` |
| Instrument ID | `\b(?:LC|GC|HPLC|MS)[-\s]?\d{2,6}\b` |
| Deviation / CAPA | `\b(?:DEV|CAPA)[-\s]?\d{3,8}\b` |
| SOP number | `\bSOP[-\s]?\d{3,5}(?:\.\d{1,2})?\b` |

### OCR-tolerant patterns

On OCR text, the engine additionally matches common confusions and broken whitespace. Examples (the
`confusions` map in the schema drives this automatically):

```
Native:  \b\d{3}-\d{2}-\d{4}\b
OCR:     \b[0OQ1lI|S5B8]{3}[- ]?[0OQ1lI|]{2}[- ]?[0OQ1lI|S5B8]{4}\b
```

The mapping from every OCR-tolerant match back to its original OCR span is preserved so the correct
pixels are redacted even when the *characters* were misread.

---

## 4. Checksum / validator catalogue

Validators are deterministic functions applied after a regex match. They can **reject** (drop), **set
confidence**, or **downgrade** (flag for review). Implemented in
[`src/Cloakwing.Core/Detection/Rules/CheckSumValidators.cs`](../src/Cloakwing.Core/Detection/Rules/CheckSumValidators.cs).

| Validator | Applies to | Behavior |
|-----------|------------|----------|
| `luhn` | credit/account numbers, NPI | Standard Luhn mod-10. |
| `ssn_area_group` | SSN | Area/group/serial range validity. |
| `dea_check_digit` | DEA | Last digit = sum of odd + 2×sum of even, mod 10. |
| `not_all_same_digit` | numeric IDs | Reject 000000, 111111, etc. |
| `not_sequential` | numeric IDs | Reject 123456 / 654321 runs. |
| `real_calendar_date` | dates | Reject 02/31, month>12, etc. |
| `luhn_credit` | 13–19 digit card-like numbers | Luhn + IIN prefix table (detect-only). |
| `mod97` | IBAN | IBAN mod-97 checksum. |

---

## 5. Signing & versioning

- Each pack is signed (RSA/Ed25519) by the publisher or the enterprise's IT PKI. The public key is
  pinned in the app or deployed via Group Policy/Intune.
- Signature covers `pack_id`, `pack_version`, and the normalized (sorted-key) canonical JSON/YAML of
  the pack's content. Byte-level normalization guarantees the same semantic pack yields the same
  hash and signature.
- The **configuration fingerprint** = `SHA256(pack_version + normalized content + engine version +
  model hashes)`. It is recorded in every audit entry and is the determinism unit.

## 6. Pseudonymization rules (summary)

- **Same value → same placeholder** within a session (optionally across a project), and across native
  text and OCR text (the resolver normalizes OCR misreadings to the canonical original before hashing
  the value).
- **Format-preserving**: type + shape are preserved. Names → realistic names or `[PERSON_A]`; MRN →
  fake MRN of same format; dates → shifted by a consistent per-project offset (preserves intervals).
- **Style** (per policy): `token` (`[PERSON_A]`, `[SPONSOR_1]`) or `realistic` (synthetic values).
- **Collision avoidance**: before emitting a placeholder, the engine verifies the placeholder string
  does not already occur in the document; if it does, a new one is chosen.
- Placeholder → original mapping is stored only in the encrypted vault, never in the output.
