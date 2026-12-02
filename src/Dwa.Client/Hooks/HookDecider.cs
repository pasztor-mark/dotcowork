using System.Text;
using System.Text.Json;
using Dwa.Client.Engine;
using Dwa.Client.Git;
using Dwa.Client.Ipc;
using Dwa.Client.Local;
using Dwa.Protocol.Events;
using Dwa.Protocol.Fold;
using TaskStatus = Dwa.Protocol.Fold.TaskStatus;

namespace Dwa.Client.Hooks;

public sealed class HookDecider : IHookHandler
{
    internal const string Unreachable = "room unreachable, retry";
    private const string RevokedText = "Removed from the dotcowork room. Ask your human.";
    private static readonly string[] EditTools = ["Edit", "Write", "MultiEdit", "NotebookEdit"];
    private static readonly string[] SecretTools = ["Read", "Grep", "Glob", "Bash", .. EditTools];
    internal static readonly string[] PauseExempt = ["room_state", "approve_tasks", "drop_task", "edit_task", "pause_session", "resume_session"];
    private static readonly TimeSpan PreToolTimeout = TimeSpan.FromSeconds(3.5);
    private static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan WaiterCap = TimeSpan.FromHours(8);
    private static readonly TimeSpan FoldWait = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan UsageGrace = TimeSpan.FromMinutes(2);

    private readonly IRoomSession _room;
    private readonly IGitProbe _git;
    private readonly TimeProvider _time;
    private readonly string[] _secretMarkers;
    private readonly Delivery _delivery;
    private long _notedPauseSeq = -1;
    private long _idleSeq = -1;
    private (string TaskId, long OwnSeq)? _block;
    private double _usedPercent = -1;
    private DateTimeOffset? _usageWindow;
    private int _posting;
    private string? _lastStep;

    public HookDecider(IRoomSession s, IGitProbe git, TimeProvider time) : this(s, git, time, DwaPaths.ConfigDir)
    {
    }

    internal HookDecider(IRoomSession s, IGitProbe git, TimeProvider time, string configDir)
    {
        _room = s;
        _git = git;
        _time = time;
        _secretMarkers =
        [
            configDir,
            "~/.config/dwa",
            "$XDG_CONFIG_HOME/dwa",
            "${XDG_CONFIG_HOME}/dwa",
            "%APPDATA%\\dwa",
            "%APPDATA%/dwa",
        ];
        lock (_room.SyncRoot) _delivery = new Delivery(_room.State.LastSeq);
    }

    public async Task<HookResult> DecideAsync(HookInput input, CancellationToken ct)
    {
        switch (input.Event)
        {
            case "PreToolUse":
                return await PreToolUseAsync(input, ct);
            case "SessionStart":
                return Safe(() => SessionStart(input));
            case "PostToolUse" or "UserPromptSubmit":
                return Safe(() => Deliver(input));
            case "Stop":
                try { return await StopAsync(input, ct); }
                catch (Exception) when (!ct.IsCancellationRequested) { return HookResult.None; }
            default:
                return HookResult.None;
        }
    }

    private static HookResult Safe(Func<HookResult> f)
    {
        try { return f(); }
        catch (Exception) { return HookResult.None; }
    }

    private HookResult Deliver(HookInput input)
    {
        string? feed;
        lock (_room.SyncRoot) feed = _delivery.Next(_room.State, _room.Self);
        string? step = null;
        if (input.Event == "UserPromptSubmit")
        {
            var current = NextStep(input.Cwd);
            step = current != _lastStep ? current : null;
            _lastStep = current;
        }
        var text = (feed, step) switch
        {
            (null, null) => null,
            ({ } f, null) => f,
            (null, { } n) => $"dotcowork next step: {n}",
            ({ } f, { } n) => $"{f}\n\nNext step: {n}",
        };
        return text is null ? HookResult.None : HookResult.Context(input.Event, text);
    }

