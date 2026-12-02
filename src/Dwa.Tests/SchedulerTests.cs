using Dwa.Protocol.Events;
using Dwa.Protocol.Fold;
using TaskStatus = Dwa.Protocol.Fold.TaskStatus;

namespace Dwa.Tests;

public class SchedulerTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-01T10:00:00Z");
    private static readonly SessionRef Mark = new("mark/1", "sidM");
    private static readonly SessionRef Bob = new("bob/1", "sidB");
    private static readonly SessionRef Alice = new("alice/1", "sidA");

    private static RoomEvent Ev(string t, SessionRef who) =>
        new() { Id = Guid.NewGuid().ToString(), Sid = who.Sid, T = t };

    private static void Send(RoomState s, long seq, SessionRef who, RoomEvent e) =>
        Fold.Apply(s, seq, who.Sender, Now, e);

    private static RoomEvent Add(SessionRef who, string id, string lane = "be", int prio = 2, string[]? deps = null, string? requestedBy = null) =>
        Ev(EventTypes.TaskAdd, who) with { TaskId = id, Title = "t " + id, Lane = lane, Prio = prio, Deps = deps, RequestedBy = requestedBy };

    private static RoomEvent Approve(SessionRef who, params string[] ids) =>
        Ev(EventTypes.TaskApprove, who) with { TaskIds = ids, Human = true };

    private static RoomEvent Pause(SessionRef who, string target, bool human = false) =>
        Ev(EventTypes.Pause, who) with { Target = target, Human = human ? true : null };

    private static RoomEvent Resume(SessionRef who, string target, bool human = false) =>
        Ev(EventTypes.Resume, who) with { Target = target, Human = human ? true : null };

    private static long next;

    private static void Open(RoomState s, SessionRef who, string id, string lane = "be", int prio = 2, string[]? deps = null)
    {
        Send(s, ++next, who, Add(who, id, lane, prio, deps));
        Send(s, ++next, who, Approve(who, id));
    }

    private static RoomState Fresh()
    {
        next = 100;
        return new RoomState();
    }

    [Fact]
    public void AgentPausingOthers_Ignored()
    {
        var s = Fresh();
        Send(s, 1, Alice, Pause(Alice, "bob/1"));
        Assert.False(Scheduler.IsPaused(s, Bob, out var by));
        Assert.Null(by);
        Assert.Empty(s.Pauses);
        Assert.Empty(s.Feed);
    }

    [Fact]
    public void AgentSelfPause_Applies()
    {
        var s = Fresh();
        Send(s, 1, Alice, Pause(Alice, "alice/1"));
        Assert.True(Scheduler.IsPaused(s, Alice, out var by));
        Assert.Equal("alice/1", by);
        Assert.False(Scheduler.IsPaused(s, Bob, out _));
        Assert.Single(s.Feed);
    }

    [Fact]
    public void HumanPauseAll_ThenResumePerson_PersonRuns()
    {
        var s = Fresh();
        Send(s, 10, Mark, Pause(Mark, "*", human: true));
        Send(s, 11, Mark, Resume(Mark, "mark", human: true));
        Assert.False(Scheduler.IsPaused(s, Mark, out var markBy));
        Assert.Null(markBy);
        Assert.True(Scheduler.IsPaused(s, Bob, out var bobBy));
        Assert.Equal("mark/1", bobBy);
    }

    [Fact]
    public void Pause_PersonTargetAfterResume_HighestSeqWins()
    {
        var s = Fresh();
        Send(s, 10, Mark, Resume(Mark, "*", human: true));
        Send(s, 11, Mark, Pause(Mark, "bob", human: true));
        Assert.True(Scheduler.IsPaused(s, Bob, out _));
        Send(s, 12, Mark, Resume(Mark, "bob/1", human: true));
        Assert.False(Scheduler.IsPaused(s, Bob, out _));
    }

    [Fact]
    public void NextTask_PrefersOwnLaneThenPrio()
    {
        var s = Fresh();
        Send(s, 1, Bob, Ev(EventTypes.Lane, Bob) with { Lane = "fe" });
        Open(s, Alice, "T-1", lane: "be", prio: 1);
        Open(s, Alice, "T-2", lane: "fe", prio: 3);
        Open(s, Alice, "T-3", lane: "fe", prio: 2);
        Open(s, Alice, "T-4", lane: "fe", prio: 2);
        Assert.Equal("T-3", Scheduler.NextTask(s, Bob)!.Id);
        Assert.Equal("T-1", Scheduler.NextTask(s, Alice)!.Id);
    }

    [Fact]
    public void NextTask_SkipsReleasedByPerson()
    {
        var s = Fresh();
        Open(s, Alice, "T-1", prio: 1);
        Open(s, Alice, "T-2", prio: 2);
        Send(s, ++next, Bob, Ev(EventTypes.TaskClaim, Bob) with { TaskId = "T-1" });
        Send(s, ++next, Bob, Ev(EventTypes.TaskRelease, Bob) with { TaskId = "T-1", Reason = "x" });
        Assert.Equal("T-2", Scheduler.NextTask(s, Bob)!.Id);
        Assert.Equal("T-1", Scheduler.NextTask(s, Alice)!.Id);
    }

    [Fact]
    public void NextTask_SkipsUnmetDeps()
    {
        var s = Fresh();
        Open(s, Alice, "T-1", prio: 3);
        Open(s, Alice, "T-2", prio: 1, deps: ["T-1"]);
        Assert.Equal("T-1", Scheduler.NextTask(s, Bob)!.Id);
        Send(s, ++next, Alice, Ev(EventTypes.TaskClaim, Alice) with { TaskId = "T-1" });
        Assert.Null(Scheduler.NextTask(s, Bob));
        Send(s, ++next, Alice, Ev(EventTypes.TaskDone, Alice) with { TaskId = "T-1" });
        Assert.Equal("T-2", Scheduler.NextTask(s, Bob)!.Id);
    }

    [Fact]
    public void NextTask_NullWhenPaused()
    {
        var s = Fresh();
        Open(s, Alice, "T-1");
        Assert.NotNull(Scheduler.NextTask(s, Bob));
        Send(s, ++next, Mark, Pause(Mark, "*", human: true));
        Assert.Null(Scheduler.NextTask(s, Bob));
    }

    [Fact]
    public void CurrentTask_IsClaimedByExactSession()
    {
        var s = Fresh();
        Open(s, Alice, "T-1");
        Send(s, ++next, Bob, Ev(EventTypes.TaskClaim, Bob) with { TaskId = "T-1" });
        Assert.Equal("T-1", Scheduler.CurrentTask(s, Bob)!.Id);
        Assert.Null(Scheduler.CurrentTask(s, Alice));
        Assert.Null(Scheduler.CurrentTask(s, Bob with { Sid = "other" }));
    }

    [Fact]
    public void Request_AutoApproved_WithinLimits()
    {
        var s = Fresh();
        Send(s, 1, Alice, Add(Alice, "T-1", requestedBy: "alice/1"));
        Assert.Equal(TaskStatus.Open, s.Tasks["T-1"].Status);
        Assert.True(s.Tasks["T-1"].AutoApproved);
    }

    [Fact]
    public void Request_RequestedByNotSender_IsNormalAdd()
    {
        var s = Fresh();
        Send(s, 1, Alice, Add(Alice, "T-1", requestedBy: "bob/1"));
        Assert.Equal(TaskStatus.Proposed, s.Tasks["T-1"].Status);
        Assert.False(s.Tasks["T-1"].AutoApproved);
    }

    [Fact]
    public void Request_FromRequestTask_StaysProposed()
    {
        var s = Fresh();
        Send(s, 1, Alice, Add(Alice, "T-1", requestedBy: "alice/1"));
        Send(s, 2, Alice, Ev(EventTypes.TaskClaim, Alice) with { TaskId = "T-1" });
        Send(s, 3, Alice, Add(Alice, "T-2", requestedBy: "alice/1"));
        Assert.Equal(TaskStatus.Proposed, s.Tasks["T-2"].Status);
        Assert.False(s.Tasks["T-2"].AutoApproved);
    }

    [Fact]
    public void Request_HoldingHumanTaskAndRequestTask_StaysProposed()
    {
        var s = Fresh();
        Open(s, Alice, "T-1");
        Send(s, ++next, Alice, Add(Alice, "T-2", requestedBy: "alice/1"));
        Send(s, ++next, Alice, Ev(EventTypes.TaskClaim, Alice) with { TaskId = "T-1" });
        Send(s, ++next, Alice, Ev(EventTypes.TaskClaim, Alice) with { TaskId = "T-2" });
        Send(s, ++next, Alice, Add(Alice, "T-3", requestedBy: "alice/1"));
        Assert.Equal(TaskStatus.Proposed, s.Tasks["T-3"].Status);
    }

    [Fact]
    public void Request_FromHumanApprovedTask_AutoApproves()
    {
        var s = Fresh();
        Open(s, Alice, "T-1");
        Send(s, ++next, Alice, Ev(EventTypes.TaskClaim, Alice) with { TaskId = "T-1" });
        Send(s, ++next, Alice, Add(Alice, "T-2", requestedBy: "alice/1"));
        Assert.Equal(TaskStatus.Open, s.Tasks["T-2"].Status);
    }

    [Fact]
    public void Request_FourthOutstanding_StaysProposed()
    {
        var s = Fresh();
        for (var i = 1; i <= 3; i++) Send(s, i, Alice, Add(Alice, "T-" + i, requestedBy: "alice/1"));
        Send(s, 4, Alice, Add(Alice, "T-4", requestedBy: "alice/1"));
        Assert.All(["T-1", "T-2", "T-3"], id => Assert.Equal(TaskStatus.Open, s.Tasks[id].Status));
        Assert.Equal(TaskStatus.Proposed, s.Tasks["T-4"].Status);
        Send(s, 5, Alice, Ev(EventTypes.TaskDrop, Alice) with { TaskId = "T-1", Human = true });
        Send(s, 6, Alice, Add(Alice, "T-5", requestedBy: "alice/1"));
        Assert.Equal(TaskStatus.Open, s.Tasks["T-5"].Status);
    }

    [Fact]
    public void Request_LimitIsPerPerson()
    {
        var s = Fresh();
        for (var i = 1; i <= 3; i++) Send(s, i, Alice, Add(Alice, "T-" + i, requestedBy: "alice/1"));
        Send(s, 4, Bob, Add(Bob, "T-4", requestedBy: "bob/1"));
        Assert.Equal(TaskStatus.Open, s.Tasks["T-4"].Status);
    }

    [Fact]
    public void Request_ConfigOff_StaysProposed()
    {
        var s = Fresh();
        s.Config.AutoApproveRequests = false;
        Send(s, 1, Alice, Add(Alice, "T-1", requestedBy: "alice/1"));
        Assert.Equal(TaskStatus.Proposed, s.Tasks["T-1"].Status);
    }

    [Fact]
    public void Conflict_FindsOtherSessionsClaim()
    {
        var s = Fresh();
        Send(s, 1, Bob, Ev(EventTypes.Claim, Bob) with { Paths = ["src/b/**"] });
        Send(s, 2, Alice, Ev(EventTypes.Claim, Alice) with { Paths = ["src/a/**"] });
        Assert.Equal("src/b/**", Scheduler.Conflict(s, Alice, "src/b/x.cs")!.Pattern);
        Assert.Null(Scheduler.Conflict(s, Alice, "src/a/x.cs"));
        Assert.Null(Scheduler.Conflict(s, Alice, "docs/x.md"));
        Assert.Equal(["src/a/**"], Scheduler.ClaimsOf(s, Alice).Select(c => c.Pattern));
    }

    [Fact]
    public void Conflict_ReturnsLowestSeqAmongOverlaps()
    {
        var s = Fresh();
        s.Claims.Add(new PathClaim("src/**", Bob, null, 9));
        s.Claims.Add(new PathClaim("src/x/**", new SessionRef("carol/1", "c"), null, 4));
        Assert.Equal(4, Scheduler.Conflict(s, Alice, "src/x/y.cs")!.Seq);
    }

    [Fact]
    public void ClaimsOf_InSeqOrder()
    {
        var s = Fresh();
        s.Claims.Add(new PathClaim("b/**", Alice, null, 9));
        s.Claims.Add(new PathClaim("a/**", Alice, null, 4));
        Assert.Equal([4L, 9L], Scheduler.ClaimsOf(s, Alice).Select(c => c.Seq));
    }

    [Fact]
    public void LatestMergeTouching_PicksHighestSeq()
    {
        var s = Fresh();
        Send(s, 1, Bob, Ev(EventTypes.Merged, Bob) with { Sha = "aaa", Branch = "b1", Files = ["src/a.cs", "src/b.cs"] });
        Send(s, 2, Bob, Ev(EventTypes.Merged, Bob) with { Sha = "bbb", Branch = "b2", Files = ["src/a.cs"] });
        Send(s, 3, Bob, Ev(EventTypes.Merged, Bob) with { Sha = "ccc", Branch = "b3", Files = ["src/c.cs"] });
        Assert.Equal("bbb", Scheduler.LatestMergeTouching(s, "src/a.cs")!.Sha);
        Assert.Equal("aaa", Scheduler.LatestMergeTouching(s, "src/b.cs")!.Sha);
        Assert.Null(Scheduler.LatestMergeTouching(s, "SRC/A.cs"));
    }
}
