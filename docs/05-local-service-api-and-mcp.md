# 6. Local Service API & MCP Tool Schemas

The core engine is exposed through a **local service** (named pipe + localhost HTTP). Every
integration is a thin client of that service.

---

## 1. Transport & auth

| Channel | Endpoint | Auth | Use |
|---------|----------|------|-----|
| Named pipe | `\\.\pipe\Cloakwing.{SID}` | Impersonation + per-session token in first message | Same-user local clients (UI, Office add-in, CLI, Explorer, clipboard). |
| HTTP | `http://127.0.0.1:{ephemeral}` | `Authorization: Bearer <per-session token>` | Local LLM proxy (needs a URL); any HTTP-capable client. |

- HTTP is bound to `127.0.0.1` only; the port is ephemeral; the token is per-session, random, and
  revoked on service restart.
- The service runs in the **user's session** (spawned on demand) — not a SYSTEM service — so it
  inherits the user's DPAPI scope and Windows auth identity.
- Every call is audited (caller identity, tool, session id, timestamps, result hash).

---

## 2. Canonical request/response envelope (HTTP)

```jsonc
// Request
{ "jsonrpc": "2.0", "id": 1, "method": "mask_text", "params": { ... } }

// Response (success)
{ "jsonrpc": "2.0", "id": 1, "result": { ... } }

// Response (error)
{ "jsonrpc": "2.0", "id": 1, "error": { "code": -32000, "message": "redaction leak detected", "data": {} } }
```

Named pipe uses the same JSON-RPC 2.0 messages framed by length prefix.

---

## 3. API methods

### `mask_text`

```jsonc
// params
{
  "text": "Patient Jane Doe (MRN: AB1234567) received 40mg on 2024-03-01.",
  "policy": "default-hipaa",           // policy name (or "prompt" to derive)
  "session_id": null,                   // null => new session
  "auto_approve_rules": true,           // rule-only, high-confidence hits
  "mask_style": "token"                 // "token" | "realistic"
}
// result
{
  "masked_text": "Patient [PERSON_A] (MRN: [MRN_1]) received 40mg on [DATE_1].",
  "session_id": "ses_01HZ...",
  "detections": [
    { "type": "PERSON", "start": 8, "end": 16, "source": "bert_lite", "confidence": 0.91, "needs_review": true, "approved": false },
    { "type": "MRN",    "start": 23, "end": 32, "source": "rules",     "confidence": 0.97, "needs_review": false, "approved": true }
  ]
}
```

### `mask_file`

```jsonc
// params
{ "path": "C:\\docs\\report.docx", "policy": "default-hipaa", "session_id": null,
  "output_dir": null, "include_text_extract": true, "auto_approve_rules": true }
// result (text formats)
{ "masked_file_path": "C:\\docs\\report.masked.docx", "session_id": "ses_...",
  "text_extract": "masked plain-text for LLM hand-off", "detections": [...] }
// result (PDF/image)
{ "masked_file_path": "C:\\docs\\scan.redacted.pdf",   // destructive redaction
  "session_id": "ses_...", "text_extract": "optional pseudonymized extract", 
  "redaction_verified": true, "detections": [...] }
```

### `rehydrate`

```jsonc
// params
{ "text": "Patient [PERSON_A] (MRN: [MRN_1]) ...", "session_id": "ses_..." }
// result
{ "original_text": "Patient Jane Doe (MRN: AB1234567) ...", "local_only": true }
```

- `local_only: true` is a contract: the client must render it locally and **must not** return it to a
  remote model context. The MCP layer and proxy enforce this structurally (see §5).

### `list_detections`

```jsonc
// params
{ "session_id": "ses_..." }
// result
{ "detections": [ { "type": "...", "start": 0, "end": 0, "source": "rules|bert_lite|ocr",
                    "ocr_confidence": 0.0|null, "confidence": 0.0, "approved": false,
                    "value_hash": "sha256:..." } ] }
```

### `get_policy`

```jsonc
// params
{ "policy": "default-hipaa" }
// result
{ "policy": { "name": "default-hipaa", "version": "1.4.0", "fingerprint": "sha256:...",
              "auto_approve_rules": true, "mask_style": "token", "expiry_days": 30 } }
```

### Additional internal methods

`create_session`, `approve_detections`, `reject_detections`, `get_audit_log`,
`export_audit_log` (masked), `scan` (detect-only + report), `list_policies`, `shutdown`.

---

## 4. MCP tool schemas (server: `cloakwing-mcp`)

The MCP server is a thin client over the same service. Tool schemas (MCP `tools/list` JSON Schema):

```jsonc
{ "name": "mask_text",
  "description": "Mask sensitive entities in text. Returns masked text and a session id for later rehydration.",
  "inputSchema": {
    "type": "object",
    "properties": {
      "text":   { "type": "string", "description": "Text to mask." },
      "policy": { "type": "string", "description": "Policy name (default: default-hipaa)." },
      "mask_style": { "type": "string", "enum": ["token","realistic"], "description": "Placeholder style." }
    },
    "required": ["text"]
  } },

{ "name": "mask_file",
  "description": "Mask/redact a local file. PDFs/images are destructively redacted; documents return a masked copy plus an optional pseudonymized text extract.",
  "inputSchema": {
    "type": "object",
    "properties": {
      "path": { "type": "string", "description": "Absolute path to the file." },
      "policy": { "type": "string" },
      "include_text_extract": { "type": "boolean", "default": true }
    },
    "required": ["path"]
  } },

{ "name": "rehydrate",
  "description": "Restore original values in a masked text. LOCAL DISPLAY ONLY — do not send the result to any remote model.",
  "inputSchema": {
    "type": "object",
    "properties": {
      "text": { "type": "string" },
      "session_id": { "type": "string" }
    },
    "required": ["text","session_id"]
  } },

{ "name": "list_detections",
  "description": "List detections for a session, including source layer (rules/bert_lite/ocr) and OCR confidence.",
  "inputSchema": {
    "type": "object",
    "properties": { "session_id": { "type": "string" } },
    "required": ["session_id"]
  } },

{ "name": "get_policy",
  "description": "Return the active policy definition and its version/fingerprint.",
  "inputSchema": {
    "type": "object",
    "properties": { "policy": { "type": "string" } }
  } }
```

---

## 5. Security note: preventing rehydration leaks into remote context

Three structural controls, not just documentation:

1. **`rehydrate` result carries `local_only: true`** and the service logs a distinct audit event
   `rehydrate_display`.
2. **MCP layer**: `rehydrate` is exposed only as a tool whose return value the MCP client renders;
   the MCP server does not offer any path that feeds a `rehydrate` output back into a `mask_*` or
   forwarded request. It is the user's responsibility to not copy it into the model prompt — made
   explicit in the tool description.
3. **Local LLM proxy**: the proxy **never rehydrates in the outbound request path**. It masks on the
   way out and rehydrates only on the **response** path, replacing placeholders in the returned body
   before delivering to the local caller. Rehydrated text is therefore never forwarded upstream.

---

## 6. Error codes

| Code | Meaning |
|------|---------|
| `-32000` | Redaction leak detected (export failed closed). |
| `-32001` | Page/session requires review; cannot auto-approve. |
| `-32002` | Policy/model/config fingerprint mismatch. |
| `-32003` | Vault unavailable (key/DPAPI error). |
| `-32004` | Session not found / expired. |
| `-32602` | Invalid params. |