    internal string? NextStep(string? cwd)
    {
        if (cwd is not null && !IsLinked(cwd))
            return "This session is not in a worktree; start with `claude -w`.";
        bool pr;
        lock (_room.SyncRoot)
        {
            var st = _room.State;
            var self = _room.Self;
            if (Scheduler.EffectivePause(st, self) is not null) return null;
            if (string.IsNullOrEmpty(Delivery.LaneOf(st, self)))
                return "Ask your human which lane they work in (or infer it from the repo and what they asked for), then call set_lane.";
            if (string.IsNullOrWhiteSpace(st.Brief))
                return "Ask your human what the team is building, then call post_brief.";
            var waiting = st.Tasks.Values
                .Where(t => t.Status is TaskStatus.Proposed or TaskStatus.Blocked && Delivery.Mine(st, self, t))
                .OrderBy(t => t.AddedSeq).Select(t => t.Id).ToList();
            if (waiting.Count > 0)
            {
                var ids = string.Join(", ", waiting.Take(10));
                var more = waiting.Count > 10 ? $", +{waiting.Count - 10} more" : "";
                return $"{waiting.Count} task(s) await approval ({ids}{more}). Offer to approve them; approve_tasks asks your human in a dialog.";
            }
            if (!st.Tasks.Values.Any(t => t.Status != TaskStatus.Dropped))
                return "No tasks yet. Offer your human `/room plan`.";
            pr = st.Config.Mode == "pr";
        }
        if (!pr && cwd is not null && !HasHackathonRules(cwd))
            return "Git rules for merging are not set up. Offer your human `/room setup`.";
        lock (_room.SyncRoot)
        {
            var st = _room.State;
            var self = _room.Self;
            return Scheduler.CurrentTask(st, self) is null && Scheduler.NextTask(st, self) is not null
                ? "Approved work is waiting: end your turn and the room hands you the next task."
                : null;
        }
    }

    private bool IsLinked(string cwd)
    {
        try { return _git.IsLinkedWorktree(cwd); }
        catch (Exception) { return true; }
    }

    private bool HasHackathonRules(string cwd)
    {
        try
        {
            return _git.MainRoot(cwd) is { } root
                && File.ReadLines(Path.Combine(root, "CLAUDE.md")).Any(l => l.Trim() == "# Hackathon mode");
        }
        catch (Exception)
        {
            return false;
        }
    }

    internal string? RepoRoot(string cwd)
    {
        try { return _git.RepoRoot(cwd); }
        catch (Exception) { return null; }
    }

    internal static bool IsEdit(string? tool) => tool is not null && EditTools.Contains(tool);

    private async Task<HookResult> PreToolUseAsync(HookInput input, CancellationToken ct)
    {
        var edit = IsEdit(input.ToolName);
        try
        {
            return await Task.Run(() => PreToolCoreAsync(input, edit, ct), ct).WaitAsync(PreToolTimeout, _time, ct);
        }
        catch (Exception)
        {
            return edit ? HookResult.Deny(Unreachable) : HookResult.None;
        }
    }

    private async Task<HookResult> PreToolCoreAsync(HookInput input, bool edit, CancellationToken ct)
    {
        var tool = input.ToolName ?? "";
        if (SecretTools.Contains(tool) && input.ToolInput is { } ti && TouchesSecrets(ti))
            return HookResult.Deny("dotcowork room secrets are off limits.");
        if (tool.StartsWith("mcp__", StringComparison.Ordinal) && tool.Contains("dotcowork", StringComparison.Ordinal)
            && PauseExempt.Any(x => tool.EndsWith("__" + x, StringComparison.Ordinal)))
            return HookResult.None;
        if (_room.Revoked) return edit ? HookResult.Deny(RevokedText) : HookResult.None;
        string? paused;
        lock (_room.SyncRoot) paused = PauseReason(_room.State, _room.Self);
        if (paused is not null) return HookResult.Deny(paused);
        if (!edit || input.ToolInput is not { } edits) return HookResult.None;
        return await EditGateAsync(input.Cwd, edits, ct);
    }

