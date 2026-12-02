namespace Dwa.Protocol.Fold;

public static class Scheduler
{
    public static TaskState? CurrentTask(RoomState s, SessionRef self) =>
        s.Tasks.Values
            .Where(t => t.Status == TaskStatus.Claimed && t.Holder == self)
            .OrderBy(t => t.AddedSeq)
            .ThenBy(t => t.Id, StringComparer.Ordinal)
            .FirstOrDefault();

    public static (string Target, string By)? EffectivePause(RoomState s, SessionRef self)
    {
        string? target = null;
        (bool Paused, string By, long Seq) best = default;
        foreach (var t in new[] { "*", self.Person, self.Sender })
            if (s.Pauses.TryGetValue(t, out var p) && (target is null || p.Seq > best.Seq))
            {
                best = p;
                target = t;
            }
        return target is not null && best.Paused ? (target, best.By!) : null;
    }

    public static bool IsPaused(RoomState s, SessionRef self, out string? by)
    {
        var p = EffectivePause(s, self);
        by = p?.By;
        return p is not null;
    }

    public static TaskState? NextTask(RoomState s, SessionRef self)
    {
        if (IsPaused(s, self, out _)) return null;
        var lane = s.Lanes.TryGetValue(self.Person, out var l) ? l.Lane : null;
        return s.Tasks.Values
            .Where(t => t.Status == TaskStatus.Open && t.Holder is null
                && !t.ReleasedByPersons.Contains(self.Person)
                && t.Deps.All(d => s.Tasks.TryGetValue(d, out var dep) && dep.Status == TaskStatus.Done))
            .OrderBy(t => lane is not null && t.Lane == lane ? 0 : 1)
            .ThenBy(t => t.Prio)
            .ThenBy(t => t.AddedSeq)
            .ThenBy(t => t.Id, StringComparer.Ordinal)
            .FirstOrDefault();
    }

    public static IEnumerable<PathClaim> ClaimsOf(RoomState s, SessionRef self) =>
        s.Claims.Where(c => c.Holder == self).OrderBy(c => c.Seq);

    public static PathClaim? Conflict(RoomState s, SessionRef self, string path) =>
        s.Claims
            .Where(c => c.Holder != self && PathPattern.Overlaps(c.Pattern, path))
            .OrderBy(c => c.Seq)
            .FirstOrDefault();

    public static MergeInfo? LatestMergeTouching(RoomState s, string path) =>
        s.Merges
            .Where(m => m.Files.Contains(path, StringComparer.Ordinal))
            .OrderByDescending(m => m.Seq)
            .FirstOrDefault();
}
