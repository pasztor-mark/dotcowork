using Dwa.Protocol.Events;

namespace Dwa.Protocol.Fold;

public static class Fold
{
    private const int FeedLimit = 500;
    private const int SummaryLimit = 120;

    public static void CountUnreadable(RoomState s, DecodeError error)
    {
        switch (error)
        {
            case DecodeError.Malformed or DecodeError.Invalid: s.Unreadable++; break;
            case DecodeError.UnknownVersion or DecodeError.UnknownType: s.Unknown++; break;
        }
    }

    public static void Apply(RoomState s, long seq, string sender, DateTimeOffset time, RoomEvent e)
    {
        if (seq <= s.LastSeq || !s.SeenIds.Add(e.Id)) return;
        s.LastSeq = seq;
        var who = new SessionRef(sender, e.Sid);
        switch (e.T)
        {
            case EventTypes.Brief: s.Brief = e.Text; break;
            case EventTypes.Config: ApplyConfig(s, e); break;
            case EventTypes.Lane: s.Lanes[who.Person] = (e.Lane!, e.Desc); break;
            case EventTypes.TaskAdd: TaskAdd(s, seq, who, e); break;
            case EventTypes.TaskEdit: TaskEdit(s, who, e); break;
            case EventTypes.TaskApprove: TaskApprove(s, e); break;
            case EventTypes.TaskDrop: TaskDrop(s, e); break;
            case EventTypes.TaskClaim: TaskClaim(s, who, e); break;
            case EventTypes.TaskRelease: TaskRelease(s, seq, who, e); break;
            case EventTypes.TaskDone: TaskDone(s, who, e); break;
            case EventTypes.Claim: Claim(s, seq, who, e); break;
            case EventTypes.Release: Release(s, who, e); break;
            case EventTypes.Merged:
                s.Merges.Add(new MergeInfo(e.Sha!, e.Branch!, sender, e.TaskId, e.Files ?? [], seq));
                break;
            case EventTypes.Note:
                if (e.Text is not null) Append(s.Notes, new NoteInfo(seq, sender, e.To, e.Human == true, e.Text));
                break;
            case EventTypes.Pause or EventTypes.Resume:
                if (!Pause(s, seq, sender, e)) return;
                break;
        }
        s.Feed.Add(new FeedItem(seq, time, sender, e.T, Summarize(e)));
        if (s.Feed.Count > FeedLimit) s.Feed.RemoveRange(0, s.Feed.Count - FeedLimit);
    }

    private const int RequestLimit = 3;
    private const int LogLimit = 500;

    private static void Append<T>(List<T> list, T item)
    {
        list.Add(item);
        if (list.Count > LogLimit) list.RemoveRange(0, list.Count - LogLimit);
    }

    private static bool IsAutoApproved(RoomState s, SessionRef who, RoomEvent e) =>
        e.RequestedBy == who.Sender
        && s.Config.AutoApproveRequests
        && !s.Tasks.Values.Any(t => t.Status == TaskStatus.Claimed && t.Holder == who && t.RequestedBy is not null)
        && s.Tasks.Values.Count(t => t.AutoApproved && t.AddedBy.Person == who.Person
            && t.Status is not (TaskStatus.Done or TaskStatus.Dropped)) < RequestLimit;

    private static bool CanPause(SessionRef who, RoomEvent e) => e.Human == true || e.Target == who.Sender;

    private static void ApplyConfig(RoomState s, RoomEvent e)
    {
        if (e.Base is not null) s.Config.Base = e.Base;
        if (e.Check is not null) s.Config.Check = e.Check;
        if (e.Mode is not null) s.Config.Mode = e.Mode;
        if (e.AutoApproveRequests is not null) s.Config.AutoApproveRequests = e.AutoApproveRequests.Value;
    }

    private static void TaskAdd(RoomState s, long seq, SessionRef who, RoomEvent e)
    {
        if (s.Tasks.ContainsKey(e.TaskId!)) return;
        var auto = IsAutoApproved(s, who, e);
        s.Tasks[e.TaskId!] = new TaskState
        {
            Id = e.TaskId!,
            Title = e.Title!,
            Detail = e.Detail ?? "",
            Lane = e.Lane!,
            Prio = e.Prio ?? 2,
            Deps = e.Deps ?? [],
            RequestedBy = e.RequestedBy == who.Sender ? e.RequestedBy : null,
            Status = auto ? TaskStatus.Open : TaskStatus.Proposed,
            AddedSeq = seq,
            AddedBy = who,
            AutoApproved = auto,
        };
    }

    private static void TaskEdit(RoomState s, SessionRef who, RoomEvent e)
    {
        if (!s.Tasks.TryGetValue(e.TaskId!, out var t)) return;
        var human = e.Human == true;
        if (!human && !(t.AddedBy == who && t.Status == TaskStatus.Proposed)) return;
        if (e.Title is not null) t.Title = e.Title;
        if (e.Detail is not null) t.Detail = e.Detail;
        if (e.Lane is not null) t.Lane = e.Lane;
        if (e.Prio is not null) t.Prio = e.Prio.Value;
        if (e.Deps is not null) t.Deps = e.Deps;
        if (human && t.Status == TaskStatus.Blocked) Reopen(t);
    }

    private static void Reopen(TaskState t)
    {
        t.Status = TaskStatus.Open;
        t.ReleaseCount = 0;
    }

    private static void TaskApprove(RoomState s, RoomEvent e)
    {
        if (e.Human != true) return;
        foreach (var id in e.TaskIds!)
            if (s.Tasks.TryGetValue(id, out var t) && t.Status is TaskStatus.Proposed or TaskStatus.Blocked)
                Reopen(t);
    }

