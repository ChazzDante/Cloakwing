"""Accuracy check for masked outputs of the synthetic INBA109203 corpus.

Usage:
  python evaluate.py xlsx  <original.xlsx> <masked.xlsx>
  python evaluate.py csv   <original.csv>  <masked.txt>     (masked text from the paste path)
  python evaluate.py docx  <original.docx> <masked.docx>

Three classes of value, by column header (tables) or by list (docx):
  MUST   direct identifiers: a surviving original value is a LEAK   (recall)
  KEEP   clinical / structural content: a changed value is OVER-MASKING (precision)
  EITHER quasi-identifiers and GxP items (dates, state, drug, lot): not scored

Exit code 1 when there is any leak. Synthetic data only.
"""
import csv, io, re, sys, zipfile

MUST = {"mrn", "last name", "first name", "date of birth", "ssn", "street address", "city", "zip", "phone", "email",
        "policy number", "emergency contact", "emergency phone", "principal investigator", "address"}
KEEP = {"site", "sex", "race", "ethnicity", "disease stage", "ecog ps", "weight (kg)", "subject status", "visit",
        "dose", "unit", "route", "injection site", "dose status", "test", "result", "ref low", "ref high", "flag",
        "preferred term", "system organ class", "ctcae grade", "serious", "action taken", "outcome", "frequency",
        "indication", "ongoing", "relationship to inba109203", "treatment arm"}
# Manifest sheet: key/value rows. Values that must not survive, and keys whose value must survive.
MANIFEST_MUST = ["Priscilla Achterberg", "pachterberg@orbis-cds.example.com", "(555) 010-3340", "Jonah F. Whitcombe",
                 "jwhitcombe@sponsor.example.com", "(555) 010-7752", "Eleanor M. Vasquez", "4200 Marlowe Avenue",
                 "300 Tidewater Plaza"]
MANIFEST_KEEP_KEYS = {"transfer type", "transfer method", "file format", "classification"}

DOCX_MUST = ["Eleanor M. Vasquez", "Vasquez", "Jonah F. Whitcombe", "Whitcombe", "Beatrix L. Okonkwo-Hale", "Okonkwo-Hale",
             "Simone A. Verhoeven", "Verhoeven", "Marcus T. Oyelaran", "Oyelaran", "Hannah R. Lindqvist", "Lindqvist",
             "Rajiv K. Banerjee", "Banerjee", "Priscilla Achterberg", "Achterberg", "Felix Arrowood", "Arrowood",
             "4200 Marlowe Avenue", "815 North Calloway Street", "77 Wexford Parkway", "1960 Sandoval Canyon Road",
             "300 Tidewater Plaza", "12 Glasshouse Row", "100 Example Way",
             "(555) 010-4471", "(555) 010-2296", "(555) 010-8813", "(555) 010-6627", "(555) 010-7752", "(555) 010-9914",
             "(555) 010-3340", "(555) 010-5508", "010-4471", "010-2296", "010-8813", "010-6627",
             "evasquez@harborview-cri.example.org", "moyelaran@lakeshore-onc.example.org",
             "hlindqvist@pinecrest-umc.example.org", "rbanerjee@redmesa-cc.example.org",
             "jwhitcombe@sponsor.example.com", "bokonkwohale@sponsor.example.com",
             "Brookhaven", "Fairmont Heights", "Ashbury", "Tierra Alta", "Kingsport", "East Marlin", "Fairmont Heights",
             "90000", "60000", "02000", "85000", "07000", "19000", "91320"]
DOCX_KEEP = ["STATISTICAL ANALYSIS PLAN", "Signature Page", "Document History", "Study Objectives and Endpoints",
             "Sample Size Determination", "Analysis Sets", "Statistical Methods", "Safety Analyses",
             "progression-free survival", "RECIST v1.1", "Kaplan-Meier", "Cox proportional hazards", "log-rank",
             "Full Analysis Set", "Safety Analysis Set", "Per Protocol Set", "Cochran-Mantel-Haenszel",
             "Clopper-Pearson", "MedDRA", "CTCAE v5.0", "Data Monitoring Committee", "hazard ratio of 0.60",
             "132 PFS events", "Phase 2", "Coordinating Principal Investigator", "Medical Monitor",
             "Study Statistician", "PI Institution", "PI Address", "PI Phone / Email", "Statistician Contact",
             "Role", "Signature", "Summary of Changes", "Analysis Set", "Institution / Investigator",
             "Address and Contact", "Subject Disposition", "Forest Plot", "140 mg", "280 mg", "placebo",
             "Draft 0.3", "Initial draft", "hypocalcaemia", "pneumonitis", "QTcF", "EORTC QLQ-C30",
             "anti-drug antibodies", "conditional power", "ECOG performance status", "Thigh" if False else "Q2W"]

leaks, over, n_must, n_keep = [], [], 0, 0

def norm(v):
    if v is None: return ""
    if isinstance(v, float) and v.is_integer(): v = int(v)
    return str(v).strip()

def find_header(rows):
    """First row with >= 3 non-empty cells where the following row is also populated."""
    for i, r in enumerate(rows[:6]):
        if sum(1 for c in r if norm(c)) >= 3: return i
    return 0