    private bool TouchesSecrets(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.String => _secretMarkers.Any(m => m.Length > 0 && e.GetString()!.Contains(m, StringComparison.OrdinalIgnoreCase)),
        JsonValueKind.Object => e.EnumerateObject().Any(p => TouchesSecrets(p.Value)),
        JsonValueKind.Array => e.EnumerateArray().Any(TouchesSecrets),
        _ => false,
    };

    private string? PauseReason(RoomState st, SessionRef self)
    {
        if (Scheduler.EffectivePause(st, self) is not { } p) return null;
        if (st.PauseDetails.TryGetValue(p.Target, out var d) && d.Reason == "usage")
        {
            var pct = _usedPercent >= 0 ? $"{_usedPercent:0} %" : $"≥{UsageGuard.PausePercent:0} %";
            var until = d.Until is { } u ? $"paused until {Local(u):HH:mm}" : "paused";
            return $"Usage at {pct}, {until} to keep headroom. Stop now.";
        }
        return $"Paused by {p.By}. Stop and wait.";
    }

    private DateTimeOffset Local(DateTimeOffset t) => TimeZoneInfo.ConvertTime(t, _time.LocalTimeZone);

    private static string? PathOf(JsonElement input)
    {
        if (input.ValueKind != JsonValueKind.Object) return null;
        foreach (var name in new[] { "file_path", "notebook_path" })
            if (input.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s)
                return s;
        return null;
    }

    private static string Person(string sender) => sender.Contains('/') ? sender[..sender.IndexOf('/')] : sender;

    private async Task<HookResult> EditGateAsync(string cwd, JsonElement input, CancellationToken ct)
    {
        if (PathOf(input) is not { } raw || _git.RepoRoot(cwd) is not { } root) return HookResult.None;
        var full = cwd.Length > 0 ? Path.GetFullPath(raw, cwd) : raw;
        var path = PathPattern.Normalize(full, root);
        if (path is null && _git.ResolvedRoot(cwd) is { } resolved && resolved != root)
            path = PathPattern.Normalize(full, resolved);
        if (path is null) return HookResult.None;
        if (!_git.IsLinkedWorktree(cwd))
            return HookResult.Deny("Edits are blocked outside a worktree in a dotcowork room. Restart with `claude -w`.");

        SessionRef self;
        MergeInfo? merge;
        string baseBranch;
        lock (_room.SyncRoot)
        {
            self = _room.Self;
            merge = Scheduler.LatestMergeTouching(_room.State, path);
            baseBranch = _room.State.Config.Base;
        }
        if (merge is not null && merge.Sender != self.Sender)
        {
            var ancestor = _git.IsAncestor(cwd, merge.Sha);
            if (ancestor is null)
            {
                try
                {
                    _git.Fetch(cwd);
                    ancestor = _git.IsAncestor(cwd, merge.Sha);
                }
                catch (Exception)
                {
                    ancestor = false;
                }
            }
            if (ancestor != true)
            {
                var by = merge.TaskId is null ? merge.Sender : $"{merge.Sender}, {merge.TaskId}";
                return HookResult.Deny($"{path} changed in {Delivery.Short(merge.Sha)} ({by}). Rebase onto origin/{baseBranch} first.");
            }
        }

        string? taskId;
        PathClaim? conflict;
        string? title = null;
        int? staleMinutes = null;
        lock (_room.SyncRoot)
        {
            var st = _room.State;
            if (Scheduler.ClaimsOf(st, self).Any(c => PathPattern.Matches(c.Pattern, path))) return HookResult.None;
            taskId = Scheduler.CurrentTask(st, self)?.Id;
            conflict = Scheduler.Conflict(st, self, path);
            if (conflict is not null)
            {
                if (conflict.TaskId is not null && st.Tasks.TryGetValue(conflict.TaskId, out var t))
                    title = RoomText.Clean(t.Title, 80).ReplaceLineEndings(" ");
                staleMinutes = StaleMinutes(conflict.Holder, self);
            }
        }
        if (conflict is not null)
        {
            if (staleMinutes is { } n)
                return HookResult.Deny($"{path} is claimed by {conflict.Holder.Sender}, absent for {n} min. You may call claim_paths with takeover {conflict.Seq}.");
            return HookResult.Deny(ClaimedBy(path, conflict.Holder.Sender, conflict.TaskId, title));
        }

        var outcome = await _room.ClaimPathsAsync([path], taskId, null, ct);
        return outcome.Result switch
        {
            ClaimResult.Granted => HookResult.None,
            ClaimResult.Lost => HookResult.Deny(ClaimedBy(path, outcome.Holder, outcome.TaskId, TitleOf(outcome.TaskId))),
            _ => HookResult.Deny(Unreachable),
        };
    }

