"""End-to-end test through the host's named pipe, using the same calls as the desktop app:
paste -> review_open {text} -> review_names (until done) -> review_apply; files -> mask_file.

  python pipe_test.py <out-dir> <csv> <docx> <xlsx>
The host (Sa.Host.exe) must be running; set SA_INSTANCE to use a separate test host. Synthetic data only.
"""
import json, os, shutil, struct, subprocess, sys, time, uuid

sid = subprocess.run(["whoami", "/user", "/fo", "csv", "/nh"], capture_output=True, text=True).stdout.strip().split(",")[-1].strip('"')
# SA_INSTANCE selects a separate test host (own pipe), so the installed host is left alone.
_inst = "".join(c for c in os.environ.get("SA_INSTANCE", "") if c.isalnum())[:24]
PIPE = r"\\.\pipe\Cloakwing-" + sid + ("-" + _inst if _inst else "")

def call(method, params, raw=False):
    for attempt in range(40):
        try:
            f = open(PIPE, "r+b", buffering=0)
            break
        except OSError:
            time.sleep(0.25)
    else:
        raise SystemExit("host is not answering on " + PIPE)
    with f:
        body = json.dumps({"jsonrpc": "2.0", "id": uuid.uuid4().hex, "method": method, "params": params}).encode()
        f.write(struct.pack("<i", len(body)) + body)
        n = struct.unpack("<i", f.read(4))[0]
        buf = b""
        while len(buf) < n: buf += f.read(n - len(buf))
    r = json.loads(buf)
    if raw: return r
    if "error" in r: raise SystemExit(f"{method}: {r['error']}")
    return r["result"]

out, csv_path, docx_path, xlsx_path = sys.argv[1:5]
os.makedirs(out, exist_ok=True)
info = call("get_info", {})
print("host:", "api", info["api_version"], "| names model:", info["ner_enabled"], "| packs:", "; ".join(info["rule_packs"]))

# ---- paste (CSV text), exactly as the app's Mask page does it
text = open(csv_path, encoding="utf-8-sig", newline="").read()
t0 = time.time()
opened = call("review_open", {"text": text})
dets = list(opened["detections"]); names = opened["names"]
while not names["done"]:
    more = call("review_names", {"text": text, "from": names["next"]})
    dets += more["detections"]; names = more["names"]
spans = [{"start": d["start"], "end": d["end"], "type": d["type"]} for d in dets if d["mask"]]
applied = call("review_apply", {"text": text, "spans": spans})
open(os.path.join(out, "paste.masked.txt"), "w", encoding="utf-8", newline="").write(applied["masked_text"])
tab = [b["tabular"] for b in opened["blocks"]]
print(f"paste: table detected={tab}, {len(dets)} detections, {applied['masked']} masked, {time.time() - t0:.1f}s")

# ---- round trip: rehydrating the masked paste gives back the original
back = call("rehydrate", {"text": applied["masked_text"], "session_id": applied["session_id"]})["original_text"]
print("paste rehydrate round trip:", "OK" if back == text else "MISMATCH")

# ---- files
for src in (docx_path, xlsx_path):
    ext = os.path.splitext(src)[1]
    work = os.path.join(out, "file" + ext)
    shutil.copyfile(src, work)
    r = call("mask_file", {"path": os.path.abspath(work)})
    print(f"mask_file {ext}: {len(r['detections'])} masked -> {os.path.basename(r['masked_file_path'])}")

# ---- the build spec's method set -------------------------------------------------------------
fails = []
def check(name, cond, detail=""):
    print(("  ok   " if cond else "  FAIL ") + name + (" - " + detail if detail and not cond else ""))
    if not cond: fails.append(name)

print("spec methods:")
ping = call("host.ping", {})
f = ping["features"]
check("host.ping reports features", f["rules"] and f["vault"] and f["audit"] and f["docx"] and f["xlsx"], str(f))
check("PDF/OCR reported as not included", f["pdfRedaction"] is False and f["ocr"] is False)
check("rule pack hash and model version present", ping["rulePackHash"].startswith("sha256:") and (ping["modelVersion"] or "").startswith("sha256:"))

