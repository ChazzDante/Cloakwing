# Sidebar highlighting, format groups and learning (2026-11-17)

Applies to the COM sidebar (Home > Cloakwing > Mask document) in Word and Excel.
Ported from the older `Documents\Cloakwing` project. In this repo the files are
`Sa.Core/Detection/PatternGroups.cs`, `Sa.Core/Decision/LearnedPatterns.cs`, `Sa.Core/Engine/MaskingEngine.cs`,
`Sa.Core/Service/JsonRpcDispatcher.cs`, `Sa.Host/Program.cs` (DPAPI for the memory file) and
`Sa.OfficeAddin/ReviewPane.cs` / `Connect.cs`. `tests/run-all.sh`: all checks pass. On the rules-only
fallback inside Office nothing is remembered (no encryption there).

## What the user sees

- **Groups instead of single items.** Each row is one kind of value: the type, its format
  (`XXXX####`, `##/##/####`) or, for words, the value itself, the count, and the context.
  In a spreadsheet, a column or row of names is one row ("all values" under "Patient Name").
- **Highlights in the document.** After Scan, matches are highlighted: yellow = will be masked,
  grey = kept. Ticking or unticking a row recolours its matches. "Highlight in document" turns it
  off. Clicking a row selects its next match (click again for the one after).
- **Highlights never stay behind.** They are removed on rescan, before the masked copy is made,
  when the sidebar is hidden and when Word/Excel closes, and the document's saved state is put back.
  Checked: no highlight left in the original Word file, no fill left in the Excel file.
- **Learned rows** (green, "(learned)") were pre-selected from the user's earlier choice for the
  same type, format and context.

## How it works

| Piece | File | What it does |
|---|---|---|
| Format groups | `Sa.Core/Detection/PatternGroups.cs` | Letters → X, digits → #. IDs group by type + format; words by type + value; words under a spreadsheet header by type + header. |
| Format spreading | `PatternGroups.Propagate` | One flagged `INCA1234` flags every other `XXXX####` value in the file. Only specific formats spread: 6+ characters, 2+ letters, 3+ digits, no spaces. |
| Context | `PatternGroups.HeaderLookup` | Spreadsheets: the column or row header (whichever holds the labels). Documents: up to three words before the value on the same line. |
| Learning | `Sa.Core/Decision/LearnedPatterns.cs`, `MaskingEngine.RecordGroupFeedback` | On Create masked copy, each group's decision is sent with type, format, context and count. It is remembered exactly (type + format + context) and also given to the random forest with the context as the header, so the header-keyword feature is part of the training example. |
| Storage | `%LOCALAPPDATA%\Cloakwing\learned-patterns.dat` | Encrypted with Windows DPAPI for the current user. Holds formats, headers and preceding words, never the values themselves. |
| Service | `review_open` (`complete`, `groups`, per-detection `group` and `cell`), new `review_feedback`; API version 4 | |
| Sidebar | `Sa.OfficeAddin/ReviewPane.cs`, `Connect.cs` | Word: finds each group's values with Word's Find. Excel: uses the cell address from the engine. |

## Fixes found while testing

- **Tokenizer:** a word it could not fully split became a partial prefix plus `[UNK]`; it now
  becomes one `[UNK]`, as in BERT.
- **Name check dropped digits inside words** (`INCA1234` was seen as `INCA`): digit pieces of a
  kept word are now kept.

## Tested

Word and Excel on synthetic files with `INCA1234`-`INCA1237`: one `XXXX####` row of 4 in each,
"Patient Name" and "DOB" as one row each in Excel, masked copies correct, nothing left in the
originals, and a remembered choice applied after the engine restarted. Self-test 67 of 67.

## Limits and recommended next steps

- **Saving while highlights are on** writes them into the original. Mitigation in place: they are
  cleared on close and before masking. Better: hook Word's `DocumentBeforeSave` and Excel's
  `WorkbookBeforeSave` to clear and restore them around a save.
- **Up to 3,000 matches** are highlighted; Word searches at most 60 different values per group.
- **IDs with no matching rule are not flagged**, so there is nothing to group or spread: in this
  repo `INCA1234`-style test IDs stayed unmasked in Word and Excel. Add the organisation's ID formats
  to the rule pack; once one is flagged, format spreading finds the rest.
- **Context for documents is the preceding three words.** For training, a section heading or table
  column header (both already parsed in `DocxStructuralExtractor`) would be a stronger signal.
- **The random forest only sees context as a yes/no "sensitive keyword in header" feature.** The
  exact-match memory covers repeats; for generalising to new headers, a small text feature
  (hashed header words) would let the forest learn header words beyond the fixed keyword list.
- **No way to forget a learned choice in the UI yet.** Deleting `learned-patterns.dat` resets it.
