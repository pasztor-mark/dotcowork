using System.Text.Json;
using Dwa.Client.Engine;
using Dwa.Client.Hooks;
using Dwa.Client.Mcp;
using Dwa.Protocol.Events;
using Dwa.Protocol.Fold;
using Microsoft.Extensions.Time.Testing;
using TaskStatus = Dwa.Protocol.Fold.TaskStatus;

namespace Dwa.Tests;

public class McpDialogTests
{
    private const string Declined = "Your human declined; nothing was changed. Don't retry unless they ask.";
    private const string TimedOutText = "No answer from your human within 10 minutes; nothing was changed.";

    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-01T10:00:00Z"));
    private readonly FakeRoomSession _room;
    private readonly McpRoom _engine;
    private readonly List<(string Message, JsonElement Schema)> _calls = [];
    private ElicitResult _reply = new(ElicitAction.Decline, default);
    private Action? _beforeReply;

    public McpDialogTests()
    {
        _room = new FakeRoomSession(_time);
        _engine = new McpRoom(_room, new HookDecider(_room, new FakeGit(), _time, "/cfg"));
        _room.Send(FakeRoomSession.Mark, new RoomEvent { T = EventTypes.Lane, Lane = "be" });
    }

    private Task<ElicitResult> Elicit(string message, JsonElement schema, CancellationToken ct)
    {
        _calls.Add((message, schema.Clone()));
        _beforeReply?.Invoke();
        return Task.FromResult(_reply);
    }

    private void Reply(ElicitAction action, string content = "{}") =>
        _reply = new ElicitResult(action, JsonDocument.Parse(content).RootElement.Clone());

    private Task<string> Call(string tool, string args = "{}") =>
        McpTools.CallAsync(tool, JsonDocument.Parse(args).RootElement, _engine, "/repo", Elicit, CancellationToken.None);

    private void Propose(string id, string lane, SessionRef by, string title = "", int prio = 2) =>
        _room.Send(by, new RoomEvent { T = EventTypes.TaskAdd, TaskId = id, Title = title.Length > 0 ? title : "title " + id, Lane = lane, Prio = prio, Detail = "d" });

    private void ProposeThree()
    {
        Propose("T1", "be", FakeRoomSession.Bob);
        Propose("T2", "fe", FakeRoomSession.Bob);
        Propose("T3", "fe", FakeRoomSession.Mark);
    }

    private static string[] Props(JsonElement schema) =>
        schema.GetProperty("properties").EnumerateObject().Select(p => p.Name).ToArray();

    private RoomEvent Single(string type) => Assert.Single(_room.Posted, e => e.T == type);

    [Fact]
    public void HumanFlag_Truth()
    {
        Assert.True(RoomSession.HumanFlag(false, new RoomEvent { Human = true }));
        Assert.Null(RoomSession.HumanFlag(false, new RoomEvent()));
        Assert.True(RoomSession.HumanFlag(true, new RoomEvent()));
    }

    [Fact]
    public async Task ApproveTasks_Default_OnlyMine()
    {
        ProposeThree();
        Reply(ElicitAction.Accept, """{"T1":true,"T3":true}""");
        var text = await Call("approve_tasks");
        var (message, schema) = Assert.Single(_calls);
        Assert.Equal("Approve these room tasks?", message);
        Assert.Equal(["T1", "T3"], Props(schema));
        Assert.Equal("T1 · lane be · prio 2", schema.GetProperty("properties").GetProperty("T1").GetProperty("title").GetString());
        Assert.True(schema.GetProperty("properties").GetProperty("T1").GetProperty("default").GetBoolean());
        var e = Single(EventTypes.TaskApprove);
        Assert.Equal(["T1", "T3"], e.TaskIds!);
        Assert.True(e.Human);
        Assert.Equal(TaskStatus.Open, _room.State.Tasks["T1"].Status);
        Assert.Equal(TaskStatus.Open, _room.State.Tasks["T3"].Status);
        Assert.Equal(TaskStatus.Proposed, _room.State.Tasks["T2"].Status);
        Assert.Equal("Approved T1, T3.", text);
    }

