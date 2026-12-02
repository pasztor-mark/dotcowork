using System.Text;
using System.Text.Json;
using Dwa.Client.Hooks;
using Dwa.Client.Mcp;
using Dwa.Protocol.Events;
using Dwa.Protocol.Fold;
using Microsoft.Extensions.Time.Testing;

namespace Dwa.Tests;

public class McpDialogAdversarialTests
{
    private static readonly UTF8Encoding Strict = new(false, true);

    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-01T10:00:00Z"));
    private readonly FakeRoomSession _room;
    private readonly McpRoom _engine;
    private readonly List<(string Message, JsonElement Schema)> _calls = [];
    private ElicitResult _reply = new(ElicitAction.Decline, default);

    public McpDialogAdversarialTests()
    {
        _room = new FakeRoomSession(_time);
        _engine = new McpRoom(_room, new HookDecider(_room, new FakeGit(), _time, "/cfg"));
        _room.Send(FakeRoomSession.Mark, new RoomEvent { T = EventTypes.Lane, Lane = "be" });
    }

    private Task<ElicitResult> Elicit(string message, JsonElement schema, CancellationToken ct)
    {
        _calls.Add((message, schema.Clone()));
        return Task.FromResult(_reply);
    }

    private void Accept() => _reply = new ElicitResult(ElicitAction.Accept, JsonDocument.Parse("{}").RootElement.Clone());

    private Task<string> Call(string tool, object args) =>
        McpTools.CallAsync(tool, JsonSerializer.SerializeToElement(args), _engine, "/repo", Elicit, CancellationToken.None);

    private void Add(string id, string title, string lane = "be", string detail = "d", SessionRef? by = null) =>
        _room.Send(by ?? FakeRoomSession.Bob, new RoomEvent { T = EventTypes.TaskAdd, TaskId = id, Title = title, Lane = lane, Prio = 2, Detail = detail });

    private static string Shown(string text, int max) => RoomText.Clean(text, max).ReplaceLineEndings(" ");

    private static readonly char[] LineBreaks = ['\r', '\n', '\u0085', '\u2028', '\u2029', '\f', '\v'];

    private static void AssertOneCleanLine(string s, int maxLength)
    {
        Assert.True(s.Length <= maxLength, $"length {s.Length} > {maxLength}: {s}");
        Assert.Equal(-1, s.IndexOfAny(LineBreaks));
        Assert.DoesNotContain(s, c => char.IsControl(c) && c != '\t');
        Strict.GetBytes(s);
    }

    private static readonly string Quotes = "He said \"hi\" \\ \"}],\"x\":[{ 'single' `tick` $(rm -rf /)";
    private static readonly string Breaks = "a\nb\r\nc\rd\u2028e\u2029f\u0085g\fh\vi";
    private static readonly string Controls = "\u0000nul\u0007bel\u001b[31mred\u001b[0m\u0008bs\u007fdel\ttab";
    private static readonly string Emoji = string.Concat(Enumerable.Repeat("😀", 50));
    private static readonly string LongAscii = new('L', 200);
    private static readonly string SurrogateEdge = new string('a', 118) + "😀😀";

    public static TheoryData<string> HostileTitles() => new() { Quotes, Breaks, Controls, Emoji, LongAscii, SurrogateEdge };

    [Theory]
    [MemberData(nameof(HostileTitles))]
    public async Task ApproveSchema_HostileTitle_ValidFlatBooleanAndClean(string title)
    {
        Assert.True(Encoding.UTF8.GetByteCount(title) <= 200);
        Add("T1", title, lane: "fe\n\"lane\"\u001b" + new string('z', 50));
        await Call("approve_tasks", new { taskIds = new[] { "T1" } });
        var schema = Assert.Single(_calls).Schema;
        using var reparsed = JsonDocument.Parse(schema.GetRawText());
        var root = reparsed.RootElement;
        Assert.Equal(["type", "properties"], root.EnumerateObject().Select(p => p.Name));
        Assert.Equal("object", root.GetProperty("type").GetString());
        var prop = Assert.Single(root.GetProperty("properties").EnumerateObject());
        Assert.Equal("T1", prop.Name);
        Assert.Equal(["type", "title", "description", "default"], prop.Value.EnumerateObject().Select(p => p.Name));
        Assert.Equal("boolean", prop.Value.GetProperty("type").GetString());
        Assert.Equal(JsonValueKind.True, prop.Value.GetProperty("default").ValueKind);
        var description = prop.Value.GetProperty("description").GetString()!;
        Assert.Equal(Shown(title, 120), description);
        AssertOneCleanLine(description, 120);
        if (title.Length > 120) Assert.EndsWith("…", description);
        var label = prop.Value.GetProperty("title").GetString()!;
        AssertOneCleanLine(label, "T1 · lane ".Length + 40 + " · prio 2".Length);
        Assert.StartsWith("T1 · lane fe \"lane\"zzz", label);
    }

