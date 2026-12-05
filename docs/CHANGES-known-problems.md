# Fixes for the known problems (2026-11-15)

Each of the seven problems listed in `STATUS.md` on 2026-11-15, what was changed, and what was
measured afterwards. Test files were synthetic. Self-test: 67 of 67 pass.

## Summary

| # | Problem | State | Before | After |
|---|---|---|---|---|
| 1 | Names only detected at the start of a file | Fixed, with a time limit | First ~200 words | Whole file, up to 12 s of checking |
| 2 | Large files slow to open | Improved | 2 MB CSV: 22 s, no names past row 5 | 2 MB CSV: 13 s, names included |
| 3 | Large files slow to save | Fixed | Quadratic; minutes at 2 MB | 2 MB CSV: 0.4 s |
| 4 | Preview cut off at 1,500 lines / 250 rows | Fixed | Rest not reviewable | Previous / Next paging |
| 5 | Rules matched digits inside IDs | Fixed for ZIP and lot number | `IMX-24-00931` → ZIP | Not matched |
| 6 | Realistic dates were a stub | Fixed | Fell back to a token | Shifted date, same format |
| 7 | Audit entries held original values | Fixed | Values in memory | Types and offsets only |

## 1. Name detection now reads the whole file

- **Where:** `Detection/Nlp/BertNerDetector.cs`, `WordPieceTokenizer.cs`.
- **Change:** the model reads 256 tokens at a time, so the text is now fed in consecutive windows,
  cut at line breaks so a name is not split. Numbers and symbols are dropped before the model sees
  the text; in CSV and spreadsheets they are most of the content and carry no name information.
- **Time limit:** one run stops after 12 seconds (`BertNerDetector.Budget`). When that happens the
  app shows a message saying what share of the file was checked and to use column or keyword rules
  for the rest.
- **Measured:** 10 KB note: 0 names found before, 120 after, in 0.5 s. 195 KB CSV: fully checked
  in 6 s. 511 KB note: 54% checked. 2 MB CSV: 22% checked.
- **Side effect:** names are also more complete ("John Q. Smith" instead of "John Q").

## 2. Opening large files

- **Where:** `Detection/Resolver.cs`.
- **Change:** building the evidence list scanned every hit for every detection. It now jumps to
  the first hit that can overlap (running maximum plus binary search).
- **What still costs time:** name detection (item 1). Opening is as slow as the name check, capped
  at about 13 s for any size.

## 3. Saving large files

- **Where:** `Masking/Pseudonymizer.cs`, `IVault.cs`, `SqlCipherVault.cs`, `InMemoryVault.cs`,
  `Document/ReviewDocument.cs`, `Engine/MaskingEngine.cs`.
- **Change:** the masked text is built in one left-to-right pass; a session's mappings are loaded
  once (`IVault.ListMappings`); new mappings are written in one transaction (`IVault.BeginBatch`).
- **Measured:** 2 MB CSV with 57,000 masked values saves in 0.4 s; saving it again takes 0.3 s and
  reuses the same placeholders.
- **Behaviour change:** placeholders are now numbered from the top of the document, so the first
  SSN is `[SSN_1]`. Before, numbering ran from the bottom.

## 4. Long documents can be reviewed in full

- **Where:** `App/Views/MaskView.Document.cs`, `MaskView.xaml`.
- **Change:** text longer than 1,500 lines and sheets longer than 250 rows show Previous / Next
  buttons with a position such as "Rows 251-500 of 2,001". Rules always applied to the whole file;
  now every part can also be seen and toggled.
- **Checked:** a 2,000-row CSV opened in about 7 s and paged correctly.

## 5. Rules no longer match inside hyphenated IDs

- **Where:** `rules/phipii.yaml` (ZIP), `rules/gxp.yaml` (lot number).
- **Change:** a match may not touch a letter, digit or hyphen on either side, and a lot number must
  contain a digit.
- **Not changed:** `DEV-2026-0142` is still matched only as `DEV-2026`. That rule's pattern needs
  its own fix.

## 6. Realistic dates

- **Where:** `Masking/RealisticValueGenerator.cs`.
- **Change:** dates in 15 common formats are moved back by a fixed number of days and written in
  the format they came in (`03/14/2026` → `07/04/2025`). The offset is the same for every date on
  one Windows account, so the time between two dates is preserved.
- **Limit:** a date in any other format still gets a token.

## 7. Audit entries

- **Where:** `Engine/MaskingEngine.cs`.
- **Change:** `mask_text` and `mask_file` entries record type, offsets and the review flag, not
  the original value. Reviewed saves record a count per type.

## 8. Background name check (added later the same day)

- **Where:** `BertNerDetector.DetectFrom`, `MaskingEngine.AnalyzeNames`, service method
  `review_names` (API version 3), `App/Views/MaskView.xaml.cs` (`FinishNameCheckAsync`),
  `App/Review/ReviewModel.cs` (`AddDetections`), `OfficeAddIn/ReviewPane.cs`.
- **Change:** opening a file now checks names for one second only. The app then finishes the check
  in two-second steps while the user reviews; names appear as they are found and the toolbar shows
  the progress, ending with "Name check complete". There is no 12-second cut-off any more for
  reviewed files, so every file is checked in full.
- **Rule:** a name found later never replaces something already on screen; overlaps are dropped.
- **Saving early:** allowed. The result card says the check was still running and to save again
  when it finishes.
- **Office sidebar:** Scan waits until the whole file is checked, showing a percentage.
- **Page size:** text is paged at 400 lines (was 1,500) so the first screen and each update draw
  quickly.
- **Measured (engine):** open 0.6 s at 10 KB, 1.2 s at 195 KB, 1.3 s at 511 KB, 2.0 s at 2 MB.
  Background check to completion: 4 s, 19 s and 54 s for the last three.
- **Measured (app, 511 KB note):** first screen after 3.4 s including program start; check
  complete after 28 s. 2 MB CSV: check complete after 77 s.
- **Sidebar retested** in Word and Excel on the two small sample files (8 and 19 items masked).

## Still open

- The MCP tools `mask_text` and `mask_file` do not use the background check; they still stop after
  12 seconds of name detection on a very large input.
- Each background step redraws the page, which can be felt on pages with thousands of highlights.
- The `DEV-2026-0142` style pattern (item 5).