    private static void TaskDrop(RoomState s, RoomEvent e)
    {
        if (e.Human != true || !s.Tasks.TryGetValue(e.TaskId!, out var t)) return;
        ReleaseTaskClaims(s, t);
        t.Status = TaskStatus.Dropped;
        t.Holder = null;
    }

    private static void TaskClaim(RoomState s, SessionRef who, RoomEvent e)
    {
        if (!s.Tasks.TryGetValue(e.TaskId!, out var t) || t.Status != TaskStatus.Open) return;
        if (!t.Deps.All(d => s.Tasks.TryGetValue(d, out var dep) && dep.Status == TaskStatus.Done)) return;
        t.Holder = who;
        t.Status = TaskStatus.Claimed;
    }

    private static bool HeldBy(RoomState s, SessionRef who, RoomEvent e, out TaskState t) =>
        s.Tasks.TryGetValue(e.TaskId!, out t!) && t.Status == TaskStatus.Claimed && t.Holder == who;

    private static void TaskRelease(RoomState s, long seq, SessionRef who, RoomEvent e)
    {
        if (!HeldBy(s, who, e, out var t)) return;
        ReleaseTaskClaims(s, t);
        t.ReleaseCount++;
        t.ReleasedByPersons.Add(who.Person);
        t.Status = t.ReleaseCount >= 2 ? TaskStatus.Blocked : TaskStatus.Open;
        t.Holder = null;
        if (t.Status == TaskStatus.Blocked) Append(s.Blocked, new BlockedInfo(seq, t.Id, who));
    }

    private static void TaskDone(RoomState s, SessionRef who, RoomEvent e)
    {
        if (!HeldBy(s, who, e, out var t)) return;
        ReleaseTaskClaims(s, t);
        t.Status = TaskStatus.Done;
    }

    private static void ReleaseTaskClaims(RoomState s, TaskState t)
    {
        if (t.Holder is { } h) s.Claims.RemoveAll(c => c.TaskId == t.Id && c.Holder == h);
    }

    private static void Claim(RoomState s, long seq, SessionRef who, RoomEvent e)
    {
        foreach (var path in e.Paths!)
        {
            var own = s.Claims.FindIndex(c => c.Holder == who && c.Pattern == path);
            if (own >= 0)
            {
                if (e.TaskId is not null) s.Claims[own] = s.Claims[own] with { TaskId = e.TaskId };
                continue;
            }
            if (e.Takeover is { } tk)
            {
                foreach (var victim in s.Claims.Where(c => c.Seq == tk && c.Holder != who && PathPattern.Overlaps(c.Pattern, path)).ToList())
                    Append(s.Takeovers, new TakeoverInfo(seq, victim.Holder, who.Sender, victim.Pattern));
                s.Claims.RemoveAll(c => c.Seq == tk && c.Holder != who && PathPattern.Overlaps(c.Pattern, path));
            }
            if (s.Claims.Exists(c => c.Holder != who && PathPattern.Overlaps(c.Pattern, path))) continue;
            s.Claims.Add(new PathClaim(path, who, e.TaskId, seq));
        }
    }

    private static void Release(RoomState s, SessionRef who, RoomEvent e) =>
        s.Claims.RemoveAll(c => c.Holder == who && e.Paths!.Contains(c.Pattern));

    private static bool Pause(RoomState s, long seq, string sender, RoomEvent e)
    {
        if (!CanPause(new SessionRef(sender, e.Sid), e)) return false;
        var pausing = e.T == EventTypes.Pause;
        s.Pauses[e.Target!] = (pausing, sender, seq);
        s.PauseDetails[e.Target!] = pausing ? (e.Reason, e.Until) : (null, null);
        return true;
    }

    private static string Clip(string? text)
    {
        var t = (text ?? "").ReplaceLineEndings(" ").Trim();
        return t.Length <= SummaryLimit ? t : t[..(SummaryLimit - 1)] + "…";
    }

    private static string Short(string? sha) => sha is null ? "" : sha[..Math.Min(7, sha.Length)];

    private static string Summarize(RoomEvent e) => Clip(Describe(e));

    private static string Describe(RoomEvent e) => e.T switch
    {
        EventTypes.Brief => $"brief: {Clip(e.Text)}",
        EventTypes.Config => "config updated",
        EventTypes.Lane => $"lane {Clip(e.Lane)}",
        EventTypes.TaskAdd => $"task {e.TaskId} added: {Clip(e.Title)}",
        EventTypes.TaskEdit => $"task {e.TaskId} edited",
        EventTypes.TaskApprove => $"approved {string.Join(", ", e.TaskIds ?? [])}",
        EventTypes.TaskDrop => $"task {e.TaskId} dropped: {Clip(e.Reason)}",
        EventTypes.TaskClaim => $"claimed task {e.TaskId}",
        EventTypes.TaskRelease => $"released task {e.TaskId}: {Clip(e.Reason)}",
        EventTypes.TaskDone => $"task {e.TaskId} done: {Clip(e.Summary)}",
        EventTypes.Claim => $"claimed {Clip(string.Join(", ", e.Paths ?? []))}",
        EventTypes.Release => $"released {Clip(string.Join(", ", e.Paths ?? []))}",
        EventTypes.Merged => $"merged {e.Branch} ({Short(e.Sha)})",
        EventTypes.Note => $"note{(e.To is null ? "" : " to " + e.To)}: {Clip(e.Text)}",
        EventTypes.Pause => $"pause {e.Target}",
        EventTypes.Resume => $"resume {e.Target}",
        _ => e.T,
    };
}
