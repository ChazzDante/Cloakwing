# Bundled models

The application bundles the following offline models.

## BERT NER (`models/bert-ner/`)

- **Model:** `dslim/bert-base-NER` (MIT) — fine-tuned on CoNLL-2003 (`PER/ORG/LOC/MISC`), cased
  BERT-base.
- **Source:** https://huggingface.co/dslim/bert-base-NER
- **Shipped:** `bert-ner-int8.onnx` (INT8, ~104 MB) + `vocab.txt` + `labels.json`.
- **Reference (not shipped):** `bert-ner.onnx` (FP32) and `model.safetensors` (checkpoint).
- **Re-export:** `python scripts/export_ner_onnx.py`.

MobileBERT can replace it later by fine-tuning a token-classification head and re-exporting (see
`../docs/04-bert-lite-model.md`).

## Decision random forest (`models/decision/`)

- **Model:** a scikit-learn `RandomForestClassifier` over the 14-feature decision vector, exported
  to ONNX (sklearn-onnx).
- **Shipped:** `rf.onnx`.
- **Train/retrain:** `python scripts/train_rf.py --feedback feedback.jsonl --out models/decision/rf.onnx`
  (or `--demo` for the cold-start policy model).
