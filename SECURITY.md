# Security

Cloakwing holds the original values of everything it masks, so a hole in it can expose exactly the
information people were trying to protect. I take reports seriously.

## Reporting a problem

Please don't open a public issue for a security problem. Use GitHub's private
[security advisory](https://github.com/ChazzDante/Cloakwing/security/advisories/new) form instead,
or email customer.support@pantelis.us with "Cloakwing security" in the subject.

Include what you did, what happened, and the version. I'll reply within a week and keep you
posted until it's fixed.

## What counts

Especially interested in:

- any way to read original values out of the vault without going through the Cloakwing app or the
  Word/Excel sidebar, including from an MCP client, script or AI agent;
- the engine's named pipe accepting a connection from another Windows user;
- a masked copy still containing an original value somewhere (document properties, comments,
  hidden sheets, revision history and so on);
- the app or engine making a network connection.

A detector simply missing a value is a normal bug, not a security issue. Open a regular issue
for those, with made-up values in the same format.
