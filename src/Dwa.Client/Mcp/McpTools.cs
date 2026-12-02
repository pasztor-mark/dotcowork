using System.Text.Json;
using Dwa.Client.Cli;
using Dwa.Client.Engine;
using Dwa.Client.Hooks;
using Dwa.Protocol;
using Dwa.Protocol.Events;
using Dwa.Protocol.Fold;
using static Dwa.Client.Mcp.McpJson;
using TaskStatus = Dwa.Protocol.Fold.TaskStatus;

namespace Dwa.Client.Mcp;

internal static class McpTools
{
    public const string NotInRoom = "Not in a dotcowork room. Run `npx dotcowork join <link>` in a terminal.";
    internal static readonly HashSet<string> DialogTools = ["approve_tasks", "drop_task", "edit_task", "pause_session", "resume_session"];
    public const string Unreachable = "room unreachable, retry";
    private static readonly TimeSpan FoldWait = TimeSpan.FromSeconds(3);
    private const int MaxTasks = 50;

    private static readonly string[] Schemas =
    [
        """
        {"name":"room_state","description":"Show the room: brief, config, your lane and task, open tasks, live claims, recent activity and the head sha, plus a Next step line. Call this first and follow the Next step.",
         "inputSchema":{"type":"object","properties":{},"additionalProperties":false}}
        """,
        """
        {"name":"post_brief","description":"Replace the room brief (what the team is building).",
         "inputSchema":{"type":"object","properties":{"text":{"type":"string","description":"Brief text, up to 8000 bytes."}},"required":["text"],"additionalProperties":false}}
        """,
        """
        {"name":"set_lane","description":"Set your person's lane (the area you work on, for example frontend).",
         "inputSchema":{"type":"object","properties":{"lane":{"type":"string"},"desc":{"type":"string","description":"One line about the lane."}},"required":["lane"],"additionalProperties":false}}
        """,
        """
        {"name":"set_config","description":"Change room integration settings. Give at least one field.",
         "inputSchema":{"type":"object","properties":{"base":{"type":"string","description":"Base branch."},"check":{"type":"string","description":"Check command run before merging."},"mode":{"type":"string","enum":["agent-merge","pr","trunk"]},"autoApproveRequests":{"type":"boolean"}},"additionalProperties":false}}
        """,
        """
        {"name":"propose_tasks","description":"Propose tasks. A human must approve them before anyone works on them; call approve_tasks with their ids to ask your human now. taskId is assigned when omitted.",
         "inputSchema":{"type":"object","properties":{"tasks":{"type":"array","minItems":1,"maxItems":50,"items":{"type":"object","properties":{"taskId":{"type":"string"},"title":{"type":"string"},"detail":{"type":"string"},"lane":{"type":"string"},"prio":{"type":"integer","minimum":1,"maximum":3,"description":"1 is most urgent."},"deps":{"type":"array","items":{"type":"string"}}},"required":["title","detail","lane","prio"],"additionalProperties":false}}},"required":["tasks"],"additionalProperties":false}}
        """,
        """
        {"name":"claim_task","description":"Claim an open task. Returns granted or lost to <holder>.",
         "inputSchema":{"type":"object","properties":{"taskId":{"type":"string"}},"required":["taskId"],"additionalProperties":false}}
        """,
        """
        {"name":"claim_paths","description":"Claim files or globs (repo-relative) before editing. Returns granted or lost to <holder>. Use takeover with the claim seq only for a stale holder.",
         "inputSchema":{"type":"object","properties":{"paths":{"type":"array","minItems":1,"maxItems":50,"items":{"type":"string"}},"takeover":{"type":"integer","description":"Seq of a stale claim to take over."}},"required":["paths"],"additionalProperties":false}}
        """,
        """
        {"name":"release_paths","description":"Release path claims you hold.",
         "inputSchema":{"type":"object","properties":{"paths":{"type":"array","minItems":1,"maxItems":50,"items":{"type":"string"}}},"required":["paths"],"additionalProperties":false}}
        """,
        """
        {"name":"task_done","description":"Finish your task. After pushing, pass sha, branch and files so others know main moved; they are recorded as a merge before the task is closed.",
         "inputSchema":{"type":"object","properties":{"taskId":{"type":"string"},"summary":{"type":"string"},"sha":{"type":"string"},"branch":{"type":"string"},"files":{"type":"array","items":{"type":"string"}}},"required":["taskId","summary"],"additionalProperties":false}}
        """,
        """
        {"name":"task_release","description":"Give your task back with a reason. A task released twice becomes blocked and needs a human.",
         "inputSchema":{"type":"object","properties":{"taskId":{"type":"string"},"reason":{"type":"string"}},"required":["taskId","reason"],"additionalProperties":false}}
        """,
        """
        {"name":"request","description":"Ask another lane for work (a cross-lane task).",
         "inputSchema":{"type":"object","properties":{"lane":{"type":"string"},"title":{"type":"string"},"detail":{"type":"string"}},"required":["lane","title","detail"],"additionalProperties":false}}
        """,
        """
        {"name":"note","description":"Post a note to the room, or to one session, person or lane with to.",
         "inputSchema":{"type":"object","properties":{"text":{"type":"string"},"to":{"type":"string"}},"required":["text"],"additionalProperties":false}}
        """,
        """
        {"name":"pause_self","description":"Pause your own session.",
         "inputSchema":{"type":"object","properties":{},"additionalProperties":false}}
        """,
        """
        {"name":"resume_self","description":"Resume your own session after you paused it. A pause by a human cannot be lifted this way.",
         "inputSchema":{"type":"object","properties":{},"additionalProperties":false}}
        """,
        """
        {"name":"approve_tasks","description":"Asks your human to confirm in a dialog. Approve proposed or blocked tasks. Without taskIds it offers the proposed tasks in your lane or proposed by your person. Pass claim to claim one of the approved tasks afterwards.",
         "inputSchema":{"type":"object","properties":{"taskIds":{"type":"array","minItems":1,"maxItems":50,"items":{"type":"string"}},"claim":{"type":"string","description":"One of the task ids, claimed for you once approved."}},"additionalProperties":false}}
        """,
        """
        {"name":"drop_task","description":"Asks your human to confirm in a dialog. Drop a task that is not done.",
         "inputSchema":{"type":"object","properties":{"taskId":{"type":"string"},"reason":{"type":"string"}},"required":["taskId","reason"],"additionalProperties":false}}
        """,
        """
        {"name":"edit_task","description":"Asks your human to confirm in a dialog. Change a task's title, detail, lane, priority or dependencies. Give at least one field.",
         "inputSchema":{"type":"object","properties":{"taskId":{"type":"string"},"title":{"type":"string"},"detail":{"type":"string"},"lane":{"type":"string"},"prio":{"type":"integer","minimum":1,"maximum":3,"description":"1 is most urgent."},"deps":{"type":"array","items":{"type":"string"}}},"required":["taskId"],"additionalProperties":false}}
        """,
        """
        {"name":"pause_session","description":"Asks your human to confirm in a dialog. Pause another session, a person or everyone (*). Use pause_self for this session.",
         "inputSchema":{"type":"object","properties":{"target":{"type":"string","description":"*, a person, or person/slot."}},"required":["target"],"additionalProperties":false}}
        """,
        """
        {"name":"resume_session","description":"Asks your human to confirm in a dialog. Resume a paused session, person or everyone (*).",
         "inputSchema":{"type":"object","properties":{"target":{"type":"string","description":"*, a person, or person/slot."}},"required":["target"],"additionalProperties":false}}
        """,
    ];

