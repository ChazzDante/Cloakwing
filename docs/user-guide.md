# Cloakwing — User Guide

Hide names, IDs, dates and other personal details in a document before you share it with an AI
model, then put them back afterwards. Everything stays on your computer: nothing is uploaded and
there is no account.

Each step says which button to press. The **orange numbers** on the pictures show where it is.

- [Set up once](#set-up-once-add-the-sidebar-to-word-and-excel)
- [Mask a Word document](#mask-a-word-document)
- [Mask an Excel workbook](#mask-an-excel-workbook)
- [Mask pasted text](#mask-pasted-text)
- [Get the real values back](#get-the-real-values-back)
- [Buttons at a glance](#buttons-at-a-glance)
- [Pricing: 1,000,000 tokens free, then $5 a month](#pricing-1000000-tokens-free-then-5-a-month)
- [Settings, privacy and limits](#settings-privacy-and-limits)

---

## Set up once: add the sidebar to Word and Excel

1. **Open the Cloakwing app** (Start menu) and click **Enable in Word & Excel** ①.

   ![The app with the Enable in Word & Excel button marked 1](images/app-1-enable.webp)

2. **Close Word and Excel, then open them again.** A **Mask document** button now appears on the
   **Home** tab, at the right.

   No orange box? Click the **Policy & audit** tab ①, then **Turn the sidebar on** ②.

   ![Policy & audit tab with Turn the sidebar on marked](images/app-1b-policy.webp)

---

## Mask a Word document

Your original file is never changed. You get a new copy with the personal details replaced.

1. **Open the document in Word and click Mask document** ① on the **Home** tab. The sidebar opens
   on the right. Save the document first if it is new.

   ![Word Home tab with Mask document marked 1](images/word-1-open-sidebar.webp)

2. **Click Scan this document** ①. It takes a few seconds.

   ![The sidebar with Scan this document marked 1](images/word-2-scan.webp)

3. **Check what will be hidden, then click Create masked copy** ①. Everything highlighted yellow
   will be hidden. Untick a row in the list to keep those values; click a row to jump to it.

   ![Values highlighted yellow; Create masked copy marked 1](images/word-3-review.webp)

   **Read the document once before you share it.** The scan can miss things, such as insurance
   member numbers or internal code names. Use step 4 to hide them.

4. **Optional: hide more, or hide less.**
   - ① Click **Edit masks** (it changes to **Done editing**).
   - ② Select something in the document (a word, a sentence, a table column) and click **Mask it**.
     A single word or number is hidden everywhere it appears.
   - ③ Or click **Don't mask it** to keep what you selected. It turns grey.

   ![Edit masks: Done editing 1, Mask it 2, Don't mask it 3](images/word-4-edit-masks.webp)

   **It learns from your edits.** When you click **Create masked copy**, Cloakwing
   remembers what you masked or kept by hand: where it was (the column header, or the label just
   before it, such as *PI Institution*) and how it was written (for example, letters then digits
   like `INBA109203`). The next similar document starts with the same choices, including values
   the scan would not have found. Only places and formats are remembered, never the values.

5. **Share the masked copy.** It opens by itself, sits next to your original and its name ends in
   `.masked.docx`. Hidden values now read `[ORG_1]`, `[PERSON_2]` and so on.

   ![The masked copy with placeholders](images/word-5-masked-copy.webp)

---

## Mask an Excel workbook

The buttons are the same as in Word. Values are grouped by column, and column headings are never
hidden.

1. **Click Mask document, then Scan this document.** Every cell that will be hidden turns yellow,
   on every sheet.

   ![Excel after a scan](images/excel-1-scan.webp)

2. **To keep a whole column:** ① click **Edit masks**, ② click the column's letter at the top of
   the sheet, ③ click **Don't mask it**. The column turns grey. (**Mask it** hides a column instead.)

   ![Column D kept: Done editing 1, column letter 2, Don't mask it 3](images/excel-2-column.webp)

3. **Click Create masked copy.** The copy opens as `<name>.masked.xlsx`; hidden values are named
   after their column, for example `[DATE_OF_BIRTH_1]`.

---

## Mask pasted text

For emails, notes and anything that isn't a Word or Excel file. This happens in the app.

1. **Copy your text, then click Paste from clipboard ① and Review pasted text ②** on the app's
   **Mask** tab.

   ![Paste from clipboard 1, Review pasted text 2](images/app-3-paste.webp)

2. **Check the highlights, hide anything missed, then click Copy masked text.**
   - ① Look for anything personal that isn't highlighted. Here the insurance member ID
     `QHP 22817-04` was missed: **select it with the mouse** to hide it everywhere.
   - ② Or type it in the box and click **Add rule**. Click a highlight to switch it between hidden
     and kept.
   - ③ Click **Copy masked text** and paste it into your AI tool.

   ![The missed member ID 1, Add rule 2, Copy masked text 3](images/app-4-review.webp)

   A single member, record or account number can be traced back to a person even when every name is
   hidden, and once text is shared you can't take it back.

---

## Get the real values back

### From an AI tool's answer

1. ① Click the **Rehydrate** tab, ② click **Paste**, ③ click **Restore original values**, then
   ④ **Copy** the restored answer.

   ![Rehydrate 1, Paste 2, Restore original values 3, Copy 4](images/app-5-rehydrate.webp)

### From a masked Word or Excel file

1. **Open the masked file and click Restore original values (masked copy)** ①, the link at the
   very bottom of the sidebar. It also works on a version an AI tool or a colleague edited.

   ![The restore link marked 1](images/word-6-restore.webp)

2. **The restored copy opens.** Its name ends in `.restored.docx` (or `.xlsx`). Keep it on your
   computer: it contains the real values.

   ![The restored copy](images/word-7-restored.webp)

From the app instead: click the **Rehydrate** tab ①, then **Restore Word / Excel file** ② and pick
the file (or drag the file onto the tab).

![Rehydrate 1, Restore Word / Excel file 2](images/app-6-restore-file.webp)

The app finds the right masking session from the placeholders by itself. Choose one in the
**Session** list only if it picks the wrong one.

---

## Buttons at a glance

| Button | Where | What it does |
|---|---|---|
| **Mask document** | Word/Excel, Home tab | Opens or closes the sidebar |
| **Scan this document** | Sidebar, top | Finds and highlights what to hide |
| **Edit masks** | Sidebar | Hide more (**Mask it**) or less (**Don't mask it**) |
| **Mask all like it…** | Sidebar, after Edit masks | Hides every value written the same way, such as every ID like INCA1234 |
| **Create masked copy** | Sidebar, bottom | Writes and opens the `.masked` copy |
| **Restore original values (masked copy)** | Sidebar, very bottom | Writes and opens the `.restored` copy |
| **Choose file** | App, Mask tab | Opens a Word or Excel file with the sidebar ready |
| **Review pasted text** | App, Mask tab | Checks text you pasted |
| **Restore original values** | App, Rehydrate tab | Puts the real values back into an AI answer |

Keyboard: **Ctrl+O** opens a document; **Ctrl+S** and **Ctrl+Shift+S** save while reviewing text.

---

## Pricing: 1,000,000 tokens free, then $5 a month

Every feature works from the start. Your first 1,000,000 tokens of masking on this computer are
free. A token is about 4 characters of masked output, so that's roughly 3,000 pages. Scanning,
editing, restoring and the audit log are never counted. **Policy & audit** → **Plan** shows how
much you've used. The count stays on your computer.

When the allowance is used up, Cloakwing stops making masked copies and offers the
[plan page](https://api.pantelis.us/cw/). Unlimited masking is $5 a month through PayPal. Cancel
any time, and get a full refund within 14 days of any charge. Your licence key arrives by email:
paste it under **Plan** and press **Activate**. Once a day Cloakwing sends the key, and nothing
else, to `api.pantelis.us` so renewals carry on by themselves. If you're offline, a key keeps
working for 7 days past its paid date. Lost the email? [Find your licence](https://api.pantelis.us/cw/find).

### Supporting it

The strip along the bottom of the window has a **Donate** button, and so does **Policy & audit** →
**Support Cloakwing**. Donating is optional and changes nothing in the app. If you'd rather not
see the strip, click **Not now** and it stays hidden for two months.

Found a bug, or want something added? Open an issue on
[GitHub](https://github.com/ChazzDante/Cloakwing/issues).

---

## Settings, privacy and limits

**Policy & audit tab:** theme, the Word/Excel sidebar on or off, and **Add to File Explorer**,
which adds **Review with Cloakwing** to the right-click menu of Word, Excel, CSV and text
files. From the command line: `Cloakwing.exe --register` (or `--unregister`).

**Privacy:** nothing is uploaded and there is no telemetry. The real values are kept in an
encrypted vault in `%LOCALAPPDATA%\Cloakwing`, protected by Windows for your account, so
they can be put back later. Your sidebar choices are remembered in `learned-patterns.dat` in the
same folder (delete it to start over). Full policy:
https://github.com/ChazzDante/Cloakwing/blob/master/legal/PRIVACY-POLICY.md

**AI tools can't get the real values back.** Only you can restore them, in the app or the
Word/Excel sidebar. In an installed copy, any other program asking the engine to restore (AI
assistants, AI coding tools, anything connected through the MCP server, scripts) is refused and the
attempt is written to the audit log. The data folder also carries `AGENTS.md`, `CLAUDE.md` and the
AI tools' ignore files, telling AI assistants not to open it.

**Limits:**
- Hiding details lowers the chance of identifying someone but doesn't remove it; a mix of age,
  place and a rare condition can still point to one person. Always check before sharing.
- Detection can miss values, especially unusual names and IDs without a label.
- PDF files, scanned images and handwriting are not covered yet.
- If the engine isn't running, the sidebar scans with rules only and shows a yellow banner. Open
  the app once and scan again. Copies masked that way can't be restored.

Disclaimers and third-party licences: **Policy & audit** → **Open the legal folder**.
