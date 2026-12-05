# Important Disclaimers

Please read these disclaimers carefully. They are also displayed within the
Software where relevant.

## 1. Masking reduces but does not eliminate re-identification risk

Masking and pseudonymization reduce the risk of re-identification, but they do
not eliminate it. Even after all direct identifiers are removed or replaced,
individuals may still be re-identified through:

- **Quasi-identifiers** (for example, combinations of age, postal code, dates,
  and uncommon attributes);
- **Rare conditions or treatments**;
- **Small or unique populations**; and
- **Free-text details** that indirectly describe a person.

You must assess re-identification risk for your specific data and use case, and
apply additional safeguards (such as aggregation or suppression) where
necessary.

## 2. Optical Character Recognition (OCR) can miss or misread text

The OCR engine can fail to detect text, or can misread it, particularly for:

- handwriting, signatures, and stamps;
- low-quality, skewed, or photographed documents;
- uncommon fonts, tables, or dense layouts; and
- barcodes and QR codes.

A clean OCR result does not guarantee that all text was captured. Pages with
low OCR confidence are flagged, but **human review is always required**.

## 3. Detection is imperfect

Detection is tuned to minimize missed identifiers, but no detector — rules-based
or machine-learned — is perfect. Some sensitive information may be missed, and
some non-sensitive information may be over-masked. Do not rely on the Software
as the sole safeguard for sensitive data.

## 4. Human review is required

Automated masking is not a substitute for human review. You must review
detection results and the final masked or redacted output before sharing it.

## 5. Not professional advice

The Software is not a medical, legal, financial, or regulatory service and does
not provide medical, legal, or compliance advice.

## 6. No guarantee of regulatory compliance

The Software provides features intended to support compliance with frameworks
such as HIPAA, GDPR, 21 CFR Part 11, EU Annex 11, and GxP. However, the
Software does not, by itself, make your processing compliant. You are
responsible for validating the Software for your intended use and for ensuring
compliance with all applicable laws and regulations.

## 7. Software provided "as is"

The Software is provided "as is" without warranty of any kind. See the Terms of
Service for the full disclaimer of warranties and limitation of liability.