    public static readonly IReadOnlyList<JsonDocument> All = Schemas.Select(s => JsonDocument.Parse(s)).ToArray();

    public static async Task<string> CallAsync(string name, JsonElement a, McpRoom room, string? cwd, Elicit elicit, CancellationToken ct)
    {
        var s = room.Session;
        if (s.Revoked) throw new ToolException("Removed from the dotcowork room. Ask your human.");
        switch (name)
        {
            case "room_state":
                return room.Decider.Summary(cwd, true);
            case "post_brief":
                await PostAsync(s, new RoomEvent { T = EventTypes.Brief, Text = String(a, "text") }, ct);
                return "Brief posted.";
            case "set_lane":
                await PostAsync(s, new RoomEvent { T = EventTypes.Lane, Lane = String(a, "lane"), Desc = OptString(a, "desc") }, ct);
                return "Lane set.";
            case "set_config":
                await PostAsync(s, new RoomEvent
                {
                    T = EventTypes.Config, Base = OptString(a, "base"), Check = OptString(a, "check"),
                    Mode = OptString(a, "mode"), AutoApproveRequests = OptBool(a, "autoApproveRequests"),
                }, ct);
                return "Config updated.";
            case "propose_tasks":
                return await ProposeAsync(s, a, ct);
            case "claim_task":
            {
                var id = String(a, "taskId");
                return Outcome(await s.ClaimTaskAsync(id, ct));
            }
            case "claim_paths":
            {
                var paths = Normalize(Strings(a, "paths"), room, cwd);
                string? taskId;
                lock (s.SyncRoot) taskId = Scheduler.CurrentTask(s.State, s.Self)?.Id;
                Check(new RoomEvent { T = EventTypes.Claim, Paths = paths, TaskId = taskId, Takeover = OptLong(a, "takeover") });
                return Outcome(await s.ClaimPathsAsync(paths, taskId, OptLong(a, "takeover"), ct));
            }
            case "release_paths":
                await PostAsync(s, new RoomEvent { T = EventTypes.Release, Paths = Normalize(Strings(a, "paths"), room, cwd) }, ct);
                return "Released.";
            case "task_done":
                return await DoneAsync(room, a, cwd, ct);
            case "task_release":
                return await ReleaseAsync(s, a, ct);
            case "request":
                return await RequestAsync(s, a, ct);
            case "note":
                await PostAsync(s, new RoomEvent { T = EventTypes.Note, Text = String(a, "text"), To = OptString(a, "to") }, ct);
                return "Note posted.";
            case "pause_self":
            {
                var target = s.Self.Sender;
                await PostAsync(s, new RoomEvent { T = EventTypes.Pause, Target = target }, ct);
                return "Paused. Tool calls are blocked until you resume or a human resumes you.";
            }
            case "resume_self":
                return await ResumeAsync(s, ct);
            case "approve_tasks":
                return await ApproveAsync(s, a, elicit, ct);
            case "drop_task":
                return await DropAsync(s, a, elicit, ct);
            case "edit_task":
                return await EditAsync(s, a, elicit, ct);
            case "pause_session":
                return await PauseAsync(s, a, elicit, ct);
            case "resume_session":
                return await ResumeSessionAsync(s, a, elicit, ct);
            default:
                throw new ToolException($"unknown tool {name}");
        }
    }

