# 4. OCR & Redaction Pipeline

Tesseract LSTM OCR, preprocessing, offset→bounding-box mapping, true PDF redaction, and
post-redaction verification. All local; no cloud OCR fallback.

---

## 1. Tesseract configuration

| Setting | Value | Rationale |
|---------|-------|-----------|
| Engine | **Tesseract 5.x** | LSTM stable, Apache-2.0. |
| OEM | **`OEM_LSTM_ONLY` (1)** | LSTM-only mode, per spec. Avoids legacy engine ambiguity. |
| Language models | `tessdata_best`, English default; extra languages as signed offline packs | Best accuracy; offline bundling. |
| PSM | Per-image auto-select (see §2) | Choose the segmentation mode that fits the layout. |
| `preserve_interword_spaces=1` | On | Keeps word boundaries for span mapping. |
| `tessedit_do_invert=0`, `thresholding` handled in preprocess | Off | Preprocessing owns binarization. |
| `user_words` / `user_patterns` | Fed from GxP/PHI dictionaries | Improves recall of IDs/compounds (domain vocabulary). |
| DPI | Normalize to **300 DPI** before OCR | Stable LSTM behavior; bboxes scale back to original. |

Wrapping: **TesseractSharp** (MIT) or a thin P/Invoke over `libtesseract-5`. Output mode:
`TessPageIteratorLevel.RIL_WORD` + `RIL_SYMBOL` to obtain word + character boxes and confidence.

---

## 2. Preprocessing (deterministic, ordered)

1. **Load** image; strip EXIF/XMP/IPTC/GPS immediately (metadata never enters the pipeline).
2. **Orientation & script detection** (OSD) → rotate to upright.
3. **Deskew** → estimate skew angle, correct.
4. **Denoise** (non-local means / fastNlMeans, or median for salt-and-pepper on scans).
5. **Grayscale → binarization** (Otsu; Sauvola for uneven illumination / photographed pages).
6. **DPI normalization** to 300 DPI (with a scale factor `s` recorded so bboxes map back).
7. Feed to Tesseract LSTM.

Every step records its transform so word/char boxes are mapped **back to original image coordinates**
via the inverse of the accumulated affine/scale transforms. This is what makes pixel-accurate
redaction possible.

---

## 3. Offset → bounding-box mapping

The critical data structure that lets a detected text span drive pixel redaction:

```
OCR page output:
  words[]: { text, confidence, bbox (in preprocessed coords) }
  chars[]: { char, confidence, bbox }

build_span_index():
  text = concat(chars.char)                       # canonical OCR text
  for each char c: store (offset, original_bbox)   # bbox mapped back to source pixels
  # original_bbox = inverse_transform(bbox_preprocessed)

redact(detection_span):
  boxes = span_index[detection.offset : detection.offset + detection.length].original_bbox
  union_boxes = union(boxes) + padding              # configurable padding (default 2 px)
  draw_opaque_black_rect(union_boxes)               # burned into pixels
  if policy.draw_label: draw_label(union_boxes, detection.placeholder)
```

**Why character-level?** Word boxes lose accuracy on compound tokens and punctuation; character boxes
give exact glyph coverage for redaction. The concatenation also defines the offset space that the
rules engine and BERT NER consume, so OCR text and native text use the *same* detection pipeline.

### OCR confidence handling

- `word_confidence < threshold` (default 60) → word flagged `low_ocr_confidence – review`.
- `page_avg_confidence < threshold` (default 70) → whole page flagged; **cannot be auto-approved**.
- OCR confidence is **multiplied with** detection confidence in the resolver's review ranking
  (`combined = ocr_conf × det_conf`), so a confident regex over uncertain OCR still ranks for review.

---

## 4. Region classification (handwriting / stamps / signatures / barcodes)

Tesseract does **not** reliably read handwriting, stamps, signatures, or barcodes. The pipeline
detects these regions and flags or redacts them per policy:

1. **Signature/handwriting heuristic**: low-confidence text regions with high ink density + cursive
   connected-component profile → `SIGNATURE/HANDWRITING` region.
