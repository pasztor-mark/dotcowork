using System.Text.Json;
using Dwa.Protocol.Fold;
using TaskStatus = Dwa.Protocol.Fold.TaskStatus;

namespace Dwa.Client.Hooks;

public static class StatusLine
{
    public static string Render(RoomState s, SessionRef self, string roomName)
    {
        var lane = Delivery.LaneOf(s, self) is { Length: > 0 } l ? l : "—";
        var task = Scheduler.CurrentTask(s, self)?.Id ?? "idle";
        var open = s.Tasks.Values.Count(t => t.Status == TaskStatus.Open);
        var line = $"◆ {Plain(roomName)} · {self.Sender} · lane {Plain(lane)} · {Plain(task)} · {open} open";
        if (Scheduler.IsPaused(s, self, out _)) line += " · ⏸";
        if (s.Unreadable > 0) line += $" · ⚠ {s.Unreadable} unreadable";
        return line;
    }

    private static string Plain(string text) => RoomText.Clean(text, 60).ReplaceLineEndings(" ");
}

public sealed record UsageWindow(double UsedPercent, DateTimeOffset ResetsAt);

public static class UsageGuard
{
    public const double PausePercent = 90;

    public static UsageWindow? FiveHour(JsonElement statusInput)
    {
        if (statusInput.ValueKind != JsonValueKind.Object
            || !statusInput.TryGetProperty("rate_limits", out var limits) || limits.ValueKind != JsonValueKind.Object
            || !limits.TryGetProperty("five_hour", out var w) || w.ValueKind != JsonValueKind.Object
            || !w.TryGetProperty("used_percentage", out var pct) || pct.ValueKind != JsonValueKind.Number
            || !w.TryGetProperty("resets_at", out var at) || at.ValueKind != JsonValueKind.Number
            || !pct.TryGetDouble(out var used) || !at.TryGetDouble(out var epoch)
            || used < 0 || double.IsNaN(used) || epoch < 0 || epoch > 253_402_300_799)
            return null;
        return new UsageWindow(Math.Min(used, 100), DateTimeOffset.FromUnixTimeSeconds((long)epoch));
    }
}