    private static RoomEvent Check(RoomEvent e)
    {
        var probe = e with { Id = Guid.NewGuid().ToString("D"), Sid = B64Url.Encode(new byte[16]) };
        if (EventCodec.Decode(EventCodec.Encode(probe)).Event is null)
            throw new ToolException("invalid arguments: check required fields, lengths and values (prio 1-3, task ids A-Z a-z 0-9 and -, up to 32 chars)");
        return e;
    }

    private static async Task PostAsync(IRoomSession s, RoomEvent e, CancellationToken ct)
    {
        if (!await s.PostAndWaitAsync(Check(e), FoldWait, ct)) throw new ToolException(Unreachable);
    }

    private static string Outcome(ClaimOutcome o) => o.Result switch
    {
        ClaimResult.Granted => "granted",
        ClaimResult.Lost => o.Holder is { } h ? $"lost to {RoomText.Clean(h, 60).ReplaceLineEndings(" ")}" : "lost",
        _ => throw new ToolException(Unreachable),
    };

    private static string[] Normalize(string[] paths, McpRoom room, string? cwd)
    {
        var dir = cwd ?? Environment.CurrentDirectory;
        var root = room.Decider.RepoRoot(dir) ?? dir;
        return paths.Select(p => PathPattern.Normalize(p, root)
            ?? throw new ToolException($"path '{RoomText.Clean(p, 80)}' must be inside the repo")).ToArray();
    }

