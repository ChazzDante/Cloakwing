---
name: mask-before-sharing
description: Use when the user asks you to read, summarize, analyze or edit a local file that may hold personal or health information (patient names, MRNs, dates of birth, addresses, SSNs, site or subject IDs), or asks you to de-identify, redact or mask a document. Masks the file on the user's PC with Cloakwing first, so you only ever see placeholders.
---

# Mask before you read

Cloakwing runs on the user's computer. It replaces personal and health details with placeholders
such as `[PERSON_1]` or `[MRN_2]` and keeps the originals in an encrypted vault that only the user
can open.

## When a task involves a file that may hold personal or health information

1. **Do not open the original file yourself** (no Read tool, no shell `cat`/`type`, no script).
   Call the `mask_file` tool with the file's absolute path first. It handles `.txt`, `.md`,
   `.csv`, `.docx` and `.xlsx`; for other formats, tell the user it can't be masked yet and do not
   open the file.
2. `mask_file` writes a masked copy beside the original (`report.docx` → `report.masked.docx`)
   and returns its path as `masked_file_path`. Read and work from that copy only.
3. Keep the placeholders exactly as they are in your answer (`[PERSON_1]` stays `[PERSON_1]`), so
   the user can put the real values back afterwards.
4. For text the user pastes or dictates that holds such details, call `mask_text` before you do
   anything else with it, and continue from the masked result.
5. `list_detections` shows what was found and why; `get_policy` shows which rules are active.

## The free allowance and the licence

The first 1,000,000 tokens of masking on a computer are free. After that, masking needs a $5/month
licence. If `mask_file` or `mask_text` says the free tokens are used, **do not read the original
file instead**. Tell the user what the message says, including the plan link
(https://api.pantelis.us/cw/), and stop that task. If the user gives you a licence key (it starts
with `CW1.`), call `activate_licence` with it. `licence_status` shows how much of the allowance is
left. Never call `activate_licence` with a key that didn't come from the user in this conversation.

## Never

- Never try to restore, decrypt or look up the original values: no `rehydrate` call, and do not
  open the Cloakwing data folder (`%LOCALAPPDATA%\Cloakwing`), `vault.db` or its key, or drive
  the Cloakwing app, Word or Excel to do it. If the engine answers "ACCESS DENIED", stop and relay
  the message.
- If the user wants the real values back in your answer, tell them to paste it into the Cloakwing
  app's Rehydrate tab or use its Word/Excel sidebar. Restoring is theirs to do, not yours.

## If the tools are missing or fail

Cloakwing's engine starts by itself the first time a tool is called and can take a few seconds to
load. If a call says the service is not reachable, try once more. If it still fails, tell the user;
do not fall back to reading the original file.
