# Release signing (maintainer setup)

Releases are signed with **Microsoft Azure Artifact Signing** (formerly Trusted Signing). SignPath
Foundation is kept as an alternative further down. The public-facing rules are in
[CODE_SIGNING_POLICY.md](../CODE_SIGNING_POLICY.md).

```
git push tag vX.Y.Z
  → .github/workflows/release.yml builds the files on a GitHub Windows runner
  → signs in to Azure with OIDC (no stored secret), as the "release" environment
  → Azure signs Cloakwing's own EXEs/DLLs, WiX packages them, Azure signs the MSI
  → the workflow checks every signature and publishes the release with the MSI and its SHA-256
  → the download page (site/, GitHub Pages) links the latest release's MSI automatically
```

## Azure Artifact Signing: one-time setup

You do these in the Azure portal (https://portal.azure.com) while signed in to your own account.
Names in **bold** are suggestions; anything works as long as the GitHub variables match.
Azure renames things now and then: "Trusted Signing" and "Artifact Signing" are the same service.

### 1. Signing account

1. **Subscriptions** → your subscription → **Resource providers** → find `Microsoft.CodeSigning`
   → **Register**.
2. Search the portal for **Artifact Signing** (or **Trusted Signing**) → **Create**.
   - Resource group: new, **cloakwing-signing**.
   - Account name: **cloakwing** (this is `AZURE_SIGNING_ACCOUNT`).
   - Region: the one nearest you. Its endpoint is `AZURE_SIGNING_ENDPOINT`, shown on the account's
     **Overview** page as *Account URI*, e.g. `https://eus.codesigning.azure.net/` (East US).
   - Pricing tier: **Basic** is plenty for this project. Check the current price on the page.

### 2. Identity validation (Microsoft checks who you are; takes from hours to several days)

1. On the signing account → **Access control (IAM)** → **Add role assignment** → role
   **Artifact Signing Identity Verifier** (older name *Trusted Signing Identity Verifier*) →
   assign it to yourself.
2. Signing account → **Identity validations** → **New identity** → **Public**.
   - **Organization** if you sign as a company (e.g. Pantelis LLC; needs its legal details and
     often a business registration number), or **Individual developer** if offered in your country.
   - The validated name is what Windows shows as the publisher, so pick the one you want users
     to see.
3. Wait for the status to become **Completed**. Microsoft may email you for documents.

### 3. Certificate profile

Signing account → **Certificate profiles** → **Create** → **Public Trust** → name **cloakwing-release**
(this is `AZURE_SIGNING_PROFILE`) → choose the completed identity validation.

### 4. Let GitHub sign, without a password

1. **Microsoft Entra ID** → **App registrations** → **New registration** → name
   **cloakwing-release-signing** → single tenant → **Register**. On its Overview page copy the
   **Application (client) ID** (`AZURE_CLIENT_ID`) and **Directory (tenant) ID** (`AZURE_TENANT_ID`).
2. That app → **Certificates & secrets** → **Federated credentials** → **Add credential** →
   scenario **GitHub Actions deploying Azure resources**:
   - Organization `ChazzDante`, Repository `Cloakwing` (exact capitals)
   - Entity type **Environment**, environment name **release**
   - Name `cloakwing-release`. Save. (Subject shown: `repo:ChazzDante/Cloakwing:environment:release`.)
3. Back on the **signing account** → **Access control (IAM)** → **Add role assignment** → role
   **Artifact Signing Certificate Profile Signer** (older name *Trusted Signing Certificate Profile
   Signer*) → **User, group or service principal** → select **cloakwing-release-signing**.
4. Copy your **Subscription ID** (Subscriptions page) (`AZURE_SUBSCRIPTION_ID`).

### 5. In GitHub

| What | Where |
|---|---|
| Variables (not secrets; none of these is sensitive): `AZURE_CLIENT_ID`, `AZURE_TENANT_ID`, `AZURE_SUBSCRIPTION_ID`, `AZURE_SIGNING_ENDPOINT`, `AZURE_SIGNING_ACCOUNT`, `AZURE_SIGNING_PROFILE` | https://github.com/ChazzDante/Cloakwing/settings/variables/actions |
| Environment **release** → **Deployment branches and tags** → *Selected branches and tags* → add tag rule `v*`. Optional: **Required reviewers** = you, to approve each signing by hand. | https://github.com/ChazzDante/Cloakwing/settings/environments |
| Download page: **Pages** → Build and deployment → Source **GitHub Actions**. The page is then at https://chazzdante.github.io/Cloakwing/ | https://github.com/ChazzDante/Cloakwing/settings/pages |
| Optional: protect release tags so only you can create `v*` tags (Rulesets → New tag ruleset) | https://github.com/ChazzDante/Cloakwing/settings/rules |

Once the six variables exist, every `v*` tag is signed with Azure. If they are missing, the
workflow falls back to SignPath (below), and with neither it drafts an unsigned release.

### If Azure signing fails

- **AADSTS70021 / "no matching federated identity record":** the federated credential's subject
  must be exactly `repo:ChazzDante/Cloakwing:environment:release`, and the job must run as the
  `release` environment (it does).
- **403 Forbidden while signing:** the app registration is missing the *Certificate Profile
  Signer* role on the signing account, or the role was added minutes ago (wait ~10 minutes).
- **Wrong endpoint:** `AZURE_SIGNING_ENDPOINT` must be the account's own region URI.
- Re-run the failed job from the Actions tab; a failed run publishes nothing.

---

## SignPath Foundation (alternative)

Used only when the Azure variables are not set. If you switch to SignPath for good, put SignPath's
attribution back into CODE_SIGNING_POLICY.md (the Foundation requires it).

### SignPath one-time setup

#### 1. Before applying

| Step | Link |
|---|---|
| Turn on two-factor authentication on GitHub (SignPath requires it for every team member). | https://github.com/settings/security |
| Make the repository public (SignPath only signs code anyone can check). Scan the history for secrets first. | https://github.com/ChazzDante/Cloakwing/settings (Danger Zone → Change visibility) |
| Publish at least one release (SignPath requires that the project is "already released in the form to be signed"). Pushing a tag runs the workflow and drafts an unsigned release; publish it. | https://github.com/ChazzDante/Cloakwing/releases |
| Read the conditions once. | https://signpath.org/terms |

#### 2. Apply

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

#### 3. In SignPath, once approved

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

#### 4. In GitHub

| What | Where |
|---|---|
| Secret `SIGNPATH_API_TOKEN` = the CI user's API token | https://github.com/ChazzDante/Cloakwing/settings/secrets/actions |
| Variable `SIGNPATH_ORGANIZATION_ID` = your SignPath organization ID | https://github.com/ChazzDante/Cloakwing/settings/variables/actions |
| Optional variables if you used different slugs: `SIGNPATH_PROJECT_SLUG`, `SIGNPATH_SIGNING_POLICY_SLUG`, `SIGNPATH_ARTIFACT_CONFIGURATION_SLUG` | same page |
| Optional: protect release tags so only you can create `v*` tags (Rulesets → New tag ruleset) | https://github.com/ChazzDante/Cloakwing/settings/rules |

## Donations (GitHub Sponsors)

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
   Only tag builds are signed (Azure and SignPath both accept `refs/tags/v*` only).
   Actions → Release → **Run workflow** builds from a branch and drafts an **unsigned** test
   release; delete that draft rather than publishing it, or the version's tag will point at an
   unsigned build.
2. With Azure, nothing else to do (unless you added a required reviewer to the `release`
   environment: then approve the run in the Actions tab). The workflow publishes the signed
   release and the download page picks it up within a minute.
   With SignPath: approve the signing request it emails you about.
3. Check https://github.com/ChazzDante/Cloakwing/releases/latest and
   https://pantelis.us/cloakwing/download/.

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
sign for us. For a Store submission keep using the Trusted Signing route in
[07-microsoft-store-submission.md](07-microsoft-store-submission.md).