    private string? TitleOf(string? taskId)
    {
        if (taskId is null) return null;
        lock (_room.SyncRoot)
            return _room.State.Tasks.TryGetValue(taskId, out var t) ? RoomText.Clean(t.Title, 80).ReplaceLineEndings(" ") : null;
    }

    private static string ClaimedBy(string path, string? holder, string? taskId, string? title)
    {
        var who = holder is null ? "another session" : RoomText.Clean(holder, 60);
        var task = taskId is null ? "" : title is null ? $" for {taskId}" : $" for {taskId} '{title}'";
        var ask = holder is null ? "its lane" : $"{Person(who)}'s lane";
        return $"`{path}` is claimed by {who}{task}. Don't edit it. Use `request` to ask {ask}, or pick other work.";
    }

    private int? StaleMinutes(SessionRef holder, SessionRef self)
    {
        var now = _time.GetUtcNow();
        var since = _room.AbsentSince.TryGetValue(holder.Sender, out var s) ? s : null;
        var minutes = since is { } t ? (int)Math.Max(0, (now - t).TotalMinutes) : 0;
        if (holder.Sender == self.Sender) return minutes;
        return since is { } a && now - a >= StaleAfter ? minutes : null;
    }

    private static long OwnSeq(RoomState st, SessionRef self) =>
        st.Feed.Where(f => f.Sender == self.Sender).Select(f => f.Seq).DefaultIfEmpty(0).Max();

    private Task<long> PostNote(string text, CancellationToken ct) =>
        _room.PostAsync(new RoomEvent { T = EventTypes.Note, Text = text }, ct);

    private async Task<HookResult> StopAsync(HookInput input, CancellationToken ct)
    {
        if (_room.IsHuman || _room.Revoked) return HookResult.None;
        SessionRef self;
        (string Target, string By)? pause = null;
        long pauseSeq = 0;
        lock (_room.SyncRoot)
        {
            self = _room.Self;
            pause = Scheduler.EffectivePause(_room.State, self);
            if (pause is { } p) pauseSeq = _room.State.Pauses[p.Target].Seq;
        }
        if (pause is not null)
        {
            if (_notedPauseSeq != pauseSeq)
            {
                _notedPauseSeq = pauseSeq;
                await PostNote($"{self.Sender} paused", ct);
            }
            return HookResult.None;
        }

        TaskState? current;
        long ownSeq;
        string config;
        lock (_room.SyncRoot)
        {
            current = Scheduler.CurrentTask(_room.State, self);
            ownSeq = OwnSeq(_room.State, self);
            config = Integration(_room.State.Config);
        }
        if (current is not null)
        {
            if (input.StopHookActive && _block is { } b && b.TaskId == current.Id && b.OwnSeq == ownSeq)
            {
                _block = null;
                await PostNote($"{self.Sender} stopped on {current.Id}, needs a human", ct);
                return HookResult.None;
            }
            _block = (current.Id, ownSeq);
            return HookResult.Block(
                $"Finish {current.Id} '{Title(current)}'. Then follow the integration steps and call task_done, or call task_release with a reason.\n\nIntegration: {config}");
        }

        for (var attempt = 0; attempt < 3; attempt++)
        {
            TaskState? next;
            lock (_room.SyncRoot) next = Scheduler.NextTask(_room.State, self);
            if (next is null)
            {
                await PostIdleAsync(self, ct);
                return HookResult.None;
            }
            var outcome = await _room.ClaimTaskAsync(next.Id, ct);
            if (outcome.Result != ClaimResult.Granted) continue;
            lock (_room.SyncRoot)
            {
                _block = (next.Id, OwnSeq(_room.State, self));
                config = Integration(_room.State.Config);
            }
            return HookResult.Block(
                $"Your next task: {next.Id} '{Title(next)}' (lane {RoomText.Clean(next.Lane, 40)}, prio {next.Prio})\n\n{RoomText.DataNotice}\n\n{RoomText.Clean(next.Detail, 3000)}\n\nIntegration: {config}");
        }
        return HookResult.None;
    }

