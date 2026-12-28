# Cloakwing

[![License: Apache 2.0](https://img.shields.io/badge/License-Apache_2.0-blue.svg)](LICENSE)
[![Latest release](https://img.shields.io/github/v/release/ChazzDante/Cloakwing)](https://github.com/ChazzDante/Cloakwing/releases/latest)
[![Sponsor](https://img.shields.io/badge/Sponsor-%E2%9D%A4-db61a2?logo=githubsponsors)](https://github.com/sponsors/ChazzDante)

Hide the names, record numbers and other personal details in a document before you paste it into
ChatGPT, Claude or Copilot. Get them back when the answer comes in. All of it happens on your own
computer.

Cloakwing is open source. Your first 1,000,000 tokens of masking are free (roughly 3,000 pages),
and after that it's [$5 a month](https://api.pantelis.us/cw/). No account, no telemetry, and your
documents never leave your PC. The only network call is a once-a-day licence check, and only after
you've subscribed. Details are under [Pricing](#pricing).

![Word with the Cloakwing sidebar open](docs/images/word-3-review.webp)

## Why this exists

AI models are genuinely useful for the boring parts of document work: summarizing a deviation
report, cleaning up a data listing, drafting an analysis plan. The problem is that those documents
are full of things you're not allowed to send anywhere. Patient names, MRNs, dates of birth,
addresses, site numbers.

So people either don't use the tools, or they spend twenty minutes hand-editing a copy and hope
they didn't miss anything. Cloakwing does that editing for you, shows you exactly what it found,
and lets you fix anything it got wrong before a single word leaves the machine.

## What it does

1. **Finds the sensitive stuff.** A rules engine catches structured values (SSNs, phone numbers,
   MRNs, dates, emails, IDs with checksums) and a small BERT model running locally catches names
   the rules can't. In spreadsheets it looks at the column headers too, so a column called "Last
   Name" gets treated like one.
2. **Lets you decide.** Every highlight can be switched on or off. Mask a whole column, keep a row,
   add a word it missed. It remembers what you changed and applies that next time.
3. **Writes a masked copy.** `Dr. Eleanor Vasquez` becomes `[PERSON_1]` everywhere it appears, so
   the model can still follow who's who. If you'd rather have realistic fake values than tags,
   there's a setting for that.
4. **Puts it all back.** Paste the model's answer into the Rehydrate tab, or open the edited file,
   and the real values come back. The mapping lives in an encrypted vault on your PC, locked to
   your Windows account.

It works on Word (`.docx`), Excel (`.xlsx`), CSV/TSV, plain text and Markdown, and on anything you
paste in.

## Getting it

**The easy way:** download the installer from the
**[Cloakwing download page](https://chazzdante.github.io/Cloakwing/)** (or grab the latest
`Cloakwing-x.y.z.msi` from [Releases](https://github.com/ChazzDante/Cloakwing/releases/latest))
and run it. It installs for your
Windows user only, so you don't need admin rights.

Open Cloakwing from the Start menu and click **Enable in Word & Excel**. Restart Word and Excel and
you'll see a **Mask document** button on the Home tab. The [user guide](docs/user-guide.md) walks
through the rest with screenshots.

The installer isn't code-signed yet, so Windows SmartScreen may warn you: click **More info → Run
anyway**, or build it yourself (below) if you'd rather not trust a binary. Each release lists the
SHA-256 of every file so you can check your download. The
**[Code signing policy](CODE_SIGNING_POLICY.md)** says how signing will work once it's set up.

**Just want it inside Claude?** No installer needed. From the same release:

- **Claude Desktop chat:** download `Cloakwing-x.y.z.mcpb` and double-click it, or drag it onto
  Settings → Extensions.
- **Claude Code, or Cowork on your PC:** add this repository as a plugin marketplace and install
  it:

  ```
  /plugin marketplace add ChazzDante/Cloakwing
  /plugin install cloakwing@cloakwing
  ```

  Or download `Cloakwing-claude-plugin-x.y.z.zip` and add it with **Upload plugin**.

Claude then masks a file on your PC before it reads it, and only ever sees the placeholders. To put
the real values back, you still need the app (Rehydrate tab or the sidebar). Build both packages
yourself with `scripts\build-claude-plugin.ps1`; [docs/11-claude-plugin.md](docs/11-claude-plugin.md)
has the details.

**Upgrading from Secure Automation?** Same app, new name. Install over it. Your vault, settings
and sidebar setting carry over, and documents you masked with the old version still restore.

## Ways to use it

| Where | How |
|---|---|
| Word and Excel | The sidebar on the Home tab. Scan, review, write the masked copy, restore later. |
| The app | Open a file or paste text, review, copy the masked version out. |
| File Explorer | Right-click a document → **Review with Cloakwing**, or **Send to → Cloakwing - masked copy**. |
| Command line | `cloakwing mask report.docx`, `cloakwing scan data.csv --values` |
| MCP | `cloakwing-mcp` lets an AI client (Claude Desktop, VS Code, etc.) mask text through Cloakwing. |

## About AI tools and the vault

This part matters, so it's on purpose and it's not configurable in an installed copy.

The vault is where the real values live. Only you can restore them, through the app or the
Word/Excel sidebar. The MCP server can mask but has no restore tool. If any other program asks the
engine to restore something (an AI agent's shell, a script, an MCP client), it gets refused and
the attempt goes in the audit log. The data folder also carries `AGENTS.md`, `CLAUDE.md` and the
usual ignore files telling AI assistants to stay out.

Development builds run from a build folder aren't restricted, so you can test. Set
`SA_ENFORCE_VAULT_GUARD=1` to try the installed behaviour.

## What it won't do

I'd rather be upfront about this than have someone find out the hard way.

- **It can miss things.** No detector is perfect. Unusual name spellings, IDs in odd formats and
  details buried in free text can slip through. Always look over the masked copy before you send it.
- **Masking isn't anonymization.** A 47-year-old in a small town with a rare diagnosis may still
  be identifiable with every name removed. Cloakwing reduces risk. It doesn't make a document
  "de-identified" in any legal sense.
- **It's not a compliance product.** There's a hash-chained audit log and the rule packs are
  hash-locked, but nobody has validated this for GxP or certified it for HIPAA. If you need that,
  you'll need to do your own validation.
- **No PDFs or scanned images yet.** The OCR pieces are in the repo but true PDF redaction isn't
  finished. See [the roadmap](docs/08-roadmap.md).
- **Windows only.** It leans on WPF, COM and DPAPI.

## Building from source

You'll need the .NET 11 SDK on Windows. The test scripts also want Python 3 with `openpyxl` and
`python-docx`, plus Git Bash.

```powershell
dotnet build Cloakwing.slnx -c Release
dotnet run --project src/Sa.App -c Release      # the app; it starts the engine itself
bash tests/run-all.sh                           # every automated check
powershell -ExecutionPolicy Bypass -File scripts\build-installer.ps1   # the MSI
```

The BERT model and Tesseract data are checked in under `models/` and `tessdata/`, so the build
works offline. [RUN.md](RUN.md) has the details: environment variables, test sandboxes, the
installer switches and where everything is kept.

### Finding your way around

The `Sa.` prefix on the projects is left over from the old name. It's only internal.

| Folder | What's in it |
|---|---|
| `src/Sa.Core` | Detection, masking, the decision model, the JSON-RPC dispatcher. No UI, targets netstandard2.0 so the Office add-in can use it. |
| `src/Sa.Documents` | Reading and rewriting Word and Excel files. |
| `src/Sa.Ml` | The local BERT name detector (ONNX Runtime). |
| `src/Sa.Vault` | The SQLCipher vault and its DPAPI-wrapped key. |
| `src/Sa.Host` | The engine process. Talks over a named pipe only your Windows user can open. |
| `src/Sa.App` | The WPF app, the installer integration and the donation bar. |
| `src/Sa.OfficeAddin` | The Word/Excel sidebar (COM add-in, .NET Framework). |
| `src/Sa.Cli`, `src/Sa.Mcp` | `cloakwing` and `cloakwing-mcp`. |
| `rules/` | The rule packs (YAML), each locked by a `.sha256`. |
| `docs/` | Design notes, the threat model and the user guide. |
| `shared/corpus` | Synthetic test documents. Every person and record in them is made up. |

## Contributing

Bug reports and pull requests are welcome. [CONTRIBUTING.md](CONTRIBUTING.md) explains how to run
the tests and what I look for in a PR. If you find a way to get real values out of the vault
without going through the app, please report it privately first. [SECURITY.md](SECURITY.md) says
how.

## Pricing

Every Windows user gets their first 1,000,000 tokens free. A token is about 4 characters of masked
output, so that's around 3,000 pages. Only masking counts: scanning, editing, restoring and the
audit log never do. The count is kept on your computer and never sent anywhere.

After that, unlimited masking is [$5 a month](https://api.pantelis.us/cw/), billed through PayPal
by Pantelis LLC. You can cancel any time and get a full refund within 14 days of any charge.
Your licence key arrives by email. Paste it into the app (**Policy & audit** → **Plan**), or give
it to Claude and ask it to activate your Cloakwing licence. Once a day Cloakwing sends that key to
`api.pantelis.us` to pick up renewals. That's the only thing it sends, and only once you have a
key. The full [terms of sale](https://api.pantelis.us/cw/terms) and
[privacy policy](https://api.pantelis.us/cw/privacy) are on the plan page.

The source is still Apache-2.0. If you build Cloakwing yourself from source, the allowance doesn't
apply.

## Supporting it

Starring the repo and telling a colleague helps. So do bug reports.

## License

[Apache License 2.0](LICENSE), copyright Pantelis LLC (see [NOTICE](legal/NOTICE)). Use it, change it
and ship it, at work or at home, for free. The license also gives you an explicit patent grant.
The bundled pieces (ONNX Runtime, Tesseract, SQLCipher, the BERT model, Open XML
SDK and others) keep their own licenses, listed in
[legal/THIRD-PARTY-NOTICES.md](legal/THIRD-PARTY-NOTICES.md). The privacy policy is in
[legal/PRIVACY-POLICY.md](legal/PRIVACY-POLICY.md). Short version: your documents never leave your
computer, and the only thing the app ever sends is your licence key, once a day, if you subscribe.

Releases: [Code signing policy](CODE_SIGNING_POLICY.md)
