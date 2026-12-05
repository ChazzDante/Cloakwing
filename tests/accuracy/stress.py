"""Hold-out leak tests: documents built differently from the main corpus, with the awkward parts
(header, hyperlink, tracked changes, comment, tabs, properties, free-text notes, tab-separated paste).

  python stress.py make  <dir>     write stress.docx, stress.xlsx, stress.tsv.txt, stress.prose.txt
  python stress.py check <dir>     score <dir>/masked.* written by `cloakwing mask`
Synthetic data only.
"""
import re, sys, zipfile, os

PEOPLE = [("Katarzyna", "Wojcik"), ("Samuel", "Idowu"), ("Mei-Ling", "Chow"), ("Bartholomew", "Quist"),
          ("Oluwaseun", "Adeyemi"), ("Ingeborg", "Halvorsen"), ("Rashid", "Al-Farouq"), ("Constance", "Pemberton"),
          ("Thiago", "Carvalho"), ("Anneliese", "Brandt"), ("Dev", "Malhotra"), ("Siobhan", "Gallagher")]
ROWS = []
for i, (f, l) in enumerate(PEOPLE):
    ROWS.append([f"{f} {l}", f"19{50 + i * 3}-0{i % 9 + 1}-1{i % 9}", "Female" if i % 2 else "Male",
                 f"555-014-{2200 + i * 7}", f"{f.lower()}.{l.lower()}@clinic.example.net",
                 ["Baseline", "Week 4", "Week 12"][i % 3], round(5.4 + i * 0.3, 1),
                 "Stable" if i % 4 else f"Spouse {PEOPLE[(i + 5) % 12][0]} {l} called about dizziness",
                 f"8{i}9-4{i % 9}-71{i:02d}"])
HEAD = ["Participant Name", "Birth Date", "Gender", "Home Phone", "E-mail", "Visit", "HbA1c (%)", "Notes", "Social Security No"]

MUST_DOCX = ["Alan Greaves", "Greaves", "alan.greaves@northfield.example.org", "912-34-5678", "Okafor-Lindt",
             "Samuel Idowu", "Katarzyna Wojcik", "Wojcik", "555-014-2233", "41 Quarry Hill Road", "Idowu"]
for _i in (0, 4, 8):
    ROWS[_i][7] = f"Spouse {PEOPLE[(_i + 5) % 12][0]} {PEOPLE[_i][1]} called about dizziness"
KEEP_DOCX = ["Deviation Report", "Root cause", "temperature excursion", "refrigerator", "Corrective action",
             "2 to 8", "Reviewed by", "Prepared by", "storage"]
PROSE = ("Deviation summary\nOn 03/14/2026 the nurse Katarzyna Wojcik reported that patient Thiago Carvalho "
         "(MRN-4471902, DOB 07/22/1961) missed the Week 4 visit. Dr. Samuel Idowu phoned him at 555-014-2233 and "
         "wrote to thiago.carvalho@clinic.example.net. Lot# A7K3451 was quarantined under DEV-2026-0142.\n"
         "No further action is required.\n")
MUST_PROSE = ["Katarzyna Wojcik", "Thiago Carvalho", "MRN-4471902", "07/22/1961", "Samuel Idowu", "555-014-2233",
              "thiago.carvalho@clinic.example.net", "A7K3451", "DEV-2026-0142", "0142"]
KEEP_PROSE = ["Deviation summary", "missed the Week 4 visit", "was quarantined under", "No further action is required"]