    private async Task PostIdleAsync(SessionRef self, CancellationToken ct)
    {
        long last;
        lock (_room.SyncRoot) last = _room.State.LastSeq;
        if (_idleSeq == last) return;
        await _room.PostAndWaitAsync(new RoomEvent { T = EventTypes.Note, Text = $"{self.Sender} idle" }, FoldWait, ct);
        lock (_room.SyncRoot) _idleSeq = _room.State.LastSeq;
    }

    private static string Title(TaskState t) => RoomText.Clean(t.Title, 120).ReplaceLineEndings(" ");

    internal static string Integration(RoomConfig c)
    {
        var baseBranch = RoomText.Clean(c.Base, 80).ReplaceLineEndings(" ");
        var check = RoomText.Clean(c.Check, 300).ReplaceLineEndings(" ");
        var run = check.Length == 0
            ? "no check command configured; ask your human or set_config"
            : $"`{check}`";
        return c.Mode switch
        {
            "pr" =>
                $"1. Run the check: {run}. 2. `git fetch` and rebase onto origin/{baseBranch}, then re-run the check. 3. Push the branch (`git push -u origin HEAD`) and open a PR with `gh pr create --base {baseBranch}`. 4. Call task_done with the PR URL in the summary.",
            "trunk" =>
                $"1. Run the check: {run}. 2. Commit your small change, `git fetch` and rebase onto origin/{baseBranch}. 3. Push directly with `git push origin HEAD:{baseBranch}` (fast-forward only, never force). 4. Call task_done with sha, branch {baseBranch} and files (git diff --name-only <old>..<sha>).",
            _ =>
                $"1. Run the check: {run}. 2. `git fetch`. 3. Rebase onto origin/{baseBranch}. 4. Re-run the check. 5. `git push origin HEAD:{baseBranch}` (fast-forward only, never force). If it is rejected, re-fetch, rebase and re-check, up to 3 times, else call task_release with reason \"merge blocked\". 6. Call task_done with sha, branch {baseBranch} and files (git diff --name-only <old>..<sha>).",
        };
    }

    private HookResult SessionStart(HookInput input)
    {
        if (_room.Revoked) return HookResult.Context("SessionStart", RevokedText);
        lock (_room.SyncRoot) _delivery.SkipTo(_room.State);
        var step = NextStep(input.Cwd);
        _lastStep = step;
        return HookResult.Context("SessionStart", Summary(input.Cwd, false, step));
    }

    internal string Summary(string? cwd, bool full) => Summary(cwd, full, _room.Revoked ? null : NextStep(cwd));

