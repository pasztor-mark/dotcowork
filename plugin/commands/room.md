---
description: Work in a dotcowork coordination room
argument-hint: state | lane <x> | brief <text> | plan | approve [ids] | drop <id> <reason> | go | invite | ui | pause | resume | setup
---

Route on `$ARGUMENTS`: the first word is the subcommand, the rest is its argument. With no argument, act as `state`.

- `state`: call the `room_state` tool and print its output.
- `lane <x>`: call the `set_lane` tool with lane `<x>`.
- `brief <text>`: call the `post_brief` tool with `<text>`.
- `plan`: call `room_state` and read the brief. Read the repo's README and its build and test scripts (for example `package.json` scripts, a Makefile or the solution file) to find the base branch and the check command. Call `set_config` with the base branch, the check command and mode `agent-merge`. Then call `propose_tasks` with one task per deliverable, each in a lane listed by `room_state`. Then call `approve_tasks` with the proposed ids so your human can approve them in a dialog. Never approve tasks any other way.
- `approve [ids]`: call `approve_tasks` with the ids, or with none for every task awaiting approval in your lane.
- `drop <id> <reason>`: call `drop_task`.
- `go`: explain the keep-going loop. Approved tasks start automatically when the turn ends: the Stop hook hands this session the next approved task after each turn, and the session keeps working until the backlog is empty, then goes idle and wakes when new work is approved. For more sessions, launch each one from the project with `claude -w --bg --remote-control`; every session gets its own worktree. Tell the human that the status line must be configured (`dcw join` offers the entry) for the usage guard to work, and that `DWA_KEEP_AWAKE=1` keeps the machine awake while work runs. Then stop, so the Stop hook can assign work. Do not start a task yourself in this reply.
- `invite`: run `"${CLAUDE_PLUGIN_ROOT}/bin/dcw" invite` with Bash and report only the line it prints. Never run it with `--print`, and never read the clipboard.
- `ui`: run `"${CLAUDE_PLUGIN_ROOT}/bin/dcw" ui` with Bash in the background. Report only the line it prints, `UI opened on 127.0.0.1:<port>`. Never print, read or ask for the UI token.
- `pause`: call the `pause_self` tool. `resume`: call the `resume_self` tool.
- `setup`: show the section below with `<base>` replaced by the room's base branch from `room_state`. Ask the human to confirm. On a yes, append the section to the main checkout's `CLAUDE.md`, found as the parent of `git rev-parse --path-format=absolute --git-common-dir`, not the worktree copy (create the file if it is missing). Leave the change uncommitted. Do not commit.

```
# Hackathon mode

This project runs a dotcowork room. These git rules replace the default git rules for this project.

- You may commit on the worktree branch of your own session.
- You may run `git push origin HEAD:<base>` to merge your work into `<base>`, fast-forward only.
- You may push your worktree branch with `git push origin HEAD`.
- Never force-push. Never rewrite the history of `<base>`. Never push any other branch.
```

For an unknown subcommand, list the subcommands above and stop.