2. **Barcode/QR decoder**: local `ZXing.Net` (Apache-2.0) pass. If a barcode/QR decodes, the decoded
   payload is treated as *text* and fed to the rules engine (so `[BARCODE]` can be redacted), and the
   region is flagged.
3. **Stamp detection**: red/blue color saturation + circular/rectangular seal shape heuristic →
   `STAMP` region.

Policy controls whether these regions are **redacted** (opaque box) or **flagged for review**. They
can never be auto-approved as "read correctly."

---

## 5. Image redaction (destructive blackout)

- **Flatten, never annotate.** Draw solid opaque rectangles and re-encode as a flat image (PNG for
  lossless, or JPEG with a fixed quality). No layers, no transparency, no vector overlays, no
  annotations. Metadata stripped.
- **Padding** is configurable (default 2 px, min 1 px).
- **Labels** (optional): `[PERSON_A]` drawn inside/beside the box so an LLM can reason about *what*
  was removed. The label string is recorded in the vault (but the original value is not exported).
- **Redacted images are never rehydratable** — the original is never exported, only the mapping (for
  audit) stays in the vault.

Multi-page TIFF: each page is OCR'd and redacted independently; output is a flattened multi-page TIFF.

---

## 6. True PDF redaction

"True" redaction = removing underlying content, not a visual overlay.

**Library strategy (flagged in README):**

- **Primary (recommended):** a commercial PDF SDK with true redaction (Apryse/PDFTron, Syncfusion,
  or Aspose.PDF). These expose `Redact()` that removes text/glyph/image content under an area and
  can strip metadata/annotations/JS in one pass. Commercial license required; no AGPL.
- **OSS fallback:** a custom content-stream parser over PDFium (BSD) rendering. High effort/high
  risk; only acceptable for a text-only subset. Documented as a stretch, not the shipped path.

**Redaction steps (regardless of library):**

1. **Classify pages**: text-layer / image-only / mixed (based on presence of a text layer and its
   ratio of glyphs to image coverage).
2. **Text-layer pages**: run detection on the extracted text *with* glyph bboxes (from the text
   layer, not OCR). Redact the underlying text runs under each area.
3. **Image-only / mixed pages**: render at 300 DPI → OCR → redact image pixels (see §5) → re-embed
   the redacted image in place of the original.
4. **Remove/re-generate OCR text layer**: if the source PDF had a hidden OCR text layer, it is
   dropped (or regenerated from the *redacted* text) so it cannot leak original values.
5. **Strip** metadata, XMP, bookmarks, annotations, form-field values, attachments, and JavaScript.
6. **Linearize/optimize** the output.

### Post-redaction verification (fail-closed)

```
verify(original_values, output_pdf):
  1. extracted = pdf_extract_text(output_pdf)     # text layer only
  2. re_ocr    = ocr(render(output_pdf, 300dpi)) # all pages
  3. for each redacted value v:
       if v (or fuzzy/OCR-tolerant variant) appears in extracted OR re_ocr:
           FAIL export  ("redaction leak: <type> <page>")
  4. confirm no metadata/annotation/JS objects remain (structural check)
```

If **any** redacted value is recoverable, the export fails and nothing is written to the destination.
This is the mechanism that backs the "redaction-leak tests" in
[`docs/09`](09-validation-and-threat-model.md).

---

## 7. Determinism of the OCR path

OCR itself is only *mostly* deterministic across runs (Tesseract LSTM can vary slightly with
threading). For the determinism requirement:

- The **configuration fingerprint** locks the Tesseract version + `tessdata` hash.
- The **audit log records the exact OCR text + confidence + bbox** used for a given document hash, so
  a re-run is *reproducible from the log* even if a fresh OCR pass differs in sub-pixel terms.
- Redaction output is keyed to the *recorded* boxes, not a live re-OCR, once approved.

---

## 8. Performance budget (low-end hardware, 8 GB RAM)

| Stage | Budget |
|-------|--------|
| Preprocessing (A4 @ 300 DPI) | < 200 ms |
| OCR (text page) | < 1 s |
| BERT NER (page of text) | < 1 s |
| Redaction (image page) | < 300 ms |
| PDF verify (per page) | ≈ OCR time + extraction |

Peak RSS target < 1.5 GB with a single model + Tesseract loaded.
