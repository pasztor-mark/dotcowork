using Dwa.Protocol.Events;
using Dwa.Protocol.Fold;
using TaskStatus = Dwa.Protocol.Fold.TaskStatus;

namespace Dwa.Tests;

public class FoldTests
{
    private const string AliceSid = "sidA";
    private const string BobSid = "sidB";
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-01T10:00:00Z");

    private static RoomEvent Ev(string t, string sid = AliceSid) =>
        new() { Id = Guid.NewGuid().ToString(), Sid = sid, T = t };

    private static void Alice(RoomState s, long seq, RoomEvent e) => Fold.Apply(s, seq, "alice/1", Now, e);

    private static void Bob(RoomState s, long seq, RoomEvent e) => Fold.Apply(s, seq, "bob/1", Now, e);

    private static RoomEvent Add(string id, string[]? deps = null, string? requestedBy = null) =>
        Ev(EventTypes.TaskAdd) with { TaskId = id, Title = "t " + id, Lane = "be", Prio = 2, Deps = deps, RequestedBy = requestedBy };

    private static RoomEvent Approve(params string[] ids) =>
        Ev(EventTypes.TaskApprove) with { TaskIds = ids, Human = true };

    private static RoomEvent Claim(string id) => Ev(EventTypes.TaskClaim) with { TaskId = id };

    private static RoomState OpenTask(string id = "T-1")
    {
        var s = new RoomState();
        Alice(s, 1, Add(id));
        Alice(s, 2, Approve(id));
        return s;
    }

    private static RoomState ClaimedByAlice()
    {
        var s = OpenTask();
        Alice(s, 3, Claim("T-1"));
        return s;
    }

    [Fact]
    public void ConcurrentTaskClaims_LowerSeqWins()
    {
        var s = OpenTask();
        Alice(s, 7, Claim("T-1"));
        Bob(s, 9, Ev(EventTypes.TaskClaim, BobSid) with { TaskId = "T-1" });
        Assert.Equal(new SessionRef("alice/1", AliceSid), s.Tasks["T-1"].Holder);
        Assert.Equal(TaskStatus.Claimed, s.Tasks["T-1"].Status);
    }

    [Fact]
    public void GappedSeqs_Fold()
    {
        var s = new RoomState();
        Alice(s, 4, Ev(EventTypes.Brief) with { Text = "a" });
        Alice(s, 40, Ev(EventTypes.Brief) with { Text = "b" });
        Alice(s, 41, Ev(EventTypes.Brief) with { Text = "c" });
        Assert.Equal("c", s.Brief);
        Assert.Equal(41, s.LastSeq);
        Assert.Equal(3, s.Feed.Count);
    }

    [Fact]
    public void DuplicateId_Ignored()
    {
        var s = new RoomState();
        var e = Ev(EventTypes.Brief) with { Text = "a" };
        Alice(s, 1, e);
        Alice(s, 2, e with { Text = "b" });
        Assert.Equal("a", s.Brief);
        Assert.Equal(1, s.LastSeq);
    }

    [Fact]
    public void OlderSeq_Ignored()
    {
        var s = new RoomState();
        Alice(s, 5, Ev(EventTypes.Brief) with { Text = "new" });
        Alice(s, 5, Ev(EventTypes.Brief) with { Text = "same" });
        Alice(s, 3, Ev(EventTypes.Brief) with { Text = "old" });
        Assert.Equal("new", s.Brief);
        Assert.Single(s.Feed);
    }

    [Fact]
    public void ReleaseByNonHolder_Ignored()
    {
        var s = ClaimedByAlice();
        Bob(s, 4, Ev(EventTypes.TaskRelease, BobSid) with { TaskId = "T-1", Reason = "x" });
        Assert.Equal(TaskStatus.Claimed, s.Tasks["T-1"].Status);
        Assert.Equal(0, s.Tasks["T-1"].ReleaseCount);
    }

    [Fact]
    public void ReleaseBySameSenderDifferentSid_Ignored()
    {
        var s = ClaimedByAlice();
        Alice(s, 4, Ev(EventTypes.TaskRelease, "reusedSlot") with { TaskId = "T-1", Reason = "x" });
        Alice(s, 5, Ev(EventTypes.TaskDone, "reusedSlot") with { TaskId = "T-1", Summary = "x" });
        Assert.Equal(TaskStatus.Claimed, s.Tasks["T-1"].Status);
    }

    [Fact]
    public void ApproveWithoutHuman_Ignored()
    {
        var s = new RoomState();
        Alice(s, 1, Add("T-1"));
        Alice(s, 2, Approve("T-1") with { Human = null });
        Alice(s, 3, Approve("T-1") with { Human = false });
        Assert.Equal(TaskStatus.Proposed, s.Tasks["T-1"].Status);
    }

