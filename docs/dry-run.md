# dotcowork dry run (Thursday)

Two humans, two machines, one real VPS. Machine A is macOS. Machine B is ideally Windows (Git Bash installed). The goal is to check what only real Claude Code sessions can show. The engine, the join service, dotwire, git and the edit gate are already covered by `src/Dwa.Tests/EndToEndTests.cs` on one machine.

Replace `<ver>` with the version you published to npm, `<domain>` with the VPS domain, and `<base>` with the base branch (usually `main`). Write each result into the table at the end as you go.

## 0. Before you start

- Both machines: Claude Code installed and logged in on a real account. Node 20+, git, and on Windows Git for Windows (Git Bash).
- A GitHub repo both humans can push to, cloned on both machines. It has a README and a check command (for example `npm test`).
- Pick names: human A = `anna`, human B = `ben`. Use your own names if you prefer; the checks below say `anna`/`ben`.

## 1. Deploy (human A, once)

1. Follow `deploy/README.md` "VPS setup" on the VPS: `./init.sh <domain>` then `docker compose up -d`. Save the printed operator key in a password manager.
2. From a laptop:

   ```sh
   curl -s -o /dev/null -w '%{http_code}\n' https://<domain>/admin/retention   # expect 404
   curl -s -o /dev/null -w '%{http_code}\n' https://<domain>/admin/            # expect 404
   curl -s -o /dev/null -w '%{http_code}\n' https://<domain>/hub/rooms         # expect 404
   curl -s -o /dev/null -w '%{http_code}\n' https://<domain>/v1/nope           # expect 404
   ```

## 2. Create the room (human A)

1. In the project repo: `npx dotcowork@<ver> create`. Enter `https://<domain>`, the operator key, a room name (for example `thursday`) and a room password (typed twice).
2. Expected: `Room "thursday" created.` and an invite link. When asked "Join this room now as?", enter `anna`. Accept the plugin install, the status line entry and the `.gitignore` line.
3. Check the installed plugin has its binaries: find the installed `dotcowork` plugin directory under `~/.claude/plugins/` (for example `find ~/.claude/plugins -path '*dotcowork*/bin' -type d`) and list its `bin/`. Expected: `dcw` plus `dcw-<os>-<arch>` files (record as check 19). If only `dcw` is there, the marketplace pulled the default branch instead of `release`.
4. Send the invite link to human B in one channel and the password in another.

## 3. Join (human B)

1. In a real terminal (not inside Claude): `npx dotcowork@<ver> join '<link>'`.
2. Expected: the password prompt shows nothing while you type (no characters, no asterisks). Enter name `ben`. Accept the plugin install and the status line entry.
3. Expected: `Joined "thursday" as ben.`

## 4. Plan and approve

1. Human A, in the project: `claude`, then `/room setup`. Expected: Claude shows the `# Hackathon mode` section with `<base>` filled in and asks to confirm. Confirm; `CLAUDE.md` gains the section, uncommitted. Commit and push it yourself.
2. Both: `/room lane <your lane>` (for example `api` and `ui`).
3. Human A: `/room brief <one paragraph of what you build>`, then `/room plan`. Expected: Claude calls `set_config` (base, check, `agent-merge`) and `propose_tasks`, and says the tasks wait for approval. It does not approve them itself.
4. Human A: `/room ui`. Expected: Claude prints only `UI opened on 127.0.0.1:<port>`; the browser opens the room UI. Approve all tasks there (or `dcw approve all` in a terminal).
5. Expected on both machines: the status line shows `◆ thursday · <you>/<n> · lane <lane> · idle · <k> open`.

## 5. Go

1. Each human, from the project root, starts two sessions: `claude -w` in two terminals (or `claude -w --bg --remote-control` for one of them, see check 13).
2. In each session type `go`. Expected: the session ends its turn, the Stop hook hands it a task ("Your next task: T<n> ..."), and it starts working. Four sessions hold four different tasks (UI shows each holder).

## 6. Checks

Run each check and record the result. "Expected" is what passes.

