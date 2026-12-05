# Rule packs

Signed, versioned, human-readable detection packs. Schema is documented in
[`docs/02-rule-pack-schema.md`](../docs/02-rule-pack-schema.md).

| File | Purpose |
|------|---------|
| `phipii.yaml` | HIPAA Safe Harbor baseline PHI/PII detectors. |
| `gxp.yaml` | GxP/lab identifiers, SOP details, confidential corporate terms. |

## Authoring notes

- `pack_id` is reverse-DNS unique; `pack_version` is semver and is **locked** into the config
  fingerprint.
- Dictionaries referenced via `dictionaries[].path` are resolved relative to the pack's directory
  (e.g. `dict/sponsors.txt`). Create those files when importing org terms.
- `ocr_tolerant` only affects OCR-sourced text. The `confusions` map and
  `allow_broken_whitespace` drive `OcrTolerantMatcher`.
- `policy.auto_approve: false` forces human review regardless of confidence (use for credit cards,
  license/vehicle IDs, and anything risk-critical).
- `validators` are deterministic checksum functions (`luhn`, `dea_check_digit`,
  `dea_check_digit`, `not_all_same_digit`, `not_sequential`, `real_calendar_date`).

## Signing (production)

Packs are signed with Ed25519/RSA by the publisher or the enterprise IT PKI. The public key is
pinned in the app or deployed via Group Policy/Intune. Import an unsigned pack at your own risk —
the app refuses to auto-approve anything from an unverified pack.
