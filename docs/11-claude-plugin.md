# Publishing Cloakwing for Claude

Cloakwing reaches Claude two ways, both built by `scripts\build-claude-plugin.ps1`:

| Package | For | Installed with |
|---|---|---|
| `Cloakwing-claude-plugin-<version>.zip` | Claude Code, and Cowork sessions on the PC | the Cloakwing marketplace (below), or **Upload plugin** |
| `Cloakwing-<version>.mcpb` | ordinary Claude Desktop chat | double-click, or drag onto Settings → Extensions |

Both hold only the engine (`Sa.Host.exe`) and the MCP server (`cloakwing-mcp.exe`), self-contained,
under `server\`, with a `vault-guard.on` marker. No installer, no code signing.

## How it behaves

- The MCP server starts the engine the first time it is needed (about 10 to 15 seconds while the
  name model loads) and the engine exits when the server does (`--exit-with <pid>`). Several Claude
  windows share one engine; if its owner closes, the next call starts a new one.
- If the Cloakwing app is installed and its engine is already running, the plugin uses that one.
- Four tools: `mask_text`, `mask_file`, `list_detections`, `get_policy`. No restore tool, and the
  engine refuses restore requests from anything but the Cloakwing app and Word/Excel. The marker
  keeps this on wherever Claude unpacks the files; `SA_ENFORCE_VAULT_GUARD=0` cannot turn it off.
- The plugin also carries the `mask-before-sharing` skill: mask a file with `mask_file` before
  reading it, keep the placeholders, never try to restore.
- Restoring needs the Cloakwing app (Rehydrate tab or the Word/Excel sidebar).
- The plan applies (the `vault-guard.on` marker turns it on): 1,000,000 free tokens per Windows
  user, then a $5/month licence. `licence_status` and `activate_licence` are the two extra tools.
  When the allowance is used, `mask_text`/`mask_file` return the limit message with the plan link
  (`https://api.pantelis.us/cw/`) and the skill tells Claude to stop and relay it, never to read
  the original instead. The count and key live in `plan.dat` in the data folder, shared with the
  app. The engine checks a stored key at `https://api.pantelis.us/cw/licence/check` about once a
  day (the backend is in the `pantelis-backend` repo, `src/cloakwing.ts`).
- If Secure Automation 1.1 is still installed, the plugin leaves its data folder alone and uses a
  fresh `%LOCALAPPDATA%\Cloakwing`.

## Releasing a version

1. `powershell -ExecutionPolicy Bypass -File scripts\build-claude-plugin.ps1 -Version <x.y.z>`
   It also rewrites `.claude-plugin/marketplace.json` with the zip's download address and SHA-256.
2. Upload `installer\out\Cloakwing-claude-plugin-<x.y.z>.zip` and `Cloakwing-<x.y.z>.mcpb` to the
   GitHub release tagged `v<x.y.z>`, **the exact files just built** (a rebuild changes the hash).
3. Publish the release, then commit and push `.claude-plugin/marketplace.json`.
4. Check: `claude plugin marketplace add ChazzDante/Cloakwing`, then
   `claude plugin install cloakwing@cloakwing` and `claude mcp list` (it should say Connected).

The repository has to be public for other people to add the marketplace.

## What users run

```
/plugin marketplace add ChazzDante/Cloakwing
/plugin install cloakwing@cloakwing
```

In Claude Desktop or claude.ai: on the plugins page, **Add → Add marketplace**, enter
`ChazzDante/Cloakwing`, then install Cloakwing. Local tools load in Cowork when the session runs on
the user's PC; chat ignores plugin tools, so chat users install the `.mcpb` instead.

## Why not the official Claude directory (yet)

The directory stops validation when any file in the plugin is 5 MiB or more, or when the
repository is 50 MiB or more archived, and it holds compiled executables for manual review. The name
model (about 100 MB) and the .NET runtime are well past that, and the directory does not allow a
plugin to download its code after install. Getting listed would need a much smaller engine (for
example the rules-only build without the name model, and a framework-dependent runtime) and an
Anthropic reviewer to clear the executables. Until then, the marketplace above is the way to
publish: it installs the same way and needs no review.