    private static string NextId(HashSet<string> used)
    {
        var n = 1;
        while (used.Contains($"T{n}")) n++;
        var id = $"T{n}";
        used.Add(id);
        return id;
    }

    private static async Task<string> ProposeAsync(IRoomSession s, JsonElement a, CancellationToken ct)
    {
        if (a.ValueKind != JsonValueKind.Object || !a.TryGetProperty("tasks", out var list) || list.ValueKind != JsonValueKind.Array
            || list.GetArrayLength() is 0 or > MaxTasks)
            throw new ToolException($"tasks must be an array of 1-{MaxTasks} items");
        HashSet<string> used;
        lock (s.SyncRoot) used = [.. s.State.Tasks.Keys];
        var explicitIds = list.EnumerateArray().Select(t => OptString(t, "taskId")).Where(i => i is not null).ToList();
        foreach (var id in explicitIds)
            if (!used.Add(id!)) throw new ToolException($"task {id} already exists or is repeated");
        var events = new List<RoomEvent>();
        foreach (var t in list.EnumerateArray())
        {
            var id = OptString(t, "taskId") ?? NextId(used);
            events.Add(Check(new RoomEvent
            {
                T = EventTypes.TaskAdd, TaskId = id, Title = String(t, "title"), Detail = OptString(t, "detail") ?? "",
                Lane = String(t, "lane"), Prio = OptInt(t, "prio") ?? 2, Deps = OptStrings(t, "deps"),
            }));
        }
        foreach (var e in events) await PostAsync(s, e, ct);
        return $"Proposed {string.Join(", ", events.Select(e => e.TaskId))}. A human must approve them before anyone works on them.";
    }

    private static string RequireHeld(IRoomSession s, string taskId)
    {
        lock (s.SyncRoot)
            if (!s.State.Tasks.TryGetValue(taskId, out var t) || t.Status != TaskStatus.Claimed || t.Holder != s.Self)
                throw new ToolException($"{taskId} is not claimed by you");
        return taskId;
    }

    private static async Task<string> DoneAsync(McpRoom room, JsonElement a, string? cwd, CancellationToken ct)
    {
        var s = room.Session;
        var id = RequireHeld(s, String(a, "taskId"));
        var summary = String(a, "summary");
        var sha = OptString(a, "sha");
        var branch = OptString(a, "branch");
        var files = OptStrings(a, "files");
        RoomEvent? merged = null;
        if (sha is not null)
        {
            var missing = new[] { branch is null ? "branch" : null, files is null ? "files" : null }.Where(m => m is not null).ToList();
            if (missing.Count > 0) throw new ToolException($"sha needs {string.Join(" and ", missing)} too (git diff --name-only <old>..<sha> lists the files)");
            merged = Check(new RoomEvent { T = EventTypes.Merged, TaskId = id, Sha = sha, Branch = branch, Files = Normalize(files!, room, cwd) });
        }
        var done = Check(new RoomEvent { T = EventTypes.TaskDone, TaskId = id, Summary = summary, Sha = sha });
        if (merged is not null) await PostAsync(s, merged, ct);
        await PostAsync(s, done, ct);
        return $"{id} done.";
    }

    private static async Task<string> ReleaseAsync(IRoomSession s, JsonElement a, CancellationToken ct)
    {
        var id = RequireHeld(s, String(a, "taskId"));
        await PostAsync(s, new RoomEvent { T = EventTypes.TaskRelease, TaskId = id, Reason = String(a, "reason") }, ct);
        lock (s.SyncRoot)
            return s.State.Tasks[id].Status == TaskStatus.Blocked ? $"{id} released and now blocked; a human must look at it." : $"{id} released.";
    }