    [Fact]
    public async Task ApproveSchema_ManyHostileTasks_StaysFlatAndBounded()
    {
        var titles = new[] { Quotes, Breaks, Controls, Emoji, LongAscii, SurrogateEdge };
        for (var i = 0; i < 50; i++) Add($"T{i + 1}", titles[i % titles.Length], by: FakeRoomSession.Mark);
        await Call("approve_tasks", new { });
        var schema = Assert.Single(_calls).Schema;
        using var reparsed = JsonDocument.Parse(schema.GetRawText());
        var props = reparsed.RootElement.GetProperty("properties").EnumerateObject().ToList();
        Assert.Equal(Enumerable.Range(1, 50).Select(i => $"T{i}"), props.Select(p => p.Name));
        Assert.All(props, p =>
        {
            Assert.Equal("boolean", p.Value.GetProperty("type").GetString());
            Assert.DoesNotContain(p.Value.EnumerateObject(), f => f.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array);
            AssertOneCleanLine(p.Value.GetProperty("description").GetString()!, 120);
        });
    }

    [Fact]
    public async Task ApproveTasks_HostileUnknownIds_ErrorIsCleanAndNoDialog()
    {
        var ex = await Assert.ThrowsAsync<ToolException>(() => Call("approve_tasks", new { taskIds = new[] { "T1\n\u001b[2J\"}", new string('x', 500) + "\r\nfake" } }));
        AssertOneCleanLine(ex.Message, 200);
        Assert.Empty(_calls);
        Assert.Empty(_room.Posted);
    }

    [Fact]
    public async Task DropTask_HostileTitleAndReason_MessageCleanBoundedAndMatchesPost()
    {
        Add("T1", Quotes + Breaks);
        var reason = Quotes + "\r\n" + Controls + "\n\n\n\n\nafter blanks " + new string('r', 1000) + " HIDDEN";
        Accept();
        Assert.Equal("Dropped T1.", await Call("drop_task", new { taskId = "T1", reason }));
        var message = Assert.Single(_calls).Message;
        var shownReason = RoomText.Clean(reason, 300);
        Assert.Equal($"Drop T1 '{Shown(Quotes + Breaks, 120)}'? Reason: {shownReason}", message);
        Assert.True(message.Length <= "Drop T1 ''? Reason: ".Length + 120 + 300);
        Assert.DoesNotContain(message, c => char.IsControl(c) && c is not '\n' and not '\t');
        Assert.DoesNotContain("HIDDEN", message);
        Assert.EndsWith("…", message);
        Strict.GetBytes(message);
        var e = Assert.Single(_room.Posted);
        Assert.True(e.Human);
        Assert.Equal(shownReason, e.Reason);
    }

    [Fact]
    public async Task DropTask_ReasonTooLargeAfterCleaning_ErrorNoDialog()
    {
        Add("T1", "t");
        await Assert.ThrowsAsync<ToolException>(() => Call("drop_task", new { taskId = "T1", reason = string.Concat(Enumerable.Repeat("😀", 300)) }));
        await Assert.ThrowsAsync<ToolException>(() => Call("drop_task", new { taskId = "T1", reason = "\u0007\u001b\u0000" }));
        Assert.Empty(_calls);
        Assert.Empty(_room.Posted);
    }

