namespace Dwa.Protocol.Fold;

public enum TaskStatus { Proposed, Open, Claimed, Done, Dropped, Blocked }

public sealed class TaskState
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Detail { get; set; } = "";
    public string Lane { get; set; } = "";
    public int Prio { get; set; }
    public string[] Deps { get; set; } = [];
    public string? RequestedBy { get; set; }
    public TaskStatus Status { get; set; }
    public SessionRef? Holder { get; set; }
    public int ReleaseCount { get; set; }
    public HashSet<string> ReleasedByPersons { get; set; } = [];
    public long AddedSeq { get; set; }
    public SessionRef AddedBy { get; set; }
    public bool AutoApproved { get; set; }
}

public sealed record PathClaim(string Pattern, SessionRef Holder, string? TaskId, long Seq);

public sealed record MergeInfo(string Sha, string Branch, string Sender, string? TaskId, string[] Files, long Seq);

public sealed record FeedItem(long Seq, DateTimeOffset Time, string Sender, string Type, string Summary);

public sealed record NoteInfo(long Seq, string Sender, string? To, bool Human, string Text);

public sealed record TakeoverInfo(long Seq, SessionRef Victim, string By, string Pattern);

public sealed record BlockedInfo(long Seq, string TaskId, SessionRef Releaser);

public sealed class RoomConfig
{
    public string Base { get; set; } = "main";
    public string Check { get; set; } = "";
    public string Mode { get; set; } = "agent-merge";
    public bool AutoApproveRequests { get; set; } = true;
}

public sealed class RoomState
{
    public string? Brief { get; set; }
    public RoomConfig Config { get; set; } = new();
    public Dictionary<string, (string Lane, string? Desc)> Lanes { get; set; } = [];
    public Dictionary<string, TaskState> Tasks { get; set; } = [];
    public List<PathClaim> Claims { get; set; } = [];
    public List<MergeInfo> Merges { get; set; } = [];
    public List<FeedItem> Feed { get; set; } = [];
    public Dictionary<string, (bool Paused, string By, long Seq)> Pauses { get; set; } = [];
    public Dictionary<string, (string? Reason, DateTimeOffset? Until)> PauseDetails { get; set; } = [];
    public List<NoteInfo> Notes { get; set; } = [];
    public List<TakeoverInfo> Takeovers { get; set; } = [];
    public List<BlockedInfo> Blocked { get; set; } = [];
    public HashSet<string> SeenIds { get; set; } = [];
    public long LastSeq { get; set; }
    public int Unreadable { get; set; }
    public int Unknown { get; set; }
}