    private static async Task<string> RequestAsync(IRoomSession s, JsonElement a, CancellationToken ct)
    {
        string id;
        SessionRef self;
        lock (s.SyncRoot)
        {
            self = s.Self;
            id = NextId([.. s.State.Tasks.Keys]);
        }
        await PostAsync(s, new RoomEvent
        {
            T = EventTypes.TaskAdd, TaskId = id, Title = String(a, "title"), Detail = OptString(a, "detail") ?? "",
            Lane = String(a, "lane"), Prio = 2, RequestedBy = self.Sender,
        }, ct);
        lock (s.SyncRoot)
            return s.State.Tasks.TryGetValue(id, out var t) && t.Status == TaskStatus.Open
                ? $"Request {id} posted and approved automatically."
                : $"Request {id} posted; a human must approve it.";
    }

    private static async Task<string> ResumeAsync(IRoomSession s, CancellationToken ct)
    {
        SessionRef self;
        lock (s.SyncRoot)
        {
            self = s.Self;
            if (Scheduler.EffectivePause(s.State, self) is not { } p) return "Not paused.";
            var usage = s.State.PauseDetails.TryGetValue(p.Target, out var d) && d.Reason == "usage";
            if (p.Target != self.Sender || p.By != self.Sender || usage)
                throw new ToolException(usage
                    ? "Paused to keep usage headroom; you resume automatically after the window resets."
                    : $"Paused by {p.By}; only a human can resume you.");
        }
        await PostAsync(s, new RoomEvent { T = EventTypes.Resume, Target = self.Sender }, ct);
        return "Resumed.";
    }

    private const string DeclinedText = "Your human declined; nothing was changed. Don't retry unless they ask.";
    private const string TimedOutText = "No answer from your human within 10 minutes; nothing was changed.";
    private static readonly JsonElement EmptySchema = JsonDocument.Parse("""{"type":"object","properties":{}}""").RootElement;
    private static readonly HashSet<TaskStatus> Awaiting = [TaskStatus.Proposed, TaskStatus.Blocked];

    private sealed record Pending(string Id, string Title, string Lane, int Prio);

    private static string Line(string text, int max) => RoomText.Clean(text, max).ReplaceLineEndings(" ");

    private static string Quote(string text, int max) => "'" + Line(text, max).Replace("'", "'\\''") + "'";

    private static async Task<string> ConfirmAsync(string message, JsonElement schema, string cli, Elicit elicit, Func<JsonElement, Task<string>> accepted, CancellationToken ct)
    {
        var r = await elicit(message, schema, ct);
        return r.Action switch
        {
            ElicitAction.Accept => await accepted(r.Content),
            ElicitAction.Decline or ElicitAction.Cancel => DeclinedText,
            ElicitAction.TimedOut => TimedOutText,
            _ => throw new ToolException($"This needs your human's confirmation, and this client can't show a dialog. Ask them to run `{cli}` in a terminal or use /room ui."),
        };
    }

    private static async Task<string> PostHumanAsync(IRoomSession s, RoomEvent e, string result, CancellationToken ct)
    {
        await PostAsync(s, e, ct);
        return result;
    }

    private static TaskState Existing(IRoomSession s, string id)
    {
        lock (s.SyncRoot)
            return s.State.Tasks.TryGetValue(id, out var t) ? Copy(t) : throw new ToolException($"unknown task {RoomText.Clean(id, 40)}");
    }

    private static TaskState Copy(TaskState t) => new()
    {
        Id = t.Id, Title = t.Title, Detail = t.Detail, Lane = t.Lane, Prio = t.Prio, Deps = t.Deps, Status = t.Status,
    };