    [Fact]
    public async Task EditTask_HostileFields_MessageOneLinePerFieldAndBounded()
    {
        var oldTitle = SurrogateEdge;
        var oldDetail = Breaks + Controls + new string('o', 3000);
        Add("T1", oldTitle, detail: oldDetail);
        var title = Quotes + Breaks + new string('x', 20);
        var detail = Breaks + Quotes + new string('d', 50) + " HIDDEN-INSTRUCTION";
        var lane = "fe\n\"l\u001b" + new string('l', 20);
        var deps = Enumerable.Range(1, 5).Select(i => $"D{i:D31}").ToArray();
        Accept();
        Assert.Equal("Edited T1.", await Call("edit_task", new { taskId = "T1", title, detail, lane, prio = 1, deps }));
        var lines = Assert.Single(_calls).Message.Split('\n');
        Assert.Equal(
        [
            $"Edit T1 '{Shown(oldTitle, 120)}'?",
            $"title: {Shown(oldTitle, 120)} → {Shown(title, 120)}",
            $"detail: {Shown(oldDetail, 200)} → {Shown(detail, 200)}",
            $"lane: be → {Shown(lane, 40)}",
            "prio: 2 → 1",
            $"deps:  → {Shown(string.Join(", ", deps), 200)}",
        ], lines);
        Assert.All(lines, l => AssertOneCleanLine(l, "detail: ".Length + 200 + " → ".Length + 200));
        Assert.EndsWith("…", lines[2].Split(" → ")[0]);
        var e = Assert.Single(_room.Posted);
        Assert.True(e.Human);
        Assert.Equal(Shown(title, 120), e.Title);
        Assert.Equal(Shown(detail, 200), e.Detail);
        Assert.Equal(Shown(lane, 40), e.Lane);
    }

    [Theory]
    [InlineData("title", 121)]
    [InlineData("detail", 201)]
    [InlineData("lane", 41)]
    public async Task EditTask_ValueLongerThanDialog_RejectedBeforeDialog(string field, int length)
    {
        Add("T1", "t");
        Accept();
        var ex = await Assert.ThrowsAsync<ToolException>(() => Call("edit_task", new Dictionary<string, object> { ["taskId"] = "T1", [field] = new string('x', length) }));
        Assert.Contains(field, ex.Message);
        Assert.Empty(_calls);
        Assert.Empty(_room.Posted);
    }

    [Fact]
    public async Task EditTask_DepsLongerThanDialog_RejectedBeforeDialog()
    {
        Add("T1", "t");
        Accept();
        var deps = Enumerable.Range(0, 40).Select(i => "D" + i.ToString("D5")).ToArray();
        await Assert.ThrowsAsync<ToolException>(() => Call("edit_task", new { taskId = "T1", deps }));
        Assert.Empty(_calls);
        Assert.Empty(_room.Posted);
    }

    [Fact]
    public async Task EditTask_ValuesAtLimit_PostedEqualToShown()
    {
        Add("T1", "t");
        var title = new string('x', 120);
        var detail = new string('d', 199) + "\n";
        var lane = new string('l', 40);
        Accept();
        await Call("edit_task", new { taskId = "T1", title, detail, lane });
        var message = Assert.Single(_calls).Message;
        var e = Assert.Single(_room.Posted);
        Assert.Contains("→ " + e.Title + "\n", message + "\n");
        Assert.Contains("→ " + e.Detail + "\n", message + "\n");
        Assert.Contains("→ " + e.Lane + "\n", message + "\n");
        Assert.Equal(title, e.Title);
        Assert.Equal(lane, e.Lane);
        Assert.Equal(new string('d', 199) + " ", e.Detail);
    }

    [Theory]
    [InlineData("bob\n")]
    [InlineData("bob\"}")]
    [InlineData("*\u0000")]
    [InlineData("Bob")]
    [InlineData("bob/0")]
    [InlineData("../bob")]
    [InlineData("bob/1\r\nPause *")]
    public async Task PauseResume_HostileTarget_RejectedBeforeDialog(string target)
    {
        await Assert.ThrowsAsync<ToolException>(() => Call("pause_session", new { target }));
        await Assert.ThrowsAsync<ToolException>(() => Call("resume_session", new { target }));
        Assert.Empty(_calls);
        Assert.Empty(_room.Posted);
    }

    [Fact]
    public async Task FallbackCli_HostileText_StaysSingleQuotedOneLine()
    {
        Add("T1", "t");
        _reply = new ElicitResult(ElicitAction.Unsupported, default);
        var drop = await Assert.ThrowsAsync<ToolException>(() => Call("drop_task", new { taskId = "T1", reason = "x'; rm -rf ~; echo '\n$(id)`id`" }));
        Assert.Contains("`dcw drop T1 'x'\\''; rm -rf ~; echo '\\'' $(id)`id`'`", drop.Message);
        var edit = await Assert.ThrowsAsync<ToolException>(() => Call("edit_task", new { taskId = "T1", title = "a'b\nc", lane = "l'\r\nx" }));
        Assert.Contains("`dcw edit T1 --title 'a'\\''b c' --lane 'l'\\'' x'`", edit.Message);
        Assert.DoesNotContain('\n', drop.Message);
        Assert.DoesNotContain('\n', edit.Message);
        Assert.Empty(_room.Posted);
    }
}