    [Fact]
    public void ApproveWithHuman_Opens()
    {
        var s = new RoomState();
        Alice(s, 1, Add("T-1"));
        Alice(s, 2, Approve("T-1"));
        Assert.Equal(TaskStatus.Open, s.Tasks["T-1"].Status);
    }

    [Fact]
    public void DropWithoutHuman_Ignored_WithHuman_ReleasesClaims()
    {
        var s = ClaimedByAlice();
        Alice(s, 4, Ev(EventTypes.Claim) with { Paths = ["src/**"], TaskId = "T-1" });
        Alice(s, 5, Ev(EventTypes.TaskDrop) with { TaskId = "T-1", Reason = "x" });
        Assert.Equal(TaskStatus.Claimed, s.Tasks["T-1"].Status);
        Alice(s, 6, Ev(EventTypes.TaskDrop) with { TaskId = "T-1", Reason = "x", Human = true });
        Assert.Equal(TaskStatus.Dropped, s.Tasks["T-1"].Status);
        Assert.Empty(s.Claims);
    }

    [Fact]
    public void SecondRelease_Blocks()
    {
        var s = ClaimedByAlice();
        Alice(s, 4, Ev(EventTypes.TaskRelease) with { TaskId = "T-1", Reason = "x" });
        Assert.Equal(TaskStatus.Open, s.Tasks["T-1"].Status);
        Assert.Null(s.Tasks["T-1"].Holder);
        Bob(s, 5, Ev(EventTypes.TaskClaim, BobSid) with { TaskId = "T-1" });
        Bob(s, 6, Ev(EventTypes.TaskRelease, BobSid) with { TaskId = "T-1", Reason = "y" });
        var t = s.Tasks["T-1"];
        Assert.Equal(TaskStatus.Blocked, t.Status);
        Assert.Equal(2, t.ReleaseCount);
        Assert.Equal(["alice", "bob"], t.ReleasedByPersons.Order());
    }

    private static RoomState BlockedTask()
    {
        var s = ClaimedByAlice();
        Alice(s, 4, Ev(EventTypes.TaskRelease) with { TaskId = "T-1", Reason = "x" });
        Alice(s, 5, Claim("T-1"));
        Alice(s, 6, Ev(EventTypes.TaskRelease) with { TaskId = "T-1", Reason = "x" });
        return s;
    }

    [Fact]
    public void HumanEditOfBlocked_Reopens()
    {
        var s = BlockedTask();
        Assert.Equal(TaskStatus.Blocked, s.Tasks["T-1"].Status);
        Alice(s, 7, Ev(EventTypes.TaskEdit) with { TaskId = "T-1", Title = "new", Human = true });
        Assert.Equal(TaskStatus.Open, s.Tasks["T-1"].Status);
        Assert.Equal(0, s.Tasks["T-1"].ReleaseCount);
        Assert.Equal("new", s.Tasks["T-1"].Title);
    }

    [Fact]
    public void ApproveOfBlocked_Reopens()
    {
        var s = BlockedTask();
        Alice(s, 7, Approve("T-1"));
        Assert.Equal(TaskStatus.Open, s.Tasks["T-1"].Status);
        Assert.Equal(0, s.Tasks["T-1"].ReleaseCount);
    }

    [Fact]
    public void AgentEdit_OnlyOwnProposed()
    {
        var s = new RoomState();
        Alice(s, 1, Add("T-1"));
        Bob(s, 2, Ev(EventTypes.TaskEdit, BobSid) with { TaskId = "T-1", Title = "bob" });
        Assert.Equal("t T-1", s.Tasks["T-1"].Title);
        Alice(s, 3, Ev(EventTypes.TaskEdit) with { TaskId = "T-1", Title = "mine" });
        Assert.Equal("mine", s.Tasks["T-1"].Title);
        Alice(s, 4, Approve("T-1"));
        Alice(s, 5, Ev(EventTypes.TaskEdit) with { TaskId = "T-1", Title = "late" });
        Assert.Equal("mine", s.Tasks["T-1"].Title);
    }

    [Fact]
    public void TaskAdd_DuplicateTaskId_Ignored_AndRequestAutoApproves()
    {
        var s = new RoomState();
        Alice(s, 1, Add("T-1"));
        Bob(s, 2, Add("T-1") with { Title = "other" });
        Assert.Equal("t T-1", s.Tasks["T-1"].Title);
        Alice(s, 3, Add("T-2", requestedBy: "alice/1"));
        Assert.Equal(TaskStatus.Open, s.Tasks["T-2"].Status);
        Assert.True(s.Tasks["T-2"].AutoApproved);
        s.Config.AutoApproveRequests = false;
        Alice(s, 4, Add("T-3", requestedBy: "alice/1"));
        Assert.Equal(TaskStatus.Proposed, s.Tasks["T-3"].Status);
    }