    [Fact]
    public async Task ApproveTasks_ExplicitOtherLane_Allowed()
    {
        ProposeThree();
        Reply(ElicitAction.Decline);
        await Call("approve_tasks", """{"taskIds":["T2"]}""");
        Assert.Equal(["T2"], Props(Assert.Single(_calls).Schema));
    }

    [Fact]
    public async Task ApproveTasks_UntickedNotApproved()
    {
        ProposeThree();
        Reply(ElicitAction.Accept, """{"T1":true,"T3":false}""");
        Assert.Equal("Approved T1.", await Call("approve_tasks"));
        Assert.Equal(["T1"], Single(EventTypes.TaskApprove).TaskIds!);
        Assert.Equal(TaskStatus.Proposed, _room.State.Tasks["T3"].Status);
    }

    [Fact]
    public async Task ApproveTasks_MalformedContent_PostsNothing()
    {
        ProposeThree();
        Reply(ElicitAction.Accept, """{"T1":"yes"}""");
        Assert.Equal("Nothing approved.", await Call("approve_tasks"));
        Assert.Empty(_room.Posted);
    }

    [Fact]
    public async Task ApproveTasks_BadIds_ErrorNoDialog()
    {
        ProposeThree();
        _room.Send(FakeRoomSession.Ui, new RoomEvent { T = EventTypes.TaskApprove, TaskIds = ["T1"], Human = true });
        var unknown = await Assert.ThrowsAsync<ToolException>(() => Call("approve_tasks", """{"taskIds":["T3","T9"]}"""));
        Assert.Contains("T9", unknown.Message);
        var open = await Assert.ThrowsAsync<ToolException>(() => Call("approve_tasks", """{"taskIds":["T1"]}"""));
        Assert.Contains("T1", open.Message);
        Assert.Empty(_calls);
    }

    [Fact]
    public async Task ApproveTasks_NothingToApprove()
    {
        Propose("T2", "fe", FakeRoomSession.Bob);
        Assert.Equal("Nothing to approve.", await Call("approve_tasks"));
        Assert.Empty(_calls);
    }

    [Fact]
    public async Task ApproveTasks_StateChangedDuringDialog_SkipsStale()
    {
        ProposeThree();
        _beforeReply = () => _room.Send(FakeRoomSession.Ui, new RoomEvent { T = EventTypes.TaskApprove, TaskIds = ["T1"], Human = true });
        Reply(ElicitAction.Accept, """{"T1":true,"T3":true}""");
        var text = await Call("approve_tasks");
        Assert.Equal(["T3"], Single(EventTypes.TaskApprove).TaskIds!);
        Assert.Contains("Skipped (no longer awaiting approval): T1.", text);
    }

    [Fact]
    public async Task ApproveTasks_Claim()
    {
        ProposeThree();
        Reply(ElicitAction.Accept, """{"T1":true}""");
        var text = await Call("approve_tasks", """{"taskIds":["T1"],"claim":"T1"}""");
        Assert.EndsWith(" Claimed T1.", text);
        Assert.Equal(TaskStatus.Claimed, _room.State.Tasks["T1"].Status);
        Assert.Equal("mark/2", _room.State.Tasks["T1"].Holder!.Value.Sender);
    }

    [Fact]
    public async Task ApproveTasks_ClaimLostRace_ReportsHolder()
    {
        ProposeThree();
        _room.WaitResult = e =>
        {
            if (e.T == EventTypes.TaskApprove) _room.HoldTask(FakeRoomSession.Bob, "T1");
            return true;
        };
        Reply(ElicitAction.Accept, """{"T1":true}""");
        var text = await Call("approve_tasks", """{"taskIds":["T1"],"claim":"T1"}""");
        Assert.Equal("Approved T1. Claim on T1 lost to bob/1.", text);
        Assert.Equal("bob/1", _room.State.Tasks["T1"].Holder!.Value.Sender);
        Assert.Equal(true, Single(EventTypes.TaskApprove).Human);
        Assert.NotEqual(true, Single(EventTypes.TaskClaim).Human);
    }

