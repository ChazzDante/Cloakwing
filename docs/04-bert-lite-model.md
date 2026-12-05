# 4. ML Pipeline: BERT NER + Adaptive Decision Layer

Two machine-learning components sit behind the deterministic rules engine:

1. **BERT NER** — the recall "safety net" that flags free-text names, organizations, and
   locations the rules engine can't enumerate.
2. **An adaptive random-forest decision layer** — learns, from the user's own accept/reject
   actions, *what* to mask in *what structural context* (column header, page location, etc.), so
   less manual masking is needed over time.

---

## 1. BERT NER (working now)

The bundled NER model is **`dslim/bert-base-NER`** (MIT), fine-tuned on CoNLL-2003 for
`PER / ORG / LOC / MISC`.

| Property | Value |
|----------|-------|
| Base model | BERT-base (cased, 28,996-token WordPiece vocab) |
| Labels | `O`, `B/I-MISC`, `B/I-PER`, `B/I-ORG`, `B/I-LOC` |
| Params | ~110M |
| Runtime | ONNX Runtime (CPU), INT8 dynamic-quantized |
| Model file | `models/bert-ner/bert-ner-int8.onnx` (~104 MB) |
| License | MIT |

- Export: `python scripts/export_ner_onnx.py` (FP32 + INT8 + `labels.json`).
- The detector (`Cloakwing.Detection.Nlp.BertNerDetector`) aggregates subword predictions to
  word-level BIO spans and maps `PER→PERSON`, `ORG→ORG`, `LOC→LOC`, `MISC→MISC`.
- Model-only hits are always flagged `NeedsReview = true`.

### MobileBERT as a later swap

MobileBERT (`google/mobilebert-uncased`, Apache-2.0, ~25M params, 24 bottleneck layers) is the
planned lightweight replacement: it uses the **same WordPiece 30,522 vocab** as BERT-base-uncased,
so it is a drop-in for the tokenizer. To use it, fine-tune a token-classification head on the same
de-id/NER data and export with `scripts/export_ner_onnx.py`. This keeps the detector unchanged —
only the ONNX checkpoint and `labels.json` change.

---

## 2. Structural context features

The document parser (`Cloakwing.Document`) extracts, for every text span, *where* it came
from:

| Format | Structural features |
|--------|---------------------|
| **xlsx** | sheet name, column header (first non-empty row), row header (first non-empty column), cell type, is-header-row |
| **docx** | heading level, in-table, column/row header (first table row / first column) |
| **pdf** | page number, normalized x/y position |
| **txt/image** | (none) |

These are deterministic features (not ML). They are what let the decision layer learn preferences
like "always mask the `SSN` column" or "ignore the page footer".

---

## 3. Adaptive random-forest decision layer

The final mask/don't-mask decision is a **random forest** over a 14-feature vector (see
`Cloakwing.Decision.DecisionFeatures`):

```
0  source           rules=0 dictionary=1 context=2 ner=3 ocr=4
1  confidence       0..1
2  ner_confidence   0..1 (0 if not NER)
3  ocr_confidence   0..1 (0 if not OCR)
4  format           txt=0 xlsx=1 docx=2 pdf=3 image=4
5  is_table_cell    0/1
6  is_heading       0/1
7  is_header        0/1
8  cell_type        string=0 number=1 date=2 boolean=3 other=4
9  page_number      int
10 position_x       0..1
11 position_y       0..1
12 header_keyword   0/1 (column/row header contains a sensitive keyword)
13 entity_category  person=0 org=1 location=2 identifier=3 contact=4 date=5 other=6
```

### In-process training (seamless & automatic)

The forest is trained **in C#** (`Cloakwing.Decision.RandomForest` — CART + bootstrap
bagging + feature subsampling), so training and inference are fully in-process, offline, with no
Python/scikit-learn/ONNX at runtime:

1. **Cold start** — a small hand-authored policy model encodes the initial rules ("mask
   high-confidence rule hits; review low-confidence NER-only hits"). The rules engine remains the
   fallback when no model is present.
2. **Feedback** — every user accept/reject is recorded (`MaskingEngine.RecordFeedback` →
   `AdaptiveDecisionModel.RecordFeedback`).
3. **Automatic retraining** — when a threshold of new examples accumulates (default 20), the forest
   retrains itself on the seed + feedback in milliseconds and swaps in-memory. The model and
   feedback are persisted per user so learning survives restarts.

Training is deterministic (fixed seed) and bounded (milliseconds on small feedback sets).

### Runtime

- Training + inference: `Cloakwing.Decision.AdaptiveDecisionModel` (in-process).
- Persistence: `decision-model.json` + `feedback.jsonl` in the per-user data folder.

---

## 4. Determinism & versioning

- The NER ONNX + `labels.json` and the RF ONNX are hash-locked in the configuration fingerprint.
- The feature-vector order is the single contract between training and inference and must be kept in
  sync (`DecisionFeatures` in .NET ↔ `N_FEATURES` order in `train_rf.py`).
- The cold-start model is deterministic (fixed seed); retrained models are versioned by the training
  data hash + timestamp.