    [Fact]
    public void ClaimOverlap_FirstWins()
    {
        var s = new RoomState();
        Alice(s, 5, Ev(EventTypes.Claim) with { Paths = ["src/**"] });
        Bob(s, 6, Ev(EventTypes.Claim, BobSid) with { Paths = ["src/a.ts", "docs/x.md"] });
        Assert.Equal(["src/**", "docs/x.md"], s.Claims.Select(c => c.Pattern));
        Assert.Equal("bob/1", s.Claims[1].Holder.Sender);
    }

    [Fact]
    public void ClaimSameSession_Idempotent()
    {
        var s = new RoomState();
        Alice(s, 5, Ev(EventTypes.Claim) with { Paths = ["src/**"] });
        Alice(s, 6, Ev(EventTypes.Claim) with { Paths = ["src/**", "src/a.ts"] });
        Assert.Equal(["src/**", "src/a.ts"], s.Claims.Select(c => c.Pattern));
    }

    [Fact]
    public void ClaimTakeover_ReplacesStaleHolder()
    {
        var s = new RoomState();
        Alice(s, 5, Ev(EventTypes.Claim) with { Paths = ["src/**"] });
        Bob(s, 8, Ev(EventTypes.Claim, BobSid) with { Paths = ["src/a.ts"] });
        Assert.Single(s.Claims);
        Bob(s, 9, Ev(EventTypes.Claim, BobSid) with { Paths = ["src/a.ts"], Takeover = 5 });
        var c = Assert.Single(s.Claims);
        Assert.Equal(new PathClaim("src/a.ts", new SessionRef("bob/1", BobSid), null, 9), c);
        Alice(s, 10, Ev(EventTypes.Claim) with { Paths = ["src/b.ts"], Takeover = 99 });
        Assert.Equal(2, s.Claims.Count);
    }

    [Fact]
    public void ClaimTakeover_WithOtherConflict_RemovesStaleButDoesNotGrant()
    {
        var s = new RoomState();
        Alice(s, 5, Ev(EventTypes.Claim) with { Paths = ["src/a.ts"] });
        Bob(s, 6, Ev(EventTypes.Claim, BobSid) with { Paths = ["src/b.ts"] });
        Fold.Apply(s, 7, "carol/1", Now, Ev(EventTypes.Claim, "sidC") with { Paths = ["src/*.ts"], Takeover = 5 });
        Assert.Equal(["src/b.ts"], s.Claims.Select(c => c.Pattern));
    }

    [Fact]
    public void ReclaimSamePatternUnderNewTask_RetagsAndDoneReleases()
    {
        var s = new RoomState();
        Alice(s, 1, Add("T-1"));
        Alice(s, 2, Add("T-2"));
        Alice(s, 3, Approve("T-1", "T-2"));
        Alice(s, 4, Claim("T-1"));
        Alice(s, 5, Claim("T-2"));
        Alice(s, 6, Ev(EventTypes.Claim) with { Paths = ["src/**"], TaskId = "T-1" });
        Alice(s, 7, Ev(EventTypes.Claim) with { Paths = ["src/**"], TaskId = "T-2" });
        Alice(s, 8, Ev(EventTypes.TaskDone) with { TaskId = "T-1", Summary = "ok" });
        var c = Assert.Single(s.Claims);
        Assert.Equal(("T-2", 6L), (c.TaskId, c.Seq));
        Alice(s, 9, Ev(EventTypes.Claim) with { Paths = ["src/**"] });
        Assert.Equal("T-2", Assert.Single(s.Claims).TaskId);
        Alice(s, 10, Ev(EventTypes.TaskDone) with { TaskId = "T-2", Summary = "ok" });
        Assert.Empty(s.Claims);
    }

    [Fact]
    public void Feed_SummaryIsSingleLineAndClipped()
    {
        var s = new RoomState();
        Alice(s, 1, Ev(EventTypes.Merged) with { Sha = "abcdef1234", Branch = "a\nb", Files = [] });
        Alice(s, 2, Approve(Enumerable.Range(1, 150).Select(i => "T-" + i).ToArray()));
        Alice(s, 3, Ev(EventTypes.Pause) with { Target = "bob/1", Human = true });
        Assert.All(s.Feed, f =>
        {
            Assert.DoesNotContain('\n', f.Summary);
            Assert.True(f.Summary.Length <= 120);
        });
    }

    [Fact]
    public void Release_OnlyHolderPaths()
    {
        var s = new RoomState();
        Alice(s, 1, Ev(EventTypes.Claim) with { Paths = ["a/**", "b/**"] });
        Bob(s, 2, Ev(EventTypes.Release, BobSid) with { Paths = ["a/**"] });
        Assert.Equal(2, s.Claims.Count);
        Alice(s, 3, Ev(EventTypes.Release) with { Paths = ["a/**"] });
        Assert.Equal("b/**", Assert.Single(s.Claims).Pattern);
    }

