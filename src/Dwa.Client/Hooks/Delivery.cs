using System.Text;
using Dwa.Protocol.Events;
using Dwa.Protocol.Fold;

namespace Dwa.Client.Hooks;

public sealed class Delivery(long cursor = 0)
{
    private const int ItemChars = 600;
    private readonly Lock _gate = new();
    private long _cursor = cursor;

    public static string? LaneOf(RoomState s, SessionRef self) =>
        s.Lanes.TryGetValue(self.Person, out var l) ? l.Lane : null;

    internal static bool Mine(RoomState s, SessionRef self, TaskState t) =>
        t.Lane == LaneOf(s, self) || t.AddedBy.Person == self.Person;

    public static bool Addressed(NoteInfo n, RoomState s, SessionRef self) =>
        n.Sender != self.Sender && n.To is { } to
        && (to == self.Sender || to == self.Person || (LaneOf(s, self) is { } lane && to == lane));

    public void SkipTo(RoomState s)
    {
        lock (_gate) _cursor = Math.Max(_cursor, s.LastSeq);
    }

    public string? Next(RoomState s, SessionRef self, int maxChars = 6000)
    {
        long from;
        lock (_gate)
        {
            from = _cursor;
            _cursor = Math.Max(_cursor, s.LastSeq);
        }
        var items = Collect(s, self, from);
        if (items.Count == 0) return null;
        var lines = items.Select(i => "\n- " + RoomText.Clean(i.Text, ItemChars).ReplaceLineEndings(" ")).ToList();
        var used = RoomText.DataNotice.Length;
        var first = lines.Count;
        while (first > 0)
        {
            var more = first - 1;
            var reserve = more > 0 ? $"\n+{more} earlier".Length : 0;
            if (first < lines.Count && used + lines[first - 1].Length + reserve > maxChars) break;
            used += lines[first - 1].Length;
            first--;
        }
        var sb = new StringBuilder(RoomText.DataNotice);
        if (first > 0) sb.Append($"\n+{first} earlier");
        for (var i = first; i < lines.Count; i++) sb.Append(lines[i]);
        return RoomText.Truncate(sb.ToString(), maxChars);
    }

    private static List<(long Seq, string Text)> Collect(RoomState s, SessionRef self, long from)
    {
        var items = new List<(long Seq, string Text)>();
        foreach (var n in s.Notes)
            if (n.Seq > from && n.Sender != self.Sender && (Addressed(n, s, self) || (n.To is null && n.Human)))
                items.Add((n.Seq, $"{(n.Human ? "human " : "")}note from {n.Sender}{(n.To is null ? "" : $" to {n.To}")}: {n.Text}"));
        foreach (var target in new[] { "*", self.Person, self.Sender })
            if (s.Pauses.TryGetValue(target, out var p) && p.Seq > from && p.By != self.Sender)
                items.Add((p.Seq, p.Paused ? $"Paused by {p.By}. Stop and wait." : $"Resumed by {p.By}. Continue your task."));
        foreach (var m in s.Merges)
            if (m.Seq > from && m.Sender != self.Sender)
                items.Add((m.Seq, $"{s.Config.Base} moved to {Short(m.Sha)} ({m.Sender}): {m.Files.Length} files. Rebase before your next merge."));
        foreach (var t in s.Takeovers)
            if (t.Seq > from && t.Victim == self)
                items.Add((t.Seq, $"{t.By} took over your claim on {t.Pattern}."));
        foreach (var b in s.Blocked)
            if (b.Seq > from && s.Tasks.TryGetValue(b.TaskId, out var task)
                && (task.AddedBy.Person == self.Person || b.Releaser.Person == self.Person))
                items.Add((b.Seq, $"Task {b.TaskId} is blocked and needs a human."));
        items.Sort((a, b) => a.Seq.CompareTo(b.Seq));
        return items;
    }

    internal static string Short(string sha) => sha[..Math.Min(7, sha.Length)];
}
