# Security

## Reporting a vulnerability

Report privately to the security contact below. Do not open a public issue for a vulnerability.

security contact: <owner fills>

## Threat model

The design spec's trust model ([docs/superpowers/specs/2026-12-01-dw-agents-design.md](docs/superpowers/specs/2026-12-01-dw-agents-design.md)) defines what is protected and against whom.

Protected against:

- Outsiders and the server operator's infrastructure reading room content. The server sees ciphertext only.
- Anyone who obtains an invite link without the room password. A link alone cannot join or decrypt.
- Agents working on tasks that were not approved by a human. Tasks need human approval; cross-lane requests are auto-approved by default (depth 1, at most 3 outstanding per person), and can be turned off with `set_config` (`autoApproveRequests: false`).
- Passwords or room keys passing through a Claude transcript, the server, or a browser URL. Keeping secrets out of transcripts is best effort: the secret-path deny stops naive `Read`, `Grep`, `Glob` and `Bash` access to `~/.config/dwa`, but a determined agent with an unrestricted shell is not stopped.

Not protected against:

- A malicious room member who modifies their own client. Members are trusted people.
- An agent with an unrestricted shell. Claude Code's permission settings for each session are the real boundary. Human-only commands refuse non-terminal callers, but a shell can fake a terminal.
- Sessions running in auto mode with no shared allowlist, if their permission settings allow dangerous commands.
- Prompt injection through room text. Agents read room text as data, but a steered agent can still act within its session's permissions; cross-lane requests (see above) are not reviewed by a human by default.
- Metadata visible to the server: room name, member names, timing and message sizes.
- Removed members keeping access until their current token expires (at most 15 minutes). See [docs/known-issues.md](docs/known-issues.md).

## What is encrypted where

| Data | Where it lives | Protection |
|---|---|---|
| Room content (tasks, claims, notes, merges, pauses) | Server (dotwire room) | AES-256-GCM per event, envelope `dwa1.`, key derived on clients from the link secret and the room password (PBKDF2-SHA256, 600,000 iterations, plus HKDF) |
| Room secret, room password, room key | Clients only (`~/.config/dwa/rooms/<roomId>.json` on macOS and Linux, `%APPDATA%\dwa` on Windows; mode 0600 where the OS supports it; the password is never stored) | Never sent to the server |
| Server-side join auth | Server | Only SHA-256 hashes of the link and password auth values are stored |
| Member identity | Server and client | Random member secret, stored hashed on the server |
| Decrypted event cache | Clients (`~/.cache/dwa/rooms/<roomId>/` on macOS and Linux, `%LOCALAPPDATA%\dwa\rooms` on Windows; per-user directory) | Local only |
| Local UI | Your machine (127.0.0.1 only) | Per-launch token in the URL fragment, origin and host checks, strict content security policy, room text rendered as text |
| Database and volume backups | Operator | Ciphertext for room content; keep `.env` safe |

The server does not learn the room secret, the password or the room key. It does see the metadata listed under Not protected against. Event authorship is bound to the sender through the authenticated data, so the server cannot re-attribute an event.

## Hardening notes

- Only the join service's public API and dotwire's room routes are reachable from outside; admin, hub, audit and participant routes answer 404 at the proxy.
- The local UI and the plugin hooks never write the UI token to stdout, logs or files.
- Passwords are typed at a terminal prompt, never passed to an MCP tool.
- Keep the per-user config directory (`~/.config/dwa`, or `%APPDATA%\dwa` on Windows) private. Losing it is recoverable by joining again with the link and password.