    [Fact]
    public void DoneReleasesTaskClaims()
    {
        var s = ClaimedByAlice();
        Alice(s, 4, Ev(EventTypes.Claim) with { Paths = ["src/**"], TaskId = "T-1" });
        Alice(s, 5, Ev(EventTypes.Claim) with { Paths = ["docs/**"] });
        Alice(s, 6, Ev(EventTypes.TaskDone) with { TaskId = "T-1", Summary = "ok" });
        Assert.Equal(TaskStatus.Done, s.Tasks["T-1"].Status);
        Assert.Equal("docs/**", Assert.Single(s.Claims).Pattern);
    }

    [Fact]
    public void ReleaseTask_ReleasesTaskClaims()
    {
        var s = ClaimedByAlice();
        Alice(s, 4, Ev(EventTypes.Claim) with { Paths = ["src/**"], TaskId = "T-1" });
        Alice(s, 5, Ev(EventTypes.TaskRelease) with { TaskId = "T-1", Reason = "x" });
        Assert.Empty(s.Claims);
    }

    [Fact]
    public void ClaimWithUnmetDeps_Ignored()
    {
        var s = new RoomState();
        Alice(s, 1, Add("T-0"));
        Alice(s, 2, Add("T-1", deps: ["T-0"]));
        Alice(s, 3, Approve("T-0", "T-1"));
        Alice(s, 4, Claim("T-1"));
        Assert.Equal(TaskStatus.Open, s.Tasks["T-1"].Status);
        Alice(s, 5, Claim("T-0"));
        Alice(s, 6, Ev(EventTypes.TaskDone) with { TaskId = "T-0", Summary = "ok" });
        Bob(s, 7, Ev(EventTypes.TaskClaim, BobSid) with { TaskId = "T-1" });
        Assert.Equal(TaskStatus.Claimed, s.Tasks["T-1"].Status);
    }

    [Fact]
    public void ConfigLanePauseMergeNote_Stored()
    {
        var s = new RoomState();
        Alice(s, 1, Ev(EventTypes.Config) with { Base = "dev", Check = "make" });
        Alice(s, 2, Ev(EventTypes.Config) with { Mode = "pr", AutoApproveRequests = false });
        Alice(s, 3, Ev(EventTypes.Lane) with { Lane = "be", Desc = "server" });
        Alice(s, 4, Ev(EventTypes.Pause) with { Target = "bob/1", Human = true, Reason = "usage" });
        Alice(s, 5, Ev(EventTypes.Merged) with { Sha = "abcdef1234", Branch = "b", Files = ["a"], TaskId = "T-1" });
        Alice(s, 6, Ev(EventTypes.Note) with { Text = "hi\nthere" });
        Assert.Equal(("dev", "make", "pr", false), (s.Config.Base, s.Config.Check, s.Config.Mode, s.Config.AutoApproveRequests));
        Assert.Equal(("be", "server"), s.Lanes["alice"]);
        Assert.Equal((true, "alice/1", 4L), s.Pauses["bob/1"]);
        Alice(s, 7, Ev(EventTypes.Resume) with { Target = "bob/1", Human = true });
        Assert.False(s.Pauses["bob/1"].Paused);
        var m = Assert.Single(s.Merges);
        Assert.Equal(("abcdef1234", "b", "alice/1", "T-1", 5L), (m.Sha, m.Branch, m.Sender, m.TaskId, m.Seq));
        Assert.Equal(["a"], m.Files);
        Assert.Equal("note: hi there", s.Feed[5].Summary);
    }

    [Fact]
    public void Feed_KeepsLast500()
    {
        var s = new RoomState();
        for (var i = 1; i <= 520; i++)
            Alice(s, i, Ev(EventTypes.Note) with { Text = new string('x', 300) });
        Assert.Equal(500, s.Feed.Count);
        Assert.Equal(21, s.Feed[0].Seq);
        Assert.Equal(520, s.Feed[^1].Seq);
        Assert.True(s.Feed[0].Summary.Length <= 140);
    }

    [Fact]
    public void CountUnreadable_Buckets()
    {
        var s = new RoomState();
        Fold.CountUnreadable(s, DecodeError.Malformed);
        Fold.CountUnreadable(s, DecodeError.Invalid);
        Fold.CountUnreadable(s, DecodeError.UnknownVersion);
        Fold.CountUnreadable(s, DecodeError.UnknownType);
        Fold.CountUnreadable(s, DecodeError.UnknownType);
        Fold.CountUnreadable(s, DecodeError.None);
        Assert.Equal((2, 3), (s.Unreadable, s.Unknown));
    }
}