r = call("redact.file", {"path": os.path.abspath(docx_path).replace(".docx", ".pdf")}, raw=True)
check("redact.file answers 'not included' (-32004)", r.get("error", {}).get("code") == -32004, str(r)[:120])

# review session: snapshot, change the original, mask the snapshot, end the session
work = os.path.join(out, "session.xlsx"); shutil.copyfile(xlsx_path, work)
s = call("session.start", {"path": os.path.abspath(work)})
check("session.start makes pristine and review copies", os.path.exists(s["pristinePath"]) and os.path.exists(s["reviewPath"]) and len(s["sha256"]) == 64)
masked1 = os.path.join(out, "session.masked.xlsx")
m = call("mask.file", {"sessionId": s["sessionId"], "outputPath": masked1})
check("mask.file from a session writes the copy, no warnings", os.path.exists(masked1) and m["warnings"] == [] and sum(m["counts"].values()) > 4000, str(m["warnings"]))
with open(work, "ab") as fh: fh.write(b"x")                       # the original changes after the snapshot
m2 = call("mask.file", {"sessionId": s["sessionId"], "outputPath": masked1})
check("changed original is reported", any("changed" in w for w in m2["warnings"]), str(m2["warnings"]))
r = call("mask.file", {"path": os.path.abspath(work), "outputPath": os.path.abspath(work)}, raw=True)
check("overwriting the original is refused", "error" in r)
e = call("session.end", {"sessionId": s["sessionId"]})
check("session.end removes the snapshot copies", e["ended"] and e["deleted"] and not os.path.exists(s["pristinePath"]))

# cells sent as units: the column logic applies, offsets are per unit, values never come back
units = [{"id": "A1", "text": "Patient Name", "sheet": "S", "row": 1, "col": 1}, {"id": "B1", "text": "Sex", "sheet": "S", "row": 1, "col": 2}]
for i, (n, sx) in enumerate([("Thiago Carvalho", "M"), ("Anneliese Brandt", "F"), ("Dev Malhotra", "M")], start=2):
    units += [{"id": f"A{i}", "text": n, "sheet": "S", "row": i, "col": 1}, {"id": f"B{i}", "text": sx, "sheet": "S", "row": i, "col": 2}]
su = call("scan.units", {"units": units})["detections"]
by = {d["unit"] for d in su}
check("scan.units masks the name column only", by == {"A2", "A3", "A4"}, str(sorted(by)))
check("scan.units returns hashes, not values", all(d["value_hash"].startswith("sha256:") and "value" not in d for d in su))
check("scan.units offsets are per unit", all(d["start"] == 0 and d["end"] == len(next(u["text"] for u in units if u["id"] == d["unit"])) for d in su))

# restore goes to a file on this computer; the text itself is not returned
mt = call("mask.text", {"text": "Call Dr. Samuel Idowu on 555-014-2233."})
rt = call("rehydrate.text", {"text": mt["masked"], "sessionId": mt["sessionId"], "outputPath": os.path.join(out, "restored.txt")})
restored = open(rt["outputPath"], encoding="utf-8").read()
check("mask.text masks", "Idowu" not in mt["masked"] and "555-014-2233" not in mt["masked"], mt["masked"])
check("rehydrate.text writes a file and returns only its path", set(rt) == {"outputPath", "local_only"} and "Samuel Idowu" in restored and "555-014-2233" in restored)

# card numbers: blacked out for good
card = "Card 4111 1111 1111 1111 on file."
ap = call("review_apply", {"text": card, "spans": [{"start": 5, "end": 24, "type": "CREDIT_CARD"}]})
back2 = call("rehydrate", {"text": ap["masked_text"], "session_id": ap["session_id"]})["original_text"]
check("card number is redacted, not tokenised", ap["masked_text"] == "Card [CARD_REDACTED] on file.", ap["masked_text"])
check("card number cannot be restored", "4111" not in back2, back2)

av = call("audit.verify", {})
check("audit.verify: chain intact", av["ok"] and av["entries"] > 0, str(av))
print("SPEC METHODS " + ("PASS" if not fails else "FAIL: " + ", ".join(fails)))
sys.exit(0 if back == text and not fails else 1)
