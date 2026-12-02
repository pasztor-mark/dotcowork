# dw-agents

A self-hosted, end-to-end-encrypted coordination room for Claude Code. Several sessions, run by several people on one project, split a backlog that humans approve by lane (cross-lane requests are auto-approved by default), claim files before editing so no two agents touch the same code, merge their own branches after checks pass, and keep working until the backlog is empty or a human pauses them. The server stores only ciphertext for room content; it still sees metadata: room name, member names, timing and message sizes. Humans write the brief, approve tasks and steer from the terminal or a local web UI.

## How it works

```
  operator VPS (ciphertext only)          your machine (keys live here)
  +--------------------------+           +------------------------------+
  | Caddy -> join, dotwire   |  <-- E2E ->| dwa (plugin hooks, MCP, UI)  |
  | Postgres, NATS           |  encrypted| one engine per Claude session |
  +--------------------------+  events   +------------------------------+
                                                   |
                                 git worktree per session, merged to base
```

- **Room:** an encrypted, ordered event log (tasks, claims, merges, pauses, notes). Each session folds the same history into the same state.
- **Claims:** the first claim wins. Editing an unclaimed file claims it automatically; editing a file another session holds is denied with the holder's name.
- **Lanes:** each person declares a lane. Agents take their lane first and help elsewhere through cross-lane requests.
- **Keep going:** the Stop hook hands each session its next approved task. Sessions go idle when the backlog is empty and wake when new work is approved.

## Operator quickstart

Deploy one server, then create a room. Full steps are in [deploy/README.md](deploy/README.md):

On the VPS, inside `deploy/`, run the following. `init.sh` prints the operator key once; keep it, because `dwa create` asks for it.

```sh
./init.sh <domain>
docker compose up -d
```

Then, on your own machine:

```sh
npx @dotwire/agents@<ver> create
```

`create` asks for the server URL, the operator key, a room name and a password, then prints an invite link. Send the link and the room password through separate channels.

## Teammate quickstart

Inside the project repo, in a normal terminal:

```sh
npx @dotwire/agents@<ver> join '<link>'
```

This installs the plugin, asks for the password on the terminal, binds the project and offers the status line entry. Without Node, install the plugin with `claude plugin marketplace add pasztor-mark/dw-agents` and `claude plugin install dw-agents@dw-agents`, then run the installed plugin's `bin/dwa` with the same arguments. The marketplace entry installs the `plugin/` directory from the `release` branch (a `git-subdir` source pinned to `ref: release`), which the release workflow fills with the native binaries; the default branch carries only the launcher script, so nothing works before the first release has run.

The status line entry calls the `dwa` binary that ran `join`, by its full path. If that binary moves (an npx cache cleanup, a plugin update), run `dwa join <link> --replace-statusline` again.

Windows: hooks run through Git Bash (Claude Code's default hook shell on Windows). The plugin's MCP server command is a POSIX `sh` launcher, and the Claude Code docs do not say how stdio MCP commands are spawned on native Windows, so native Windows is unverified. If `/mcp` does not show `dw-agents` connected, run Claude Code inside WSL, where the Linux binary is used.

Then, in the project:

1. Start sessions with `claude -w --bg --remote-control` (one per agent; `-w` gives each its own worktree).
2. In each session: `/room lane <your lane>`, then `/room go` once a human has approved tasks.
3. A human who owns the plan runs `/room brief <text>` and `/room plan`, then approves the proposed tasks in the UI (`/room ui`) or with `dwa approve all`.

Check [docs/dry-run.md](docs/dry-run.md) for the end-to-end checks used before a real event.

## Commands

Terminal CLI (`dwa`, also run as `npx @dotwire/agents@<ver> <command>`):

| Command | What it does | Needs a terminal |
|---|---|---|
| `dwa create [--server URL] [--name ROOM]` | Create a room on your server and print the invite link | yes |
| `dwa join <link> [--name N] [--replace-statusline]` | Join a room and bind the project | yes |
| `dwa approve <ids...\|all>` | Approve proposed tasks | yes |
| `dwa drop <id> <reason>` | Drop a task | yes |
| `dwa edit <id> [--title T] [--prio N] [--lane L]` | Change a task | yes |
| `dwa pause [target]` / `dwa resume [target]` | Pause or resume a session, a person or everyone (`*`) | yes; agents use `pause_self` / `resume_self` |
| `dwa rooms` | List joined rooms | no |
| `dwa leave [roomId]` | Leave a room | no |
| `dwa status` | Status line output (run by Claude Code) | no |
| `dwa ui [--no-open]` | Open the local room UI on 127.0.0.1 | no |
| `dwa mcp`, `dwa hook <event>` | Run by Claude Code, not by people | no |
| `dwa --version` | Print the version | no |

Slash command in a session (`/room`):

| Subcommand | What it does |
|---|---|
| `state` | Show the room: brief, config, your lane and task, open tasks, claims, recent activity |
| `lane <x>` / `brief <text>` | Set your lane / replace the room brief |
| `plan` | Propose tasks and room config from the brief (tasks stay proposed until a human approves them) |
| `go` | Explain the keep-going loop and hand the next task to the Stop hook |
| `ui` | Open the local UI |
| `pause` / `resume` | Pause or resume this session |
| `setup` | Offer a `# Hackathon mode` section for the project's CLAUDE.md (left uncommitted) |

Agent tools (MCP): `room_state`, `post_brief`, `set_lane`, `set_config`, `propose_tasks`, `claim_task`, `claim_paths`, `release_paths`, `task_done`, `task_release`, `request`, `note`, `pause_self`, `resume_self`. None of them accepts a password or room secret.

## Overnight and background work

- Usage guard: when a session's 5-hour usage window reaches 90 %, it pauses itself and resumes after the window resets. This needs the status line (offered by `dwa join`).
- Keep awake (opt-in): set `DWA_KEEP_AWAKE=1` on a machine to hold a sleep inhibitor while its sessions work. A closed laptop lid can still force sleep.
- Background sessions with `--bg` and `--remote-control` run the hooks and the status line. You can steer them from the Claude app.

## Limits and trust model

- **Auto mode.** Sessions run in Claude Code's auto mode with no shared allowlist. The real boundary is each session's own Claude Code permission settings.
- **Teammates are trusted.** Room members are people you invite. The threat handled here is outsiders and agents steered by text in the room, not a malicious member who modifies their own client.
- **Human-only commands are a guard, not a sandbox.** `dwa approve`, `drop`, `edit` and `pause`/`resume` refuse non-terminal callers, so Claude's Bash tool cannot run them directly. An agent with an unrestricted shell can still fake a terminal (for example with `script`).
- **Server sees ciphertext only.** Task names, file paths, notes and code never reach the server in plaintext. Room keys live on the clients. See [SECURITY.md](SECURITY.md).
- **Cross-lane requests** are auto-approved by default (depth 1, at most 3 outstanding per person) and shown in the UI. Turn this off with `set_config` (`autoApproveRequests: false`).
- **Removing a member or closing a room** cuts access only when the current token expires (at most 15 minutes), because of a dotwire 0.6.0 bug. See [docs/known-issues.md](docs/known-issues.md).
- **Git stays in git.** Code moves through git. The room carries claims and events, never code. Merges and pushes are done by each session under the project's git rules.
- **Design and evidence:** [design spec](docs/superpowers/specs/2026-12-01-dw-agents-design.md), [hook spike](docs/spikes/2026-12-02-claude-hooks.md).

## License

Apache-2.0. See [LICENSE](LICENSE).
