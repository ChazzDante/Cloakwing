# Cloakwing Privacy Policy

Effective date: 28 December 2026.

Cloakwing is a Windows app that finds sensitive information (such as names, ID numbers,
dates, addresses, phone numbers and email addresses) in documents and text, and replaces it with
placeholders before you share the content with an AI model or anyone else. It can then put the
original values back. This policy explains what the app does with your information.

## The short version

- Cloakwing runs on your computer. It does not send your documents, text, detected values or
  usage data to us or to anyone else.
- There is no account, no sign-in, no analytics, no advertising and no telemetry.
- If you subscribe, the app sends your licence key, and nothing else, to `api.pantelis.us` about
  once a day to pick up renewals. Without a key it makes no network requests.
- Cloakwing is open source. You can read every line of it, so you don't have to take this page's
  word for any of the above.
- The only information that leaves your computer is masked content that **you** choose to copy,
  save or send somewhere yourself.

## Information the app processes

To do its job, the app reads the documents and text you open in it or in its Word and Excel
sidebar. This content may include personal information, including health information. It is
processed in memory on your computer by the app's local engine, using built-in rules and a local
name-recognition model. Nothing is uploaded for processing.

## Information stored on your computer

The app keeps the following in a folder in your Windows user profile
(`%LOCALAPPDATA%\Cloakwing`):

- **Encrypted vault.** When you mask content, the link between each placeholder (for example
  `[PERSON_1]`) and its original value is stored in an encrypted database, so the originals can
  be restored later. The encryption key is protected by Windows for your user account. A masking
  session is offered for restoring for 30 days; its encrypted records stay on your computer until
  you delete them.
- **Remembered choices.** Your decisions in the sidebar, including what you masked or kept by hand,
  are stored encrypted so the next similar document starts with the same choices. They are
  described by the values' format and where they were (a column header, or the label words just
  before them), not by the values themselves.
- **Audit log.** A record of masking and restoring actions: when they happened, which kinds of
  values were masked and how many. It does not contain the original values.
- **Settings.** Your preferences, such as the theme and recently opened files.
- **Plan.** How many of the 1,000,000 free tokens you've used, and your licence key if you have
  one, encrypted for your Windows account (`plan.dat`).

Masked and restored copies of your documents are saved where you choose, normally next to the
original file. Restored copies contain the original values and stay on your computer.

## Information we collect

The app never sends us your documents, the values it detects, your vault, your settings, your
token count or any usage statistics, and we have no way to access them.

**Licence check.** If you enter a licence key, the app sends that key to `api.pantelis.us` about
once a day and receives the subscription's status and a renewed key. The key holds a random
licence number and dates, nothing about you or your documents. Our server sees your IP address,
as with any web request, and records when the licence was last checked.

**Subscriptions.** When you subscribe, Pantelis LLC keeps your email address, your PayPal
subscription ID, payment records and the renewal terms you agreed to. PayPal processes payments;
we never see your card or bank details. The full subscription privacy policy is at
https://api.pantelis.us/cw/privacy.

## Donations

The app has a Donate button. It opens a donation page in your web browser, and that's all it does:
the app sends nothing with it. If you donate, the donation site (for example GitHub Sponsors)
handles your payment and details under its own privacy policy.

## Sharing

We do not sell or rent any information, and the app sends none to us. If you paste
masked text into an AI service or send a masked file to someone, that service's or person's own
privacy practices apply to what you send.

## Your control over your data

- Delete individual masked or restored copies like any other file.
- Delete the `%LOCALAPPDATA%\Cloakwing` folder to remove the vault, remembered choices,
  audit log and settings. Delete only `learned-patterns.dat` to reset remembered choices.
- Uninstalling the app removes the program. Your data folder is kept unless you delete it, so that
  masked documents can still be restored after a reinstall.

## Security

The vault is encrypted, and its key is protected by Windows for your user account only. The app's
local engine accepts connections only from programs running as your Windows user on the same
computer, and it does not listen on the network. Keep your Windows account secure, because anyone
signed in as you can use the app to restore masked content.

## Limits of masking

Masking reduces the risk of identifying people but does not remove it. Detection can miss values,
and combinations of details (such as age, location and a rare condition) can still identify
someone. Review documents before you share them.

## Children

The app is not directed at children and does not knowingly collect information from anyone.

## Changes to this policy

If this policy changes, the updated version will be posted on this page with a new effective
date.

## Contact

Questions about this policy: customer.support@pantelis.us, or open an issue on GitHub.