    [Fact]
    public async Task ApproveTasks_ClaimUnticked_NotClaimed()
    {
        ProposeThree();
        Reply(ElicitAction.Accept, """{"T1":false}""");
        var text = await Call("approve_tasks", """{"taskIds":["T1"],"claim":"T1"}""");
        Assert.EndsWith(" T1 was not approved, so it was not claimed.", text);
        Assert.Empty(_room.Posted);
    }

    [Fact]
    public async Task ApproveTasks_ClaimNotInList_ErrorNoDialog()
    {
        ProposeThree();
        var ex = await Assert.ThrowsAsync<ToolException>(() => Call("approve_tasks", """{"taskIds":["T1"],"claim":"T9"}"""));
        Assert.Equal("claim must be one of the task ids being approved", ex.Message);
        Assert.Empty(_calls);
    }

    private static readonly (string Tool, string Args)[] DialogCalls =
    [
        ("approve_tasks", """{"taskIds":["T1"]}"""),
        ("drop_task", """{"taskId":"T1","reason":"no"}"""),
        ("edit_task", """{"taskId":"T1","prio":1}"""),
        ("pause_session", """{"target":"bob"}"""),
        ("resume_session", """{"target":"bob"}"""),
    ];

    public static TheoryData<string, string> DialogCallData()
    {
        var d = new TheoryData<string, string>();
        foreach (var (tool, args) in DialogCalls) d.Add(tool, args);
        return d;
    }

