using System.Text.Json;
using Dwa.Client.Hooks;
using Dwa.Protocol.Events;
using Microsoft.Extensions.Time.Testing;

namespace Dwa.Tests;

public class StatusLineTests
{
    private readonly FakeRoomSession _room = new(new FakeTimeProvider());

    private string Render() => StatusLine.Render(_room.State, _room.Self, "room");

    [Fact]
    public void StatusLine_Format()
    {
        _room.Send(FakeRoomSession.Mark, new RoomEvent { T = EventTypes.Lane, Lane = "frontend" });
        _room.OpenTask("T12", prio: 1);
        _room.HoldTask(_room.Self, "T12");
        for (var i = 0; i < 7; i++) _room.OpenTask($"O{i}");
        Assert.Equal("◆ room · mark/2 · lane frontend · T12 · 7 open", Render());
        _room.Pause("mark/2");
        Assert.Equal("◆ room · mark/2 · lane frontend · T12 · 7 open · ⏸", Render());
        _room.State.Unreadable = 2;
        Assert.Equal("◆ room · mark/2 · lane frontend · T12 · 7 open · ⏸ · ⚠ 2 unreadable", Render());
    }

    [Fact]
    public void StatusLine_NoLaneNoTask()
    {
        Assert.Equal("◆ room · mark/2 · lane — · idle · 0 open", Render());
    }

    private const string Recorded = """
    {
      "session_id": "<uuid>",
      "transcript_path": "<path>.jsonl",
      "cwd": "<repo>",
      "model": { "id": "claude-haiku-5-5", "display_name": "Haiku 5.5" },
      "cost": { "total_cost_usd": 0.005859110000000001, "total_duration_ms": 30298 },
      "context_window": { "total_input_tokens": 38199, "used_percentage": 4, "remaining_percentage": 96 },
      "prompt_cache": { "warm": true, "...": "..." },
      "rate_limits": {
        "five_hour": { "used_percentage": 30, "resets_at": 1796133000 },
        "seven_day": { "used_percentage": 16, "resets_at": 1796518800 }
      }
    }
    """;

    [Fact]
    public void Usage_Parse_RecordedShape()
    {
        var w = UsageGuard.FiveHour(JsonDocument.Parse(Recorded).RootElement)!;
        Assert.Equal(30, w.UsedPercent);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1796133000), w.ResetsAt);
        Assert.Equal(90, UsageGuard.PausePercent);
        Assert.Equal(32.5, UsageGuard.FiveHour(JsonDocument.Parse("""{"rate_limits":{"five_hour":{"used_percentage":32.5,"resets_at":1796133000}}}""").RootElement)!.UsedPercent);
        Assert.Null(UsageGuard.FiveHour(JsonDocument.Parse("""{"rate_limits":{"seven_day":{"used_percentage":99,"resets_at":1796133000}}}""").RootElement));
        Assert.Null(UsageGuard.FiveHour(JsonDocument.Parse("""{"rate_limits":{"five_hour":{"used_percentage":-1,"resets_at":1796133000}}}""").RootElement));
    }
}
