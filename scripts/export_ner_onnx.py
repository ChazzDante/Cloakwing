"""
Export dslim/bert-base-NER (token classification, MIT) to ONNX, quantize to INT8, verify.

Run from the repo root:
    python scripts/export_ner_onnx.py

Outputs:
    models/bert-ner/bert-ner.onnx        (FP32, reference)
    models/bert-ner/bert-ner-int8.onnx   (INT8 dynamic quantized, shipped)
    models/bert-ner/labels.json          (id2label map for the .NET detector)
"""
import json
import os
import numpy as np
import torch
from transformers import AutoModelForTokenClassification, AutoTokenizer

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
MODEL_DIR = os.path.join(ROOT, "models", "bert-ner")
FP32_ONNX = os.path.join(MODEL_DIR, "bert-ner.onnx")
INT8_ONNX = os.path.join(MODEL_DIR, "bert-ner-int8.onnx")
LABELS_JSON = os.path.join(MODEL_DIR, "labels.json")


class TokenClsWrapper(torch.nn.Module):
    def __init__(self, model):
        super().__init__()
        self.model = model

    def forward(self, input_ids, attention_mask, token_type_ids):
        return self.model(input_ids=input_ids, attention_mask=attention_mask,
                          token_type_ids=token_type_ids).logits


def main():
    print("Loading model + tokenizer from", MODEL_DIR)
    model = AutoModelForTokenClassification.from_pretrained(MODEL_DIR)
    model.eval()
    tokenizer = AutoTokenizer.from_pretrained(MODEL_DIR)
    wrapped = TokenClsWrapper(model)

    # Persist id2label so the .NET detector reads the correct label order.
    id2label = model.config.id2label
    with open(LABELS_JSON, "w", encoding="utf-8") as f:
        json.dump({str(k): v for k, v in id2label.items()}, f, indent=2)
    print("labels:", [id2label[i] for i in sorted(id2label)])

    enc = tokenizer("John lives in New York and works at Acme Corp.", return_tensors="pt")

    print("Exporting FP32 ONNX ...")
    torch.onnx.export(
        wrapped,
        (enc["input_ids"], enc["attention_mask"], enc["token_type_ids"]),
        FP32_ONNX,
        input_names=["input_ids", "attention_mask", "token_type_ids"],
        output_names=["logits"],
        dynamic_axes={
            "input_ids": {0: "batch", 1: "seq"},
            "attention_mask": {0: "batch", 1: "seq"},
            "token_type_ids": {0: "batch", 1: "seq"},
            "logits": {0: "batch", 1: "seq"},
        },
        opset_version=15,
        dynamo=False,
    )
    print("Exported:", FP32_ONNX, f"({os.path.getsize(FP32_ONNX)/1e6:.1f} MB)")

    print("Quantizing to INT8 (dynamic) ...")
    from onnxruntime.quantization import quantize_dynamic, QuantType
    quantize_dynamic(FP32_ONNX, INT8_ONNX, weight_type=QuantType.QInt8)
    print("Quantized:", INT8_ONNX, f"({os.path.getsize(INT8_ONNX)/1e6:.1f} MB)")

    print("Verifying INT8 model ...")
    import onnxruntime as ort
    sess = ort.InferenceSession(INT8_ONNX, providers=["CPUExecutionProvider"])
    enc_np = tokenizer("John lives in New York and works at Acme Corp.", return_tensors="np")
    logits = sess.run(["logits"], {
        "input_ids": enc_np["input_ids"].astype(np.int64),
        "attention_mask": enc_np["attention_mask"].astype(np.int64),
        "token_type_ids": enc_np["token_type_ids"].astype(np.int64),
    })[0]
    preds = logits[0].argmax(-1)
    tokens = enc_np["input_ids"][0]
    for t, p in zip(tokens, preds):
        print("  ", tokenizer.decode([int(t)]), "->", id2label[int(p)])
    print("DONE")


if __name__ == "__main__":
    main()
