# Cloakwing for Claude

Cloakwing hides the names, record numbers, dates of birth and other personal and health details in
your files before Claude reads them. Masking runs entirely on your Windows PC; nothing is sent
anywhere. Claude only ever sees placeholders such as `[PERSON_1]`, and the real values stay in an
encrypted vault that only you can open.

## Install

In Claude Code:

```
/plugin marketplace add ChazzDante/Cloakwing
/plugin install cloakwing@cloakwing
```

Then ask Claude to summarize a document. It masks the file first and works from the masked copy.

## What's inside

- **An MCP server** (`server/cloakwing-mcp.exe`) with four tools:
  - `mask_file` writes a masked copy of a `.txt`, `.md`, `.csv`, `.docx` or `.xlsx` file;
  - `mask_text` masks text;
  - `list_detections` and `get_policy` explain what was found and why.
- **A skill**, `mask-before-sharing`, that tells Claude to mask a file before reading it.

The server starts Cloakwing's engine by itself and stops it when Claude closes. No installer, no
account, no network.

## Getting the real values back

AI tools can never restore the originals: the restore tool isn't offered, and the engine refuses
anyone but you. To put the real values back into Claude's answer, install the
[Cloakwing app](https://github.com/ChazzDante/Cloakwing/releases/latest) and paste the answer into
its Rehydrate tab, or use its Word/Excel sidebar.

## Requirements

Windows 10 or 11, 64-bit. Local tools work in Claude Code and in Cowork sessions on your
computer. For ordinary Claude Desktop chat, install the `.mcpb` extension from the same release
instead.

Free and open source under the Apache License 2.0. Source:
https://github.com/ChazzDante/Cloakwing
