# Security

## Reporting a vulnerability

Found a security issue? Please open a private report through GitHub's Security advisories
("Report a vulnerability" on the repo's Security tab) rather than a public issue. Include what
you found and how to reproduce it. I'll respond as soon as I can.

## What the plugin can access

- Reads the party list and reorders its members through the game's own party
  functions, the same reordering the game performs when you use its sort options.
- Stores your saved party configurations in the plugin's config folder on your PC.
- No network access. Nothing is sent anywhere, and there is no telemetry.

## Secrets

No API keys, tokens or client secrets are committed to this repository or used by the plugin.
