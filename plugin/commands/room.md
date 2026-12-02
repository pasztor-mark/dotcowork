---
description: Work in a dw-agents coordination room
argument-hint: state | lane <x> | brief <text> | plan | go | ui | pause | resume | setup
---

Route on `$ARGUMENTS`: the first word is the subcommand, the rest is its argument. With no argument, act as `state`.

- `state`: call the `room_state` tool and print its output.
- `lane <x>`: call the `set_lane` tool with lane `<x>`.
- `brief <text>`: call the `post_brief` tool with `<text>`.
- `plan`: call `room_state` and read the brief. Read the repo's README and its build and test scripts (for example `package.json` scripts, a Makefile or the solution file) to find the base branch and the check command. Call `set_config` with the base branch, the check command and mode `agent-merge`. Then call `propose_tasks` with one task per deliverable, each in a lane listed by `room_state`. Tell the human that the tasks stay proposed until they approve them in the UI (`/room ui`) or with `dwa approve all` in a terminal. Never approve tasks yourself.
- `go`: explain the keep-going loop. The Stop hook hands this session the next approved task after each turn, and the session keeps working until the backlog is empty, then goes idle and wakes when new work is approved. For more sessions, launch each one from the project with `claude -w --bg --remote-control`; every session gets its own worktree. Tell the human that the status line must be configured (`dwa join` offers the entry) for the usage guard to work, and that `DWA_KEEP_AWAKE=1` keeps the machine awake while work runs. Then stop, so the Stop hook can assign work. Do not start a task yourself in this reply.
- `ui`: run `"${CLAUDE_PLUGIN_ROOT}/bin/dwa" ui` with Bash in the background. Report only the line it prints, `UI opened on 127.0.0.1:<port>`. Never print, read or ask for the UI token.
- `pause`: call the `pause_self` tool. `resume`: call the `resume_self` tool.
- `setup`: show the section below with `<base>` replaced by the room's base branch from `room_state`. Ask the human to confirm. On a yes, append the section to the project's `CLAUDE.md` (create the file if it is missing). Leave the change uncommitted. Do not commit.

```
# Hackathon mode

This project runs a dw-agents room. These git rules replace the default git rules for this project.

- You may commit on the worktree branch of your own session.
- You may run `git push origin HEAD:<base>` to merge your work into `<base>`, fast-forward only.
- You may push your worktree branch with `git push origin HEAD`.
- Never force-push. Never rewrite the history of `<base>`. Never push any other branch.
```

For an unknown subcommand, list the subcommands above and stop.
