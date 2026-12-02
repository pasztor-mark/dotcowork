namespace Dwa.Protocol.Events;

public sealed record RoomEvent
{
    public int V { get; init; } = 1;
    public string Id { get; init; } = "";
    public string Sid { get; init; } = "";
    public string T { get; init; } = "";
    public bool? Human { get; init; }
    public string? Text { get; init; }
    public string? To { get; init; }
    public string? Lane { get; init; }
    public string? Desc { get; init; }
    public string? TaskId { get; init; }
    public string? Title { get; init; }
    public string? Detail { get; init; }
    public int? Prio { get; init; }
    public string[]? Deps { get; init; }
    public string? RequestedBy { get; init; }
    public string[]? TaskIds { get; init; }
    public string? Reason { get; init; }
    public string? Sha { get; init; }
    public string? Summary { get; init; }
    public string? Branch { get; init; }
    public string[]? Files { get; init; }
    public string[]? Paths { get; init; }
    public long? Takeover { get; init; }
    public string? Target { get; init; }
    public DateTimeOffset? Until { get; init; }
    public string? Base { get; init; }
    public string? Check { get; init; }
    public string? Mode { get; init; }
    public bool? AutoApproveRequests { get; init; }
}

public static class EventTypes
{
    public const string Brief = "brief";
    public const string Config = "config";
    public const string Lane = "lane";
    public const string TaskAdd = "task.add";
    public const string TaskEdit = "task.edit";
    public const string TaskApprove = "task.approve";
    public const string TaskDrop = "task.drop";
    public const string TaskClaim = "task.claim";
    public const string TaskRelease = "task.release";
    public const string TaskDone = "task.done";
    public const string Claim = "claim";
    public const string Release = "release";
    public const string Merged = "merged";
    public const string Note = "note";
    public const string Pause = "pause";
    public const string Resume = "resume";
}