    private string Summary(string? cwd, bool full, string? step)
    {
        if (_room.Revoked) return RevokedText;
        var sb = new StringBuilder();
        lock (_room.SyncRoot)
        {
            var st = _room.State;
            var self = _room.Self;
            var lane = Delivery.LaneOf(st, self);
            if (full)
            {
                sb.AppendLine(RoomText.DataNotice);
                sb.AppendLine();
            }
            sb.AppendLine($"dotcowork room: {Line(_room.RoomName, 80)}");
            sb.AppendLine($"You are {self.Sender}, lane {(lane is { Length: > 0 } ? Line(lane, 40) : "—")}.");
            if (!full)
            {
                sb.AppendLine();
                sb.AppendLine(RoomText.DataNotice);
            }
            if (!string.IsNullOrWhiteSpace(st.Brief)) sb.AppendLine($"\nBrief:\n{RoomText.Clean(st.Brief, 1500)}");
            if (full)
                sb.AppendLine($"\nConfig: base {Line(st.Config.Base, 80)}, mode {Line(st.Config.Mode, 20)}, auto-approve requests {(st.Config.AutoApproveRequests ? "on" : "off")}, check: {(st.Config.Check.Length == 0 ? "none" : Line(st.Config.Check, 300))}");
            var current = Scheduler.CurrentTask(st, self);
            sb.AppendLine(current is null ? "\nCurrent task: none" : $"\nCurrent task: {TaskLine(current)}");
            var open = st.Tasks.Values.Where(t => t.Status == TaskStatus.Open)
                .OrderBy(t => t.Prio).ThenBy(t => t.AddedSeq).ThenBy(t => t.Id, StringComparer.Ordinal).ToList();
            if (open.Count > 0)
            {
                sb.AppendLine($"\nOpen tasks ({open.Count}):");
                foreach (var t in open.Take(10)) sb.AppendLine($"- {TaskLine(t)}");
                if (open.Count > 10) sb.AppendLine($"+{open.Count - 10} more");
            }
            var blocked = st.Tasks.Values.Where(t => t.Status == TaskStatus.Blocked)
                .OrderBy(t => t.AddedSeq).ThenBy(t => t.Id, StringComparer.Ordinal).ToList();
            if (blocked.Count > 0)
            {
                sb.AppendLine("\nBlocked (need a human):");
                foreach (var t in blocked) sb.AppendLine($"- {TaskLine(t)}");
            }
            if (full)
            {
                var own = Scheduler.ClaimsOf(st, self).ToList();
                if (own.Count > 0)
                {
                    sb.AppendLine("\nYour claims:");
                    foreach (var c in own.Take(30)) sb.AppendLine($"- {Line(c.Pattern, 120)}{(c.TaskId is null ? "" : $" for {Line(c.TaskId, 40)}")}");
                }
            }
            var claims = st.Claims.Where(c => c.Holder != self && StaleMinutes(c.Holder, self) is null)
                .OrderBy(c => c.Seq).ToList();
            if (claims.Count > 0)
            {
                sb.AppendLine("\nClaims by others:");
                foreach (var c in claims.Take(30))
                    sb.AppendLine($"- {Line(c.Pattern, 120)} by {Line(c.Holder.Sender, 60)}{(c.TaskId is null ? "" : $" for {Line(c.TaskId, 40)}")}");
                if (claims.Count > 30) sb.AppendLine($"+{claims.Count - 30} more");
            }
            if (full)
            {
                if (st.Merges.Count > 0)
                {
                    var head = st.Merges[^1];
                    sb.AppendLine($"\nHead: {Delivery.Short(head.Sha)} merged by {Line(head.Sender, 60)} ({Line(head.Branch, 80)})");
                }
                var feed = st.Feed.TakeLast(20).ToList();
                if (feed.Count > 0)
                {
                    sb.AppendLine("\nRecent activity:");
                    foreach (var f in feed) sb.AppendLine($"- {Line(f.Sender, 60)}: {Line(f.Summary, 160)}");
                }
            }
        }
        if (step is not null) sb.AppendLine($"\nNext step: {step}");
        return RoomText.Truncate(sb.ToString().TrimEnd(), full ? 12000 : 8000);
    }

    private static string Line(string text, int max) => RoomText.Clean(text, max).ReplaceLineEndings(" ");

    private static string TaskLine(TaskState t) =>
        $"{Line(t.Id, 40)} '{Title(t)}' (lane {Line(t.Lane, 40)}, prio {t.Prio})";