    private static JsonElement ApproveSchema(IEnumerable<Pending> tasks)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("type", "object");
            w.WriteStartObject("properties");
            foreach (var t in tasks)
            {
                w.WriteStartObject(t.Id);
                w.WriteString("type", "boolean");
                w.WriteString("title", $"{t.Id} · lane {Line(t.Lane, 40)} · prio {t.Prio}");
                w.WriteString("description", Line(t.Title, 120));
                w.WriteBoolean("default", true);
                w.WriteEndObject();
            }
            w.WriteEndObject();
            w.WriteEndObject();
        }
        return JsonDocument.Parse(ms.ToArray()).RootElement.Clone();
    }

    private static async Task<string> ApproveAsync(IRoomSession s, JsonElement a, Elicit elicit, CancellationToken ct)
    {
        var ids = OptStrings(a, "taskIds")?.Distinct().ToArray();
        var claim = OptString(a, "claim");
        if (ids is { Length: 0 or > MaxTasks }) throw new ToolException($"taskIds must be 1-{MaxTasks} ids");
        List<Pending> tasks;
        lock (s.SyncRoot)
        {
            var state = s.State;
            if (ids is null)
                tasks = state.Tasks.Values.Where(t => Awaiting.Contains(t.Status) && Delivery.Mine(state, s.Self, t))
                    .OrderBy(t => t.AddedSeq).Select(t => new Pending(t.Id, t.Title, t.Lane, t.Prio)).ToList();
            else
            {
                var bad = ids.Where(i => !state.Tasks.TryGetValue(i, out var t) || !Awaiting.Contains(t.Status)).ToList();
                if (bad.Count > 0)
                    throw new ToolException($"not awaiting approval or unknown: {string.Join(", ", bad.Select(b => RoomText.Clean(b, 40).ReplaceLineEndings(" ")))}");
                tasks = ids.Select(i => state.Tasks[i]).Select(t => new Pending(t.Id, t.Title, t.Lane, t.Prio)).ToList();
            }
        }
        if (tasks.Count == 0) return "Nothing to approve.";
        var all = tasks.Select(t => t.Id).ToArray();
        if (claim is not null && !all.Contains(claim)) throw new ToolException("claim must be one of the task ids being approved");
        return await ConfirmAsync("Approve these room tasks?", ApproveSchema(tasks), $"dcw approve {string.Join(' ', all)}", elicit, async content =>
        {
            var ticked = all.Where(i => content.ValueKind == JsonValueKind.Object && content.TryGetProperty(i, out var v) && v.ValueKind == JsonValueKind.True).ToList();
            List<string> approve;
            lock (s.SyncRoot)
                approve = ticked.Where(i => s.State.Tasks.TryGetValue(i, out var t) && Awaiting.Contains(t.Status)).ToList();
            var skipped = ticked.Except(approve).ToList();
            if (approve.Count > 0)
                await PostAsync(s, new RoomEvent { T = EventTypes.TaskApprove, TaskIds = [.. approve], Human = true }, ct);
            var text = approve.Count > 0 ? $"Approved {string.Join(", ", approve)}." : "Nothing approved.";
            if (skipped.Count > 0) text += $" Skipped (no longer awaiting approval): {string.Join(", ", skipped)}.";
            if (claim is null) return text;
            if (!approve.Contains(claim)) return text + $" {claim} was not approved, so it was not claimed.";
            var o = await s.ClaimTaskAsync(claim, ct);
            return text + o.Result switch
            {
                ClaimResult.Granted => $" Claimed {claim}.",
                ClaimResult.Lost => $" Claim on {claim} lost to {Line(o.Holder ?? "another session", 60)}.",
                _ => throw new ToolException(Unreachable),
            };
        }, ct);
    }

    private static async Task<string> DropAsync(IRoomSession s, JsonElement a, Elicit elicit, CancellationToken ct)
    {
        var t = Existing(s, String(a, "taskId"));
        if (t.Status is TaskStatus.Done or TaskStatus.Dropped) throw new ToolException($"{t.Id} is already {t.Status.ToString().ToLowerInvariant()}");
        var reason = RoomText.Clean(String(a, "reason"), 300);
        var e = Check(new RoomEvent { T = EventTypes.TaskDrop, TaskId = t.Id, Reason = reason, Human = true });
        return await ConfirmAsync($"Drop {t.Id} '{Line(t.Title, 120)}'? Reason: {reason}", EmptySchema,
            $"dcw drop {t.Id} {Quote(reason, 300)}", elicit, _ => PostHumanAsync(s, e, $"Dropped {t.Id}.", ct), ct);
    }

    private static string? Shown(string field, string? value, int max)
    {
        if (value is null) return null;
        var shown = Line(value, int.MaxValue);
        return shown.Length <= max ? shown : throw new ToolException($"{field} must be at most {max} characters");
    }

    private static async Task<string> EditAsync(IRoomSession s, JsonElement a, Elicit elicit, CancellationToken ct)
    {
        var t = Existing(s, String(a, "taskId"));
        var title = Shown("title", OptString(a, "title"), 120);
        var detail = Shown("detail", OptString(a, "detail"), 200);
        var lane = Shown("lane", OptString(a, "lane"), 40);
        var prio = OptInt(a, "prio");
        var deps = OptStrings(a, "deps");
        Shown("deps", deps is null ? null : string.Join(", ", deps), 200);
        var e = Check(new RoomEvent { T = EventTypes.TaskEdit, TaskId = t.Id, Title = title, Detail = detail, Lane = lane, Prio = prio, Deps = deps, Human = true });
        var lines = new List<string>();
        if (title is not null) lines.Add($"title: {Line(t.Title, 120)} → {Line(title, 120)}");
        if (detail is not null) lines.Add($"detail: {Line(t.Detail, 200)} → {Line(detail, 200)}");
        if (lane is not null) lines.Add($"lane: {Line(t.Lane, 40)} → {Line(lane, 40)}");
        if (prio is not null) lines.Add($"prio: {t.Prio} → {prio}");
        if (deps is not null) lines.Add($"deps: {Line(string.Join(", ", t.Deps), 200)} → {Line(string.Join(", ", deps), 200)}");
        var cli = $"dcw edit {t.Id}"
            + (title is null ? "" : $" --title {Quote(title, 120)}")
            + (prio is null ? "" : $" --prio {prio}")
            + (lane is null ? "" : $" --lane {Quote(lane, 40)}");
        var message = $"Edit {t.Id} '{Line(t.Title, 120)}'?" + string.Concat(lines.Select(l => "\n" + l));
        return await ConfirmAsync(message, EmptySchema, cli, elicit, _ => PostHumanAsync(s, e, $"Edited {t.Id}.", ct), ct);
    }

    private static string RequireTarget(JsonElement a)
    {
        var target = String(a, "target");
        return Commands.TargetRx().IsMatch(target) ? target : throw new ToolException("The target must be *, a person, or person/slot.");
    }

    private static async Task<string> PauseAsync(IRoomSession s, JsonElement a, Elicit elicit, CancellationToken ct)
    {
        var target = RequireTarget(a);
        if (target == s.Self.Sender) throw new ToolException("Use pause_self to pause this session.");
        var e = Check(new RoomEvent { T = EventTypes.Pause, Target = target, Human = true });
        return await ConfirmAsync($"Pause {target}?", EmptySchema, $"dcw pause {target}", elicit, _ => PostHumanAsync(s, e, $"Paused {target}.", ct), ct);
    }

    private static async Task<string> ResumeSessionAsync(IRoomSession s, JsonElement a, Elicit elicit, CancellationToken ct)
    {
        var target = RequireTarget(a);
        var e = Check(new RoomEvent { T = EventTypes.Resume, Target = target, Human = true });
        return await ConfirmAsync($"Resume {target}?", EmptySchema, $"dcw resume {target}", elicit, _ => PostHumanAsync(s, e, $"Resumed {target}.", ct), ct);
    }
}