1. **Edit denial.** Ask session A1 to edit a file that session B1 has claimed (see "Claims by others" in `/room state`). Expected: Claude shows the deny reason "`<path>` is claimed by ben/<n> for T<k> '...'. Don't edit it. Use `request` to ask ben's lane, or pick other work." and does not edit.
2. **Concurrent edit, one winner.** Ask A1 and B1 at the same moment to edit the same unclaimed file. Expected: exactly one edits; the other gets the deny naming the winner. The UI shows one claim.
3. **Stop hook assigns next task.** Let a session finish its task (it pushes and calls `task_done`). Expected: on its next Stop it gets "Your next task: ..." and continues without a human prompt.
4. **Status line.** Expected on every session: room name, `<name>/<slot>`, lane, current task id (or `idle`), open count; `⏸` while paused.
5. **Pause from UI.** In the UI, pause `*` (everyone). Expected: every running session is denied at its next tool call with "Paused by <the UI's session, for example anna/3>. Stop and wait." and stops. Resume `*`. Expected: idle sessions wake within about 5 s with "Resumed; continue your task."
6. **Idle wake on new task (spike check D).** Let one session go idle (backlog empty, it posted "idle"). Wait at least 30 minutes (the spike tested only 10 s; also try a gap of 2 hours or more if time allows). Approve a new task in the UI. Expected: the idle session wakes within about 5 s with "New task T<n> '...' is available." and takes it.
7. **Merge and rebase on GitHub.** A1 merges a change to file X (`git push origin HEAD:<base>`, then `task_done` with sha, branch and files). Then B1, whose worktree is behind, tries to edit X. Expected: deny "X changed in <sha7> (anna/<n>, T<k>). Rebase onto origin/<base> first." After B1 runs `git fetch && git rebase origin/<base>`, the edit is allowed. GitHub shows a linear history with no force pushes.
8. **Released twice → blocked.** Have a session call `task_release` on a task, then another person's session take and release it too. Expected: the task shows as blocked in the UI and in `/room state`, and no session gets it from the Stop hook until a human approves or edits it.
9. **Cross-lane request.** Ask A1 to `request` work from B's lane. Expected: "Request T<n> posted and approved automatically." B's session picks it up. While B works on it, B's own `request` to another lane says "a human must approve it".
10. **`/admin/retention` on the VPS.** Expected 404 (step 1).
11. **Usage guard on a real account.** Do not lower the threshold (90 % of the 5-hour window). In a session, check that the status line JSON reaches the engine: the `◆` status line renders and updates every few seconds (it shows no percentage). Read the current percentage from Claude Code's own usage view. The UI shows usage only once a session is paused for usage ("usage, resumes HH:MM"); below 90 % it shows nothing about usage, which is not a fail. If an account actually reaches 90 % during the day, expected: that session is denied with "Usage at <n> %, paused until HH:MM to keep headroom. Stop now.", the UI shows it paused with an until time, and after the reset plus 2 minutes it resumes itself with "Usage window reset; continue your task." If no account reaches 90 %, record "not reached" and the highest percentage seen.
12. **Keep awake (macOS).** Start a session with `DWA_KEEP_AWAKE=1 claude -w`. While it holds a task, run `pmset -g assertions`. Expected: a `caffeinate` assertion (PreventUserIdleSystemSleep) owned by the session. After it goes idle, expected: the assertion is gone. A closed lid can still force sleep.
13. **Background and Remote Control.** Start `claude -w --bg --remote-control`. Expected: hooks and the status line run (it takes a task after `go`), and from the Claude app on a phone you can see and steer the session. Let it go idle, approve a task; expected: `asyncRewake` wakes it (same as check 6) under `--bg --remote-control`.
14. **Sleep and wake / token expiry.** Close the lid of machine A for at least 20 minutes (longer than the 15-minute token lifetime) while a session is idle. Open it. Expected: within a minute the session's status line is current again, the UI shows new activity from B, and a new approved task still wakes it. No "room unreachable" errors persist.
15. **Windows (machine B).** First, in a session run `/mcp`. Expected: `dotcowork` is listed as connected (native Windows MCP spawn of the `sh` launcher is not covered by the Claude Code docs). If it is not connected, record a fail for 15e, then repeat the rest of check 15 with Claude Code running inside WSL and note that in the table. Then expected: hooks run through Git Bash (the edit denial of check 1 appears on Windows too), the engine socket is found (no "room unreachable" from hooks), the status line renders (including `◆` and `·`), and everything still works when the plugin path contains a space (for example a user profile like `C:\Users\Ben Smith\`).
16. **Browsers.** Open the room UI in Firefox and in Safari (only Chromium was verified). Expected in both: the board renders, approving a task works (the POST succeeds and the task moves to open), and pause/resume works.
17. **`dcw join` hides the password.** Covered in step 3. Expected: nothing echoes while typing.
18. **Removed member (known limitation).** The operator removes `ben` (`DELETE /v1/rooms/<id>/members/ben` with the operator key). Expected per `docs/known-issues.md`: ben's sessions keep access until their current token expires (at most 15 minutes), then hooks report "Removed from the dotcowork room. Ask your human." and no new token is issued. Record how long access lasted.

### Dialogs and nudges

Run these after section 4, on the machines named in each check. The dialogs are Claude Code's own; a result is a pass only if the dialog appears and is answered by a human.

- **D-a. Fresh session asks.** Start `claude -w` in the project with no prompt. Expected: Claude asks for your lane and your brief without being asked.
- **D-b. Request to merge.** Ask a session to "fix X". Expected: it proposes a task, a dialog shows a checkbox for the task, accepting claims it, and the change is merged under the integration steps.
- **D-c. Lane filter.** Propose tasks in your lane and in another lane. Expected: on your next prompt, only your lane's proposals are offered; the other lane's are not.
- **D-d. Dialog in background sessions.** Run `claude -w --bg --remote-control`, ask it for a change that needs approval, and answer the dialog from the Claude app on a phone. Expected: the dialog appears there and the answer is applied.
- **D-e. No dialog support.** Run a session with `claude -p`. Expected: the dialog tool reports that this client cannot show a dialog and names the terminal command or `/room ui`, and nothing changes.
- **D-f. Invite.** Run `/room invite`. Expected: the clipboard holds the join message, and the transcript has no link.
- **D-g. Worktree reads the main checkout.** In a `claude -w` session, with the `# Hackathon mode` section only in the main checkout's `CLAUDE.md`. Expected: the session applies the Hackathon rules.
- **D-h. Confirm-only dialog.** Ask a session to `drop_task` a task. Expected: the dialog renders with no fields to fill in, only the accept and decline choices.
- **D-i. Slow answer.** Leave a dialog unanswered for 3 minutes, then accept it. Expected: the action still succeeds.

## 7. Results

| # | Check | Machine / OS | Session kind | Result (pass / fail / not reached) | Notes (times, messages seen) |
|---|-------|--------------|--------------|------------------------------------|------------------------------|
| 1 | Edit denial message | | | | |
| 2 | Concurrent edit, one winner | | | | |
| 3 | Stop hook assigns next task | | | | |
| 4 | Status line identity/task | | | | |
| 5 | Pause from UI stops agents, resume wakes | | | | |
| 6 | Idle wake on new task (gap: ___ min) | | | | |
| 7 | Merge + rebase on GitHub | | | | |
| 8 | Released twice → blocked | | | | |
| 9 | Cross-lane request, depth limit | | | | |
| 10 | `/admin/retention` 404 | VPS | — | | |
| 11 | Usage guard on real account (max % seen: ___) | | | | |
| 12 | Keep awake `pmset -g assertions` | macOS | | | |
| 13 | `--bg --remote-control`, phone, asyncRewake | | | | |
| 14 | Sleep/wake, token expiry resume | | | | |
| 15a | Windows: hooks run via Git Bash | Windows | | | |
| 15b | Windows: socket found | Windows | | | |
| 15c | Windows: status line renders | Windows | | | |
| 15d | Windows: plugin path with a space | Windows | | | |
| 15e | Windows: `/mcp` shows dotcowork connected (native, else WSL) | Windows | | | |
| 19 | Marketplace install has binaries (`bin/dcw-<platform>` present in the installed plugin) | | | | |
| 16a | Firefox UI approve/pause | | | | |
| 16b | Safari UI approve/pause | macOS | | | |
| 17 | `dcw join` hides password | | | | |
| 18 | Removed member access lasted ___ min (≤ 15 expected) | | | | |
| D-a | Fresh `claude -w` asks for lane and brief | | | | |
| D-b | "fix X" → propose → dialog → claimed → merged | | | | |
| D-c | Proposals in your lane offered, other lanes not | | | | |
| D-d | Dialog in `--bg --remote-control` via Claude app | | | | |
| D-e | `claude -p` gets fallback text | | | | |
| D-f | `/room invite` clipboard holds message, no link in transcript | | | | |
| D-g | Worktree session reads main checkout's Hackathon section | | | | |
| D-h | Confirm-only dialog (`drop_task`) renders with empty schema | | | | |
| D-i | 3-minute wait before answering a dialog still succeeds | | | | |