    [Theory]
    [MemberData(nameof(DialogCallData))]
    public async Task DialogTools_DeclineCancelTimeout_PostNothing(string tool, string args)
    {
        ProposeThree();
        foreach (var (action, expected) in new[] { (ElicitAction.Decline, Declined), (ElicitAction.Cancel, Declined), (ElicitAction.TimedOut, TimedOutText) })
        {
            Reply(action);
            Assert.Equal(expected, await Call(tool, args));
        }
        Assert.Equal(3, _calls.Count);
        Assert.Empty(_room.Posted);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DialogTools_Unsupported_FallbackNamesCli(bool failed)
    {
        ProposeThree();
        Reply(failed ? ElicitAction.Failed : ElicitAction.Unsupported);
        var approve = await Assert.ThrowsAsync<ToolException>(() => Call("approve_tasks", """{"taskIds":["T1","T3"]}"""));
        Assert.Contains("This needs your human's confirmation, and this client can't show a dialog.", approve.Message);
        Assert.Contains("`dcw approve T1 T3`", approve.Message);
        Assert.Contains("use /room ui.", approve.Message);
        var pause = await Assert.ThrowsAsync<ToolException>(() => Call("pause_session", """{"target":"bob"}"""));
        Assert.Contains("`dcw pause bob`", pause.Message);
        var resume = await Assert.ThrowsAsync<ToolException>(() => Call("resume_session", """{"target":"bob"}"""));
        Assert.Contains("`dcw resume bob`", resume.Message);
        var edit = await Assert.ThrowsAsync<ToolException>(() => Call("edit_task", """{"taskId":"T1","detail":"x"}"""));
        Assert.Contains("`dcw edit T1`", edit.Message);
        var edit2 = await Assert.ThrowsAsync<ToolException>(() => Call("edit_task", """{"taskId":"T1","prio":1,"lane":"fe"}"""));
        Assert.Contains("`dcw edit T1 --prio 1 --lane 'fe'`", edit2.Message);
        var drop = await Assert.ThrowsAsync<ToolException>(() => Call("drop_task", """{"taskId":"T1","reason":"it's dead"}"""));
        Assert.Contains("`dcw drop T1 'it'\\''s dead'`", drop.Message);
        Assert.Empty(_room.Posted);
    }

    [Fact]
    public async Task DropTask_Accept_PostsHumanDrop()
    {
        Propose("T1", "be", FakeRoomSession.Bob, "Fix \"it\"");
        Reply(ElicitAction.Accept);
        Assert.Equal("Dropped T1.", await Call("drop_task", """{"taskId":"T1","reason":"obsolete"}"""));
        Assert.Equal("Drop T1 'Fix \"it\"'? Reason: obsolete", Assert.Single(_calls).Message);
        var e = Single(EventTypes.TaskDrop);
        Assert.True(e.Human);
        Assert.Equal("T1", e.TaskId);
        Assert.Equal("obsolete", e.Reason);
        Assert.Equal(TaskStatus.Dropped, _room.State.Tasks["T1"].Status);
    }

    [Fact]
    public async Task DropTask_DoneOrUnknown_ErrorNoDialog()
    {
        _room.OpenTask("T1");
        _room.HoldTask(FakeRoomSession.Mark, "T1");
        _room.Send(FakeRoomSession.Mark, new RoomEvent { T = EventTypes.TaskDone, TaskId = "T1", Summary = "s" });
        await Assert.ThrowsAsync<ToolException>(() => Call("drop_task", """{"taskId":"T1","reason":"r"}"""));
        await Assert.ThrowsAsync<ToolException>(() => Call("drop_task", """{"taskId":"T9","reason":"r"}"""));
        Assert.Empty(_calls);
    }

    [Fact]
    public async Task EditTask_Accept_MessageShowsDiff()
    {
        Propose("T1", "be", FakeRoomSession.Bob);
        Reply(ElicitAction.Accept);
        Assert.Equal("Edited T1.", await Call("edit_task", """{"taskId":"T1","prio":1,"deps":["T2","T3"],"title":"new"}"""));
        var message = Assert.Single(_calls).Message;
        Assert.StartsWith("Edit T1 'title T1'?", message);
        Assert.Contains("\nprio: 2 → 1", message);
        Assert.Contains("\ntitle: title T1 → new", message);
        Assert.Contains("\ndeps:  → T2, T3", message);
        var e = Single(EventTypes.TaskEdit);
        Assert.True(e.Human);
        Assert.Equal(1, e.Prio);
        Assert.Equal(1, _room.State.Tasks["T1"].Prio);
        Assert.Equal("new", _room.State.Tasks["T1"].Title);
    }

    [Fact]
    public async Task EditTask_Invalid_ErrorNoDialog()
    {
        Propose("T1", "be", FakeRoomSession.Bob);
        await Assert.ThrowsAsync<ToolException>(() => Call("edit_task", """{"taskId":"T1"}"""));
        await Assert.ThrowsAsync<ToolException>(() => Call("edit_task", """{"taskId":"T9","prio":1}"""));
        await Assert.ThrowsAsync<ToolException>(() => Call("edit_task", """{"taskId":"T1","prio":9}"""));
        Assert.Empty(_calls);
    }

    [Fact]
    public async Task PauseSession_Self_Refused()
    {
        var ex = await Assert.ThrowsAsync<ToolException>(() => Call("pause_session", """{"target":"mark/2"}"""));
        Assert.Equal("Use pause_self to pause this session.", ex.Message);
        await Assert.ThrowsAsync<ToolException>(() => Call("pause_session", """{"target":"BAD target"}"""));
        Assert.Empty(_calls);
    }

    [Fact]
    public async Task PauseSession_Accept_PostsHumanPause()
    {
        Reply(ElicitAction.Accept);
        Assert.Equal("Paused bob.", await Call("pause_session", """{"target":"bob"}"""));
        Assert.Equal("Pause bob?", Assert.Single(_calls).Message);
        Assert.Equal("""{"type":"object","properties":{}}""", Assert.Single(_calls).Schema.GetRawText());
        var e = Single(EventTypes.Pause);
        Assert.Equal("bob", e.Target);
        Assert.True(e.Human);
    }

    [Fact]
    public async Task ResumeSession_Accept()
    {
        _room.Pause("*");
        Reply(ElicitAction.Accept);
        Assert.Equal("Resumed *.", await Call("resume_session", """{"target":"*"}"""));
        var e = Single(EventTypes.Resume);
        Assert.Equal("*", e.Target);
        Assert.True(e.Human);
        Assert.False(_room.State.Pauses["*"].Paused);
    }

    [Fact]
    public async Task NonDialogTools_NeverPostHuman()
    {
        _room.OpenTask("T1", lane: "be");
        _room.OpenTask("T2", lane: "be");
        _room.OpenTask("T3", lane: "be");
        _room.HoldTask(FakeRoomSession.Mark, "T1");
        _room.HoldTask(FakeRoomSession.Mark, "T2");
        var calls = new (string, string)[]
        {
            ("room_state", "{}"),
            ("post_brief", """{"text":"b"}"""),
            ("set_lane", """{"lane":"be"}"""),
            ("set_config", """{"base":"main"}"""),
            ("propose_tasks", """{"tasks":[{"title":"t","detail":"d","lane":"be","prio":2}]}"""),
            ("claim_task", """{"taskId":"T3"}"""),
            ("claim_paths", """{"paths":["a.txt"]}"""),
            ("release_paths", """{"paths":["a.txt"]}"""),
            ("task_done", """{"taskId":"T1","summary":"s"}"""),
            ("task_release", """{"taskId":"T2","reason":"r"}"""),
            ("request", """{"lane":"fe","title":"t","detail":"d"}"""),
            ("note", """{"text":"n"}"""),
            ("pause_self", "{}"),
            ("resume_self", "{}"),
        };
        Assert.Equal(
            McpTools.All.Select(d => d.RootElement.GetProperty("name").GetString()!).Order(),
            calls.Select(c => c.Item1).Concat(McpTools.DialogTools).Order());
        foreach (var (tool, args) in calls) await Call(tool, args);
        Assert.Empty(_calls);
        Assert.NotEmpty(_room.Posted);
        Assert.All(_room.Posted, e => Assert.NotEqual(true, e.Human));
    }

    [Fact]
    public async Task ApproveTasks_HostileTitles_SchemaStaysValidAndClean()
    {
        var hostile = "evil\"}],\"x\":[{\n\u0007\u001b[31mred\\ \"quoted\"\r\nline2";
        Propose("T1", "be", FakeRoomSession.Mark, hostile);
        Reply(ElicitAction.Decline);
        await Call("approve_tasks");
        var schema = Assert.Single(_calls).Schema;
        Assert.Equal(["T1"], Props(schema));
        var description = schema.GetProperty("properties").GetProperty("T1").GetProperty("description").GetString()!;
        Assert.DoesNotContain('\n', description);
        Assert.DoesNotContain('\r', description);
        Assert.DoesNotContain('\u0007', description);
        Assert.DoesNotContain('\u001b', description);
        Assert.Contains("evil\"}],\"x\":[{", description);
        Assert.Contains("\"quoted\"", description);
        JsonDocument.Parse(schema.GetRawText());
    }

    [Fact]
    public void Mine_LaneOrPerson()
    {
        ProposeThree();
        var self = FakeRoomSession.Mark;
        var s = _room.State;
        Assert.True(Delivery.Mine(s, self, s.Tasks["T1"]));
        Assert.False(Delivery.Mine(s, self, s.Tasks["T2"]));
        Assert.True(Delivery.Mine(s, self, s.Tasks["T3"]));
        Assert.False(Delivery.Mine(s, FakeRoomSession.Ui, s.Tasks["T1"]));
    }
}