def score_table(name, orig, masked):
    global n_must, n_keep
    h = find_header(orig)
    headers = [norm(c).lower() for c in orig[h]]
    if len(masked) != len(orig):
        leaks.append(f"{name}: row count changed {len(orig)} -> {len(masked)}")
    for j, hd in enumerate(headers):          # header row itself must survive
        if hd:
            n_keep += 1
            mv = norm(masked[h][j]).lower() if h < len(masked) and j < len(masked[h]) else ""
            if mv != hd: over.append(f"{name} header '{orig[h][j]}' -> '{masked[h][j] if j < len(masked[h]) else ''}'")
    for i in range(h + 1, min(len(orig), len(masked))):
        for j, hd in enumerate(headers):
            if j >= len(orig[i]): continue
            o = norm(orig[i][j]); m = norm(masked[i][j]) if j < len(masked[i]) else ""
            if not o: continue
            if hd in MUST:
                n_must += 1
                if o == m or (len(o) >= 4 and o in m): leaks.append(f"{name} r{i+1} [{orig[h][j]}] '{o}' -> '{m}'")
            elif hd in KEEP:
                n_keep += 1
                if o != m: over.append(f"{name} r{i+1} [{orig[h][j]}] '{o}' -> '{m}'")

def score_lists(name, text_orig, text_masked, must, keep):
    global n_must, n_keep
    for s in must:
        if s in text_orig:
            n_must += 1
            if s in text_masked: leaks.append(f"{name}: '{s}' survives ({text_masked.count(s)}x)")
    for s in keep:
        if s.lower() in text_orig.lower():
            n_keep += 1
            if text_masked.lower().count(s.lower()) < text_orig.lower().count(s.lower()):
                over.append(f"{name}: '{s}' {text_orig.lower().count(s.lower())}x -> {text_masked.lower().count(s.lower())}x")

def xlsx_rows(path):
    from openpyxl import load_workbook
    wb = load_workbook(path)
    return {ws.title: [[c.value for c in row] for row in ws.iter_rows()] for ws in wb}, wb.sheetnames

def docx_text(path):
    from docx import Document
    d = Document(path); parts = []
    def body(container):
        for p in container.paragraphs: parts.append(p.text)
        for t in container.tables:
            for row in t.rows:
                for c in row.cells: parts.append(c.text)
    body(d)
    for s in d.sections:
        body(s.header); body(s.footer)
    return "\n".join(parts)

def raw_xml_text(path):
    """All text of every XML part with tags removed - catches leaks outside the visible body."""
    out = []
    with zipfile.ZipFile(path) as z:
        for n in z.namelist():
            if n.endswith((".xml", ".rels")):
                out.append(re.sub(r"<[^>]+>", "", z.read(n).decode("utf-8", "replace")))
    return "\n".join(out)

kind, orig_p, masked_p = sys.argv[1:4]
if kind == "xlsx":
    o, names_o = xlsx_rows(orig_p); m, names_m = xlsx_rows(masked_p)
    if names_o != names_m: over.append(f"sheet names changed: {names_o} -> {names_m}")
    for (sn, rows), (_, mrows) in zip(o.items(), m.items()):
        if sn == "Transfer Manifest":
            to = "\n".join(" | ".join(norm(c) for c in r) for r in rows)
            tm = "\n".join(" | ".join(norm(c) for c in r) for r in mrows)
            score_lists(sn, to, tm, MANIFEST_MUST, [])
            for r, mr in zip(rows, mrows):
                if norm(r[0]).lower() in MANIFEST_KEEP_KEYS:
                    n_keep += 1
                    if norm(r[1]) != norm(mr[1]): over.append(f"{sn} [{r[0]}] '{r[1]}' -> '{mr[1]}'")
        else:
            score_table(sn, rows, mrows)
    raw = raw_xml_text(masked_p)
    demo = o["Patient Demographics"]; h = find_header(demo); hdr = [norm(c).lower() for c in demo[h]]
    for col in ("ssn", "email", "mrn", "policy number", "street address"):
        j = hdr.index(col)
        for r in demo[h + 1:]:
            n_must += 1
            if norm(r[j]) in raw: leaks.append(f"raw XML still contains [{col}] '{r[j]}'")
elif kind == "csv":
    read = lambda p: list(csv.reader(io.StringIO(open(p, encoding="utf-8-sig", newline="").read())))
    score_table("csv", read(orig_p), read(masked_p))
elif kind == "docx":
    to, tm = docx_text(orig_p), docx_text(masked_p)
    score_lists("docx", to, tm, DOCX_MUST, DOCX_KEEP)
    raw = raw_xml_text(masked_p)
    for s in DOCX_MUST:
        if s in to and s in raw and not any(s in l for l in leaks): leaks.append(f"docx raw XML: '{s}' survives")

recall = 100.0 * (1 - len(leaks) / n_must) if n_must else 100.0
prec = 100.0 * (1 - len(over) / n_keep) if n_keep else 100.0
print(f"== {kind}: MUST-mask values {n_must}, leaks {len(leaks)}  (recall {recall:.1f}%) | "
      f"KEEP values {n_keep}, over-masked {len(over)}  (kept {prec:.1f}%)")
for title, items in (("LEAK", leaks), ("OVER", over)):
    from collections import Counter
    for line in items[:int(sys.argv[4]) if len(sys.argv) > 4 else 25]: print(f"  {title}: {line}")
    if len(items) > 25: print(f"  ... {len(items) - 25} more {title}")
sys.exit(1 if leaks else 0)