    public async Task<string> OnStatusAsync(JsonElement statusInput, CancellationToken ct)
    {
        try
        {
            if (UsageGuard.FiveHour(statusInput) is { } w)
            {
                _usedPercent = w.UsedPercent;
                if (w.UsedPercent >= UsageGuard.PausePercent) await PauseForUsageAsync(w, ct);
            }
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
        }
        lock (_room.SyncRoot) return StatusLine.Render(_room.State, _room.Self, _room.RoomName);
    }

    private async Task PauseForUsageAsync(UsageWindow w, CancellationToken ct)
    {
        SessionRef self;
        lock (_room.SyncRoot)
        {
            self = _room.Self;
            if (Scheduler.IsPaused(_room.State, self, out _)) return;
        }
        if (_usageWindow == w.ResetsAt || Interlocked.Exchange(ref _posting, 1) == 1) return;
        try
        {
            var e = new RoomEvent { T = EventTypes.Pause, Target = self.Sender, Reason = "usage", Until = w.ResetsAt + UsageGrace };
            if (await _room.PostAndWaitAsync(e, FoldWait, ct)) _usageWindow = w.ResetsAt;
        }
        finally
        {
            Volatile.Write(ref _posting, 0);
        }
    }

    public async Task<HookResult> WaitForWorkAsync(CancellationToken ct)
    {
        var deadline = _time.GetUtcNow() + WaiterCap;
        TaskCompletionSource? armed = null;
        void OnChanged() => Volatile.Read(ref armed)?.TrySetResult();
        string? baseNext;
        long baseSeq;
        bool sawPause;
        lock (_room.SyncRoot)
        {
            var self = _room.Self;
            baseSeq = _room.State.LastSeq;
            sawPause = Scheduler.IsPaused(_room.State, self, out _);
            baseNext = Scheduler.NextTask(_room.State, self)?.Id;
        }
        _room.Changed += OnChanged;
        try
        {
            while (true)
            {
                var arm = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                Volatile.Write(ref armed, arm);
                var now = _time.GetUtcNow();
                if (now >= deadline) return HookResult.None;
                var wake = Evaluate(baseNext, baseSeq, ref sawPause, out var until);
                if (wake is not null) return new HookResult(2, null, wake);
                var wait = deadline - now;
                if (until is { } u)
                {
                    if (now >= u)
                    {
                        if (await ResumeSelfAsync(ct)) return new HookResult(2, null, "Usage window reset; continue your task.");
                        wait = TimeSpan.FromSeconds(5);
                    }
                    else if (u - now < wait) wait = u - now;
                }
                try { await arm.Task.WaitAsync(wait, _time, ct); }
                catch (TimeoutException) { }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return HookResult.None;
        }
        finally
        {
            _room.Changed -= OnChanged;
        }
    }

    private async Task<bool> ResumeSelfAsync(CancellationToken ct)
    {
        try
        {
            string target;
            lock (_room.SyncRoot) target = _room.Self.Sender;
            return await _room.PostAndWaitAsync(new RoomEvent { T = EventTypes.Resume, Target = target }, FoldWait, ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }

    private string? Evaluate(string? baseNext, long baseSeq, ref bool sawPause, out DateTimeOffset? usageUntil)
    {
        usageUntil = null;
        lock (_room.SyncRoot)
        {
            var st = _room.State;
            var self = _room.Self;
            if (Scheduler.EffectivePause(st, self) is { } p)
            {
                sawPause = true;
                if (p.Target == self.Sender && st.PauseDetails.TryGetValue(p.Target, out var d) && d.Reason == "usage")
                    usageUntil = d.Until;
                return null;
            }
            if (sawPause) return "Resumed; continue your task.";
            if (_room.IsHuman) return null;
            if (Scheduler.CurrentTask(st, self) is null && Scheduler.NextTask(st, self) is { } next && next.Id != baseNext)
                return $"New task {Line(next.Id, 40)} '{Title(next)}' is available.";
            if (st.Notes.FirstOrDefault(n => n.Seq > baseSeq && Delivery.Addressed(n, st, self)) is { } note)
                return $"New note from {Line(note.Sender, 60)}.";
            return null;
        }
    }
}