def make(d):
    os.makedirs(d, exist_ok=True)
    from openpyxl import Workbook
    from openpyxl.comments import Comment
    wb = Workbook(); ws = wb.active; ws.title = "Visits"
    ws.append(HEAD)
    for r in ROWS: ws.append(r)
    ws["A2"].comment = Comment("Checked with Dr. Alan Greaves on 02/11/2026", "Alan Greaves")
    wb.properties.creator = "Alan Greaves"; wb.properties.lastModifiedBy = "Alan Greaves"
    wb.save(os.path.join(d, "stress.xlsx"))

    open(os.path.join(d, "stress.tsv.txt"), "w", encoding="utf-8", newline="").write(
        "\r\n".join("\t".join(str(c) for c in r) for r in [HEAD] + ROWS) + "\r\n")
    open(os.path.join(d, "stress.prose.txt"), "w", encoding="utf-8", newline="").write(PROSE)

    from docx import Document
    from docx.oxml import OxmlElement
    from docx.oxml.ns import qn
    doc = Document()
    doc.core_properties.author = "Alan Greaves"; doc.core_properties.last_modified_by = "Alan Greaves"
    doc.core_properties.title = "Deviation Report"
    doc.sections[0].header.paragraphs[0].text = "Prepared by Dr. Alan Greaves"
    doc.sections[0].footer.paragraphs[0].text = "Questions: 555-014-2233"
    doc.add_heading("Deviation Report", 1)
    doc.add_paragraph("Root cause: a temperature excursion in the storage refrigerator (limit 2 to 8 C).")
    doc.add_paragraph("Reviewed by Samuel Idowu and Katarzyna Wojcik.\tSite: 41 Quarry Hill Road, Northfield, VT 05000")
    p = doc.add_paragraph("Contact: ")
    rid = doc.part.relate_to("mailto:alan.greaves@northfield.example.org",
                             "http://schemas.openxmlformats.org/officeDocument/2006/relationships/hyperlink", is_external=True)
    link = OxmlElement("w:hyperlink"); link.set(qn("r:id"), rid)
    r = OxmlElement("w:r"); t = OxmlElement("w:t"); t.text = "alan.greaves@northfield.example.org"; r.append(t); link.append(r)
    p._p.append(link)
    p2 = doc.add_paragraph("Corrective action: retrain staff. ")
    ins = OxmlElement("w:ins"); ins.set(qn("w:id"), "1"); ins.set(qn("w:author"), "Alan Greaves"); ins.set(qn("w:date"), "2026-03-15T10:00:00Z")
    r = OxmlElement("w:r"); t = OxmlElement("w:t"); t.text = "Affected participant SSN 912-34-5678."; r.append(t); ins.append(r); p2._p.append(ins)
    dele = OxmlElement("w:del"); dele.set(qn("w:id"), "2"); dele.set(qn("w:author"), "Alan Greaves"); dele.set(qn("w:date"), "2026-03-15T10:01:00Z")
    r = OxmlElement("w:r"); t = OxmlElement("w:delText"); t.text = " Patient Mrs. Maria Okafor-Lindt was informed."; r.append(t); dele.append(r); p2._p.append(dele)
    # one name split over three runs with different formatting
    p3 = doc.add_paragraph("Approved: Dr. Sam")
    p3.add_run("uel Id").bold = True
    p3.add_run("owu, MD")
    doc.save(os.path.join(d, "stress.docx"))


def raw(path):
    out = []
    with zipfile.ZipFile(path) as z:
        for n in z.namelist():
            if n.endswith((".xml", ".rels")):
                x = z.read(n).decode("utf-8", "replace")
                out.append(re.sub(r"<[^>]+>", "", x)); out.append(" ".join(re.findall(r'="([^"]*)"', x)))
    return "\n".join(out).replace("%40", "@")


def check(d):
    bad = 0
    def report(name, text, must, keep):
        nonlocal bad
        leaks = [s for s in must if s in text]
        lost = [s for s in keep if s not in text]
        bad += len(leaks)
        print(f"== {name}: {len(must)} must-mask, leaks {len(leaks)} | {len(keep)} keep, lost {len(lost)}")
        for s in leaks: print("  LEAK:", s)
        for s in lost: print("  OVER:", s)

    report("stress.docx (all XML, attributes, links)", raw(os.path.join(d, "masked.docx")), MUST_DOCX, KEEP_DOCX)

    must_t = [r[i] for r in ROWS for i in (0, 1, 3, 4, 8)] + [l for _, l in PEOPLE] + ["Alan Greaves"]
    keep_t = HEAD + ["Female", "Male", "Baseline", "Week 4", "Week 12", "Stable", "called about dizziness", "5.7"]
    report("stress.xlsx (all XML)", raw(os.path.join(d, "masked.xlsx")), must_t, keep_t)
    tsv = open(os.path.join(d, "masked.tsv.txt"), encoding="utf-8").read()
    report("stress.tsv (pasted, tab-separated)", tsv, [m for m in must_t if m != "Alan Greaves"], keep_t)
    if tsv.count("\n") != len(ROWS) + 1 or any(l.count("\t") != len(HEAD) - 1 for l in tsv.strip().split("\n")):
        print("  SHAPE: rows or columns changed"); bad += 1
    report("stress.prose (pasted text)", open(os.path.join(d, "masked.prose.txt"), encoding="utf-8").read(), MUST_PROSE, KEEP_PROSE)
    sys.exit(1 if bad else 0)


if __name__ == "__main__":
    (make if sys.argv[1] == "make" else check)(sys.argv[2])
