# Release signing with Azure Artifact Signing (maintainer setup)

Cloakwing releases are signed with Microsoft's Azure Artifact Signing (formerly Trusted Signing),
under an **individual** identity: the publisher shown in Windows is the maintainer's verified legal
name. This page is the one-time setup and the per-release routine. The public-facing rules are in
[CODE_SIGNING_POLICY.md](../CODE_SIGNING_POLICY.md).

How it fits together:

```
git push tag vX.Y.Z
  → .github/workflows/release.yml waits for your approval (GitHub "release" environment)
  → signs in to Azure with GitHub's short-lived OpenID Connect token (no stored secret)
  → scripts/build-installer.ps1 builds the stage folder, signs every unsigned EXE/DLL,
    packages the MSI with WiX, signs the MSI (scripts/sign-files.ps1 → signtool + Artifact Signing)
  → workflow checks the signature and drafts a GitHub release with the MSI and its SHA-256
  → you publish the draft
```

Cost: the **Basic** tier, about US$9.99 a month, with 5,000 signatures a month included. Billing
starts when you create the Artifact Signing account, not when you're verified. Each release signs
every unsigned file in the installer (a few hundred), so Basic covers many releases a month.

## One-time setup

Write down the values marked **(note)** as you go. They go into GitHub at the end.

### 1. Azure account (individual)

| Step | Link |
|---|---|
| Create an Azure account and a **pay-as-you-go** subscription. The billing account type must be **Individual**, and your legal name and address must match your government ID exactly. | https://azure.microsoft.com/pricing/purchase-options/pay-as-you-go |
| Turn on multi-factor authentication for your Microsoft account. | https://account.microsoft.com/security |
| Register the resource provider **`Microsoft.CodeSigning`**: Subscriptions → your subscription → Resource providers → search → Register. | https://portal.azure.com/#view/Microsoft_Azure_Billing/SubscriptionsBladeV2 |
| Quickstart for reference | https://learn.microsoft.com/azure/artifact-signing/quickstart |

### 2. Artifact Signing account

1. In the portal, search **Artifact Signing** → **Create**.
   - Resource group: new, e.g. `cloakwing-signing`
   - Name: e.g. `cloakwing` **(note: account name)**
   - Region: **East US** **(note: endpoint `https://eus.codesigning.azure.net`)**. If you pick
     another region, use its endpoint from
     https://learn.microsoft.com/azure/artifact-signing/how-to-signing-integrations
   - Pricing tier: **Basic**
2. Open the account → **Access control (IAM)** → **Add role assignment** → **Artifact Signing
   Identity Verifier** → assign it to yourself. (Without it, the "New identity" button is greyed
   out.)

### 3. Identity validation (takes 1 to 30 business days)

1. In the account: **Identity validations** → **New identity** → **Individual** → **Public**.
2. Fill in your legal name and address exactly as on your ID.
3. Microsoft emails a verification link to your primary email. Complete it (government ID and a
   selfie). Status goes In Progress → Action Required → Completed.

### 4. Certificate profile

Once the identity shows **Completed**: **Certificate profiles** → **Create** → **Public Trust** →
pick your verified identity → name it e.g. `cloakwing` **(note: profile name)**.

### 5. Let GitHub sign without a password

1. **Microsoft Entra ID → App registrations → New registration**, name `cloakwing-release-signing`,
   single tenant. On its overview page note the **Application (client) ID** and **Directory (tenant)
   ID**. https://portal.azure.com/#view/Microsoft_AAD_RegisteredApps/ApplicationsListBlade
2. In the app: **Certificates & secrets → Federated credentials → Add credential → GitHub Actions
   deploying Azure resources**:
   - Organization `ChazzDante`, Repository `Cloakwing`
   - Entity type **Environment**, environment name **`release`**
3. Back in the Artifact Signing account → **Access control (IAM)** → **Add role assignment** →
   **Artifact Signing Certificate Profile Signer** (older name: Trusted Signing Certificate Profile
   Signer) → assign it to the `cloakwing-release-signing` app.

Docs: https://learn.microsoft.com/entra/workload-id/workload-identity-federation-create-trust

### 6. GitHub "release" environment

Open https://github.com/ChazzDante/Cloakwing/settings/environments → **New environment** →
`release`:

- **Required reviewers:** yourself. Every release run then waits for your click.
- **Deployment branches and tags:** Selected branches and tags → add tag rule `v*` and branch rule
  `main`.
- **Environment variables** (not secrets; none of these are sensitive):

| Variable | Value |
|---|---|
| `AZURE_CLIENT_ID` | the app registration's Application (client) ID |
| `AZURE_TENANT_ID` | the Directory (tenant) ID |
| `ARTIFACT_SIGNING_ENDPOINT` | e.g. `https://eus.codesigning.azure.net` |
| `ARTIFACT_SIGNING_ACCOUNT` | the account name, e.g. `cloakwing` |
| `ARTIFACT_SIGNING_PROFILE` | the certificate profile name, e.g. `cloakwing` |

Until `AZURE_CLIENT_ID` exists, releases still build, unsigned and labelled as such.

Optional: protect release tags so only you can create them (Rulesets → New tag ruleset, target
`v*`): https://github.com/ChazzDante/Cloakwing/settings/rules

### 7. Donations (GitHub Sponsors)

`.github/FUNDING.yml` points at `ChazzDante`, and the README, release notes and the app's donate
button link to https://github.com/sponsors/ChazzDante.

| What | Where |
|---|---|
| Check the Sponsors profile is live (Sponsor button, tiers, payouts) | https://github.com/sponsors/ChazzDante/dashboard |
| Show the Sponsor button on the repo: Settings → General → Features → tick **Sponsorships** | https://github.com/ChazzDante/Cloakwing/settings |

## Every release

1. The tag sets the version. From an up-to-date `main`:
   ```
   git tag v2.0.1
   git push origin v2.0.1
   ```
   (Or Actions → Release → **Run workflow** and type the version.)
2. GitHub emails you that the run is waiting for the `release` environment. Open it and click
   **Review deployments → Approve**.
3. When it finishes, open https://github.com/ChazzDante/Cloakwing/releases, check the draft and
   click **Publish release**.

## If signing fails

- **`AADSTS70021` / no matching federated identity:** the federated credential's environment name
  must be exactly `release`, with organization `ChazzDante` and repository `Cloakwing`.
- **403 Forbidden or `SignerSign()` failed:** the endpoint doesn't match the account's region, or
  the app is missing the **Certificate Profile Signer** role on the account (role changes can take
  a few minutes to apply).
- **Certificate profile not found:** check `ARTIFACT_SIGNING_ACCOUNT` and `ARTIFACT_SIGNING_PROFILE`
  match the portal exactly.
- **Signing locally:** sign in with `az login`, write a `metadata.json` like the one the workflow
  builds, and run `scripts\build-installer.ps1 -TrustedSigningMetadata metadata.json
  -TrustedSigningDlib <path>\x64\Azure.CodeSigning.Dlib.dll`. Your own account needs the
  Certificate Profile Signer role too.

## Microsoft Store

This same signing setup covers the Store's MSI requirement (every PE file and the MSI signed by a
trusted certificate). See [07-microsoft-store-submission.md](07-microsoft-store-submission.md).
