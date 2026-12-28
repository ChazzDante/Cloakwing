# Release signing with SignPath Foundation (maintainer setup)

> **Status:** not set up, and releases are currently unsigned. The release workflow runs only when
> started by hand (Actions → Release → Run workflow) and always drafts the release; nothing is
> signed until the SignPath secret below exists. Microsoft Azure signing was removed on purpose.

Cloakwing releases are signed for free through the SignPath Foundation open-source program. This
page is the one-time setup and the per-release routine. The public-facing rules are in
[CODE_SIGNING_POLICY.md](../CODE_SIGNING_POLICY.md).

How it fits together:

```
git push tag vX.Y.Z, then Actions → Release → Run workflow from that tag
  → .github/workflows/release.yml builds Cloakwing-X.Y.Z.msi on a GitHub Windows runner
  → uploads it as a workflow artifact (Cloakwing.msi)
  → SignPath checks it came from this repo, signs our EXEs/DLLs inside it, then the MSI
       (rules: .signpath/artifact-configuration.xml)   ← you approve this by hand
  → workflow checks the signature and drafts a GitHub release with the MSI and its SHA-256
  → you publish the draft
```

## One-time setup

### 1. Before applying

| Step | Link |
|---|---|
| Turn on two-factor authentication on GitHub (SignPath requires it for every team member). | https://github.com/settings/security |
| Make the repository public (SignPath only signs code anyone can check). Scan the history for secrets first. | https://github.com/ChazzDante/Cloakwing/settings (Danger Zone → Change visibility) |
| Publish at least one release (SignPath requires that the project is "already released in the form to be signed"). v2.0.0 already is. | https://github.com/ChazzDante/Cloakwing/releases |
| Read the conditions once. | https://signpath.org/terms |

### 2. Apply

Apply at **https://signpath.org/apply**. Useful answers:

- **Project:** Cloakwing, https://github.com/ChazzDante/Cloakwing
- **License:** Apache-2.0 (OSI approved, no dual licensing, no proprietary components)
- **What it does:** Windows app and Word/Excel add-in that masks personal and health information
  in documents locally before they're pasted into AI tools, and restores it afterwards. No
  network access.
- **Build system:** GitHub Actions, GitHub-hosted `windows-latest` runner,
  `.github/workflows/release.yml`
- **Artifact:** one per-user MSI (`Cloakwing-x.y.z.msi`), WiX 5
- **Code signing policy:** https://github.com/ChazzDante/Cloakwing/blob/main/CODE_SIGNING_POLICY.md

The Foundation reviews projects by hand, so expect a wait.

### 3. In SignPath, once approved

Sign in at https://app.signpath.io. Names in **bold** are what the workflow expects by default.

1. **Project** slug **`cloakwing`** (SignPath may create it for you). Its repository URL is
   `https://github.com/ChazzDante/Cloakwing`.
2. **Trusted build system:** link the predefined **GitHub.com** trusted build system to the project.
   Docs: https://docs.signpath.io/trusted-build-systems/github
3. **Artifact configuration** slug **`installer`**: paste the contents of
   [`.signpath/artifact-configuration.xml`](../.signpath/artifact-configuration.xml) and save. Set it
   as the project default. Reference: https://docs.signpath.io/artifact-configuration/reference
4. **Signing policy** slug **`release-signing`** (uses the SignPath Foundation certificate):
   - **Approvers:** you. Every request then waits for your click.
   - **Submitters:** the CI user from the next step.
   - **Origin verification / policy:** allow builds from tags `refs/tags/v*` only.
5. **CI user:** Users → add a CI user (e.g. `github-actions`), create an **API token**, copy it.
   Add this user as a submitter on `release-signing`.
6. Note your **Organization ID** (shown in the organization settings / URL).

### 4. In GitHub

| What | Where |
|---|---|
| Secret `SIGNPATH_API_TOKEN` = the CI user's API token | https://github.com/ChazzDante/Cloakwing/settings/secrets/actions |
| Variable `SIGNPATH_ORGANIZATION_ID` = your SignPath organization ID | https://github.com/ChazzDante/Cloakwing/settings/variables/actions |
| Optional variables if you used different slugs: `SIGNPATH_PROJECT_SLUG`, `SIGNPATH_SIGNING_POLICY_SLUG`, `SIGNPATH_ARTIFACT_CONFIGURATION_SLUG` | same page |
| Optional: protect release tags so only you can create `v*` tags (Rulesets → New tag ruleset) | https://github.com/ChazzDante/Cloakwing/settings/rules |

### 5. Donations (GitHub Sponsors)

`.github/FUNDING.yml` already points at `ChazzDante`, and the README, release notes and the app's
donate button all link to https://github.com/sponsors/ChazzDante.

| What | Where |
|---|---|
| Check the Sponsors profile is live (shows a **Sponsor** button, tiers, payout set up) | https://github.com/sponsors/ChazzDante/dashboard |
| Turn on the **Sponsor** button on the repo: Settings → General → Features → tick **Sponsorships** | https://github.com/ChazzDante/Cloakwing/settings |
| GitHub's setup guide | https://docs.github.com/en/sponsors/receiving-sponsorships-through-github-sponsors/setting-up-github-sponsors-for-your-personal-account |

## Every release

1. Bump nothing by hand; the tag sets the version. From an up-to-date `main`:
   ```
   git tag v2.0.1
   git push origin v2.0.1
   ```
   Then Actions → Release → **Run workflow**, pick the tag under *Use workflow from*, and type
   the version. Pushing the tag alone does not start it.
2. SignPath emails you. Open the signing request, check it came from the right tag and commit,
   click **Approve**.
3. The workflow finishes and drafts the release. Open
   https://github.com/ChazzDante/Cloakwing/releases, check the notes and click **Publish release**.

## If signing fails

- **"No file matches" / "too many matches":** the SignPath request page lists the files it found.
  Adjust the `include` patterns in `.signpath/artifact-configuration.xml`, paste the new version
  into SignPath, and run the workflow again.
- **Metadata mismatch (product name or version):** every Cloakwing EXE/DLL must report product
  name `Cloakwing` and product version exactly `x.y.z`. Both come from
  `src/Directory.Build.props` and the `-Version` the workflow passes in.
- **Timeout:** the workflow waits up to 4 hours for your approval. Re-run the job if it expired.

## Microsoft Store

The Store needs every file signed, including third-party DLLs, which SignPath Foundation won't
sign for us. For a Store submission sign with your own OV or EV certificate as described in
[07-microsoft-store-submission.md](07-microsoft-store-submission.md).
