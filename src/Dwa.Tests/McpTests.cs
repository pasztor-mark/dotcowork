using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Dwa.Client.Hooks;
using Dwa.Client.Mcp;
using Dwa.Protocol.Events;
using Dwa.Protocol.Fold;
using Microsoft.Extensions.Time.Testing;
using TaskStatus = Dwa.Protocol.Fold.TaskStatus;

namespace Dwa.Tests;

public class McpTests
{
    private static readonly string[] ToolNames =
    [
        "approve_tasks", "claim_paths", "claim_task", "drop_task", "edit_task", "note", "pause_self", "pause_session",
        "post_brief", "propose_tasks", "release_paths", "request", "resume_self", "resume_session", "room_state",
        "set_config", "set_lane", "task_done", "task_release",
    ];

    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-01T10:00:00Z"));
    private readonly FakeRoomSession _room;
    private readonly McpServer _server;
    private McpRoom? _engine;
    private int _id;

    public McpTests()
    {
        _room = new FakeRoomSession(_time);
        var decider = new HookDecider(_room, new FakeGit(), _time, "/cfg");
        _engine = new McpRoom(_room, decider);
        _server = new McpServer(() => _engine, "/repo");
    }

    private static string Req(int id, string method, string? paramsJson = null) =>
        $$"""{"jsonrpc":"2.0","id":{{id}},"method":"{{method}}"{{(paramsJson is null ? "" : $",\"params\":{paramsJson}")}}}""";

    private static async Task<(List<JsonElement> Out, string Log)> Run(McpServer server, params string[] lines)
    {
        var input = new MemoryStream(Encoding.UTF8.GetBytes(string.Join('\n', lines) + "\n"));
        var output = new MemoryStream();
        var log = new StringWriter();
        await server.RunAsync(input, output, log, CancellationToken.None);
        var replies = Encoding.UTF8.GetString(output.ToArray())
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonDocument.Parse(l).RootElement.Clone())
            .ToList();
        return (replies, log.ToString());
    }

    private static JsonElement ById(List<JsonElement> replies, int id) => replies.Single(r => r.GetProperty("id").ValueKind == JsonValueKind.Number && r.GetProperty("id").GetInt32() == id);

    private async Task<JsonElement> Call(string tool, string argsJson = "{}")
    {
        var (replies, _) = await Run(_server, Req(++_id, "tools/call", $$"""{"name":"{{tool}}","arguments":{{argsJson.ReplaceLineEndings(" ")}}}"""));
        return Assert.Single(replies).GetProperty("result");
    }

    private static string TextOf(JsonElement result) => result.GetProperty("content")[0].GetProperty("text").GetString()!;

    private static bool IsError(JsonElement result) => result.TryGetProperty("isError", out var e) && e.GetBoolean();

    private static void CollectProperties(JsonElement schema, List<string> into)
    {
        if (schema.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in schema.EnumerateObject())
            {
                if (p.Name == "properties" && p.Value.ValueKind == JsonValueKind.Object)
                    foreach (var prop in p.Value.EnumerateObject()) into.Add(prop.Name);
                CollectProperties(p.Value, into);
            }
        }
        else if (schema.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in schema.EnumerateArray()) CollectProperties(item, into);
        }
    }

    [Fact]
    public async Task Initialize_EchoesProtocolVersion()
    {
        foreach (var version in new[] { "2025-06-18", "1999-01-01" })
        {
            var (replies, _) = await Run(_server,
                Req(1, "initialize", "{\"protocolVersion\":\"" + version + "\",\"capabilities\":{},\"clientInfo\":{\"name\":\"t\",\"version\":\"0\"}}"),
                """{"jsonrpc":"2.0","method":"notifications/initialized"}""",
                Req(2, "ping"));
            Assert.Equal(2, replies.Count);
            var result = ById(replies, 1).GetProperty("result");
            Assert.Equal("2.0", ById(replies, 1).GetProperty("jsonrpc").GetString());
            Assert.Equal(version, result.GetProperty("protocolVersion").GetString());
            Assert.Equal(JsonValueKind.Object, result.GetProperty("capabilities").GetProperty("tools").ValueKind);
            Assert.False(string.IsNullOrEmpty(result.GetProperty("instructions").GetString()));
            Assert.Equal("dotcowork", result.GetProperty("serverInfo").GetProperty("name").GetString());
            Assert.False(string.IsNullOrEmpty(result.GetProperty("serverInfo").GetProperty("version").GetString()));
            Assert.Empty(ById(replies, 2).GetProperty("result").EnumerateObject());
        }
    }

    [Fact]
    public async Task ToolsList_ExactNames()
    {
        var (replies, _) = await Run(_server, Req(1, "tools/list"));
        var tools = ById(replies, 1).GetProperty("result").GetProperty("tools").EnumerateArray().ToList();
        Assert.Equal(ToolNames, tools.Select(t => t.GetProperty("name").GetString()!).OrderBy(n => n, StringComparer.Ordinal));
        Assert.All(tools, t =>
        {
            Assert.False(string.IsNullOrEmpty(t.GetProperty("description").GetString()));
            Assert.Equal("object", t.GetProperty("inputSchema").GetProperty("type").GetString());
        });
    }

    [Fact]
    public async Task NoTool_AcceptsSecrets()
    {
        var (replies, _) = await Run(_server, Req(1, "tools/list"));
        var names = new List<string>();
        foreach (var tool in ById(replies, 1).GetProperty("result").GetProperty("tools").EnumerateArray())
            CollectProperties(tool.GetProperty("inputSchema"), names);
        Assert.NotEmpty(names);
        Assert.DoesNotContain(names, n => n.Contains("password", StringComparison.OrdinalIgnoreCase)
            || n.Contains("secret", StringComparison.OrdinalIgnoreCase)
            || n.Contains("link", StringComparison.OrdinalIgnoreCase)
            || n.Contains("token", StringComparison.OrdinalIgnoreCase)
            || n.Equals("human", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ClaimTask_ReturnsGrantedOrLost()
    {
        _room.OpenTask("T1");
        _room.OpenTask("T2");
        _room.HoldTask(FakeRoomSession.Bob, "T2");
        var granted = await Call("claim_task", """{"taskId":"T1"}""");
        Assert.False(IsError(granted));
        Assert.Equal("granted", TextOf(granted));
        var lost = await Call("claim_task", """{"taskId":"T2"}""");
        Assert.False(IsError(lost));
        Assert.Equal("lost to bob/1", TextOf(lost));
    }

    [Fact]
    public async Task ClaimPaths_ReturnsGrantedOrLost()
    {
        _room.ClaimFor(FakeRoomSession.Bob, "src/b.ts");
        Assert.Equal("granted", TextOf(await Call("claim_paths", """{"paths":["src/a.ts"]}""")));
        Assert.Equal("lost to bob/1", TextOf(await Call("claim_paths", """{"paths":["src/b.ts"]}""")));
        var released = await Call("release_paths", """{"paths":["src/a.ts"]}""");
        Assert.False(IsError(released));
        Assert.DoesNotContain(_room.State.Claims, c => c.Holder == FakeRoomSession.Mark);
    }

    [Fact]
    public async Task ProposeTasks_AssignsTaskIds()
    {
        _room.OpenTask("T1");
        _room.OpenTask("T3");
        var result = await Call("propose_tasks", """
            {"tasks":[{"title":"a","detail":"da","lane":"be","prio":1},
                      {"title":"b","detail":"db","lane":"fe","prio":2,"deps":["T1"]},
                      {"taskId":"X-9","title":"c","detail":"dc","lane":"fe","prio":3},
                      {"title":"d","detail":"dd","lane":"be","prio":2}]}
            """);
        Assert.False(IsError(result), TextOf(result));
        var adds = _room.Posted.Where(e => e.T == EventTypes.TaskAdd).ToList();
        Assert.Equal(["T2", "T4", "X-9", "T5"], adds.Select(e => e.TaskId!));
        Assert.Equal(["T1"], adds[1].Deps!);
        Assert.Equal(1, adds[0].Prio);
        Assert.Contains("T2", TextOf(result));
        Assert.Contains("T5", TextOf(result));
        Assert.Equal(TaskStatus.Proposed, _room.State.Tasks["T2"].Status);
    }

    [Fact]
    public async Task ProposeTasks_InvalidInput_IsErrorAndPostsNothing()
    {
        var result = await Call("propose_tasks", """{"tasks":[{"title":"ok","detail":"d","lane":"be","prio":2},{"title":"bad","detail":"d","lane":"be","prio":9}]}""");
        Assert.True(IsError(result));
        Assert.Empty(_room.Posted);
        Assert.True(IsError(await Call("propose_tasks", """{"tasks":[]}""")));
        Assert.True(IsError(await Call("post_brief", "{}")));
    }

    [Fact]
    public async Task TaskDone_PostsMergedThenDone()
    {
        _room.OpenTask("T1");
        _room.HoldTask(FakeRoomSession.Mark, "T1");
        var result = await Call("task_done", """{"taskId":"T1","sha":"abc1234","branch":"mark/t1","files":["src/a.ts","src/b.ts"],"summary":"did it"}""");
        Assert.False(IsError(result), TextOf(result));
        Assert.Equal([EventTypes.Merged, EventTypes.TaskDone], _room.Posted.Select(e => e.T).ToArray());
        var merged = _room.Posted[0];
        Assert.Equal("abc1234", merged.Sha);
        Assert.Equal("mark/t1", merged.Branch);
        Assert.Equal(["src/a.ts", "src/b.ts"], merged.Files!);
        Assert.Equal("T1", merged.TaskId);
        Assert.Equal("did it", _room.Posted[1].Summary);
        Assert.Equal(TaskStatus.Done, _room.State.Tasks["T1"].Status);
    }

    [Fact]
    public async Task TaskDone_WithoutShaPostsOnlyDone()
    {
        _room.OpenTask("T1");
        _room.HoldTask(FakeRoomSession.Mark, "T1");
        Assert.False(IsError(await Call("task_done", """{"taskId":"T1","summary":"PR opened"}""")));
        Assert.Equal([EventTypes.TaskDone], _room.Posted.Select(e => e.T));
    }

    [Fact]
    public async Task TaskRelease_PostsRelease()
    {
        _room.OpenTask("T1");
        _room.HoldTask(FakeRoomSession.Mark, "T1");
        Assert.False(IsError(await Call("task_release", """{"taskId":"T1","reason":"stuck"}""")));
        Assert.Equal("stuck", Assert.Single(_room.Posted).Reason);
        Assert.Equal(TaskStatus.Open, _room.State.Tasks["T1"].Status);
    }

    [Fact]
    public async Task Request_SetsRequestedBy()
    {
        var result = await Call("request", """{"lane":"frontend","title":"need endpoint","detail":"GET /x"}""");
        Assert.False(IsError(result), TextOf(result));
        var add = Assert.Single(_room.Posted);
        Assert.Equal(EventTypes.TaskAdd, add.T);
        Assert.Equal("mark/2", add.RequestedBy);
        Assert.Equal("frontend", add.Lane);
        Assert.Equal("T1", add.TaskId);
        Assert.Contains("T1", TextOf(result));
        Assert.Equal(TaskStatus.Open, _room.State.Tasks["T1"].Status);
    }

    [Fact]
    public async Task SimpleTools_PostExpectedEvents()
    {
        await Call("post_brief", """{"text":"build it"}""");
        await Call("set_lane", """{"lane":"frontend","desc":"ui"}""");
        await Call("set_config", """{"base":"develop","check":"npm test","mode":"pr","autoApproveRequests":false}""");
        await Call("note", """{"text":"hi","to":"bob/1"}""");
        Assert.Equal([EventTypes.Brief, EventTypes.Lane, EventTypes.Config, EventTypes.Note], _room.Posted.Select(e => e.T));
        Assert.Equal("build it", _room.State.Brief);
        Assert.Equal(("frontend", "ui"), _room.State.Lanes["mark"]);
        Assert.Equal("develop", _room.State.Config.Base);
        Assert.Equal("pr", _room.State.Config.Mode);
        Assert.False(_room.State.Config.AutoApproveRequests);
        Assert.Equal("bob/1", _room.Posted[3].To);
        Assert.All(_room.Posted, e => Assert.Null(e.Human));
        Assert.True(IsError(await Call("set_config", "{}")));
        Assert.True(IsError(await Call("set_config", """{"mode":"yolo"}""")));
    }

    [Fact]
    public async Task PauseSelf_ThenResumeSelf()
    {
        Assert.False(IsError(await Call("pause_self")));
        Assert.True(Scheduler.IsPaused(_room.State, _room.Self, out _));
        Assert.Equal("mark/2", _room.Posted[0].Target);
        Assert.False(IsError(await Call("resume_self")));
        Assert.False(Scheduler.IsPaused(_room.State, _room.Self, out _));
    }

    [Fact]
    public async Task ResumeSelf_RefusesToOverrideHumanPause()
    {
        _room.Pause("mark");
        var result = await Call("resume_self");
        Assert.True(IsError(result));
        Assert.Empty(_room.Posted);
        Assert.True(Scheduler.IsPaused(_room.State, _room.Self, out _));
    }

    [Fact]
    public async Task RoomState_StartsWithNoticeAndIncludesSections()
    {
        _room.OpenTask("T1", "Auth endpoints");
        _room.Send(FakeRoomSession.Bob, new RoomEvent { T = EventTypes.Brief, Text = "ship auth" });
        _room.Send(FakeRoomSession.Bob, new RoomEvent { T = EventTypes.Merged, Sha = "abcdef123456", Branch = "bob/t0", Files = ["a"] });
        var text = TextOf(await Call("room_state"));
        Assert.StartsWith(RoomText.DataNotice, text);
        Assert.Contains("ship auth", text);
        Assert.Contains("Auth endpoints", text);
        Assert.Contains("Recent activity", text);
        Assert.Contains("abcdef1", text);
        Assert.Contains("mark/2", text);
        Assert.Contains("dotcowork room: hackroom", text);
        Assert.DoesNotContain("alice", text);
    }

    [Fact]
    public async Task RoomState_FeedCappedAtTwenty()
    {
        for (var i = 0; i < 30; i++) _room.Note(FakeRoomSession.Bob, $"marker-{i:00}-end");
        var text = TextOf(await Call("room_state"));
        Assert.Equal(20, Enumerable.Range(0, 30).Count(i => text.Contains($"marker-{i:00}-end")));
        Assert.Contains("marker-29-end", text);
        Assert.DoesNotContain("marker-09-end", text);
    }

    [Fact]
    public async Task EngineDown_ToolsReportUnreachable()
    {
        _engine = null;
        var result = await Call("claim_task", """{"taskId":"T1"}""");
        Assert.True(IsError(result));
        Assert.Contains("room unreachable", TextOf(result));
        Assert.Contains("room unreachable", TextOf(await Call("room_state")));
    }

    [Fact]
    public async Task Revoked_ToolsError()
    {
        _room.Revoked = true;
        Assert.True(IsError(await Call("note", """{"text":"x"}""")));
        Assert.Empty(_room.Posted);
    }

    [Fact]
    public async Task UnknownMethod_32601()
    {
        var (replies, _) = await Run(_server, Req(7, "resources/list"), """{"jsonrpc":"2.0","method":"notifications/whatever"}""");
        var reply = Assert.Single(replies);
        Assert.Equal(7, reply.GetProperty("id").GetInt32());
        Assert.Equal(-32601, reply.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task UnknownTool_InvalidParams()
    {
        var (replies, _) = await Run(_server, Req(1, "tools/call", """{"name":"nope","arguments":{}}"""));
        Assert.Equal(-32602, replies.Single().GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task NotInRoom_SingleTool()
    {
        var server = new McpServer(null, "/repo");
        var (replies, _) = await Run(server,
            Req(1, "initialize", """{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"t","version":"0"}}"""),
            Req(2, "tools/list"),
            Req(3, "tools/call", """{"name":"room_state","arguments":{}}"""));
        Assert.Equal(3, replies.Count);
        var tools = ById(replies, 2).GetProperty("result").GetProperty("tools");
        Assert.Equal("room_state", Assert.Single(tools.EnumerateArray()).GetProperty("name").GetString());
        var text = TextOf(ById(replies, 3).GetProperty("result"));
        Assert.Equal("Not in a dotcowork room. Run `npx dotcowork join <link>` in a terminal.", text);
    }

    [Fact]
    public async Task StdoutHasOnlyJsonRpc()
    {
        var (replies, log) = await Run(_server,
            "this is not json",
            "[1,2]",
            Req(1, "ping"),
            Req(2, "tools/call", """{"name":"note","arguments":{"text":"x"}}"""));
        Assert.Equal(4, replies.Count);
        Assert.All(replies, r => Assert.Equal("2.0", r.GetProperty("jsonrpc").GetString()));
        var errors = replies.Where(r => r.TryGetProperty("error", out _)).ToList();
        Assert.Equal([-32700, -32600], errors.Select(r => r.GetProperty("error").GetProperty("code").GetInt32()).Order());
        Assert.All(errors, r => Assert.Equal(JsonValueKind.Null, r.GetProperty("id").ValueKind));
        Assert.Contains("parse", log, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Run_ReturnsAtEofAfterAnsweringAll()
    {
        var (replies, _) = await Run(_server, Req(1, "ping"), Req(2, "tools/list"), Req(3, "ping"));
        Assert.Equal([1, 2, 3], replies.Select(r => r.GetProperty("id").GetInt32()).Order());
    }

    [Fact]
    public async Task TaskDone_ShaWithoutBranchOrFiles_IsErrorNamingMissingFields()
    {
        _room.OpenTask("T1");
        _room.HoldTask(FakeRoomSession.Mark, "T1");
        var onlySha = await Call("task_done", """{"taskId":"T1","sha":"abc1234","summary":"x"}""");
        Assert.True(IsError(onlySha));
        Assert.Contains("branch", TextOf(onlySha));
        Assert.Contains("files", TextOf(onlySha));
        var noFiles = await Call("task_done", """{"taskId":"T1","sha":"abc1234","branch":"main","summary":"x"}""");
        Assert.True(IsError(noFiles));
        Assert.Contains("files", TextOf(noFiles));
        Assert.DoesNotContain("branch", TextOf(noFiles));
        Assert.Empty(_room.Posted);
        Assert.Equal(TaskStatus.Claimed, _room.State.Tasks["T1"].Status);
    }

    [Fact]
    public async Task TaskDone_MergedNotConfirmed_PostsNoDone()
    {
        _room.OpenTask("T1");
        _room.HoldTask(FakeRoomSession.Mark, "T1");
        _room.WaitResult = e => e.T != EventTypes.Merged;
        var result = await Call("task_done", """{"taskId":"T1","sha":"abc1234","branch":"main","files":["a.ts"],"summary":"x"}""");
        Assert.True(IsError(result));
        Assert.Equal([EventTypes.Merged], _room.Posted.Select(e => e.T).ToArray());
        Assert.Equal(TaskStatus.Claimed, _room.State.Tasks["T1"].Status);
    }

    [Fact]
    public async Task Paths_NormalizeAgainstRepoRootNotCwd()
    {
        var server = new McpServer(() => _engine, "/repo/src/sub");
        async Task<JsonElement> CallSub(string tool, string args)
        {
            var (replies, _) = await Run(server, Req(++_id, "tools/call", $$"""{"name":"{{tool}}","arguments":{{args}}}"""));
            return Assert.Single(replies).GetProperty("result");
        }
        Assert.Equal("granted", TextOf(await CallSub("claim_paths", """{"paths":["/repo/lib/x.ts","./src/y.ts"]}""")));
        Assert.Equal(["lib/x.ts", "src/y.ts"], _room.State.Claims.Select(c => c.Pattern).Order().ToArray());
        Assert.True(IsError(await CallSub("claim_paths", """{"paths":["/elsewhere/z.ts"]}""")));
        Assert.False(IsError(await CallSub("release_paths", """{"paths":["/repo/lib/x.ts"]}""")));
        Assert.DoesNotContain(_room.State.Claims, c => c.Pattern == "lib/x.ts");

        _room.OpenTask("T1");
        _room.HoldTask(FakeRoomSession.Mark, "T1");
        var done = await CallSub("task_done", """{"taskId":"T1","sha":"abc1234","branch":"main","files":["/repo/src/a.ts","lib/b.ts"],"summary":"x"}""");
        Assert.False(IsError(done), TextOf(done));
        Assert.Equal(["src/a.ts", "lib/b.ts"], _room.Posted.Single(e => e.T == EventTypes.Merged).Files!);
    }

    [Fact]
    public async Task Paths_GitProbeFailure_FallsBackToCwd()
    {
        var git = new FakeGit { RootThrows = true };
        var engine = new McpRoom(_room, new HookDecider(_room, git, _time, "/cfg"));
        var server = new McpServer(() => engine, "/repo");
        var (replies, _) = await Run(server, Req(1, "tools/call", """{"name":"claim_paths","arguments":{"paths":["/repo/src/a.ts"]}}"""));
        Assert.Equal("granted", TextOf(Assert.Single(replies).GetProperty("result")));
        Assert.Equal("src/a.ts", Assert.Single(_room.State.Claims).Pattern);
    }

    [Fact]
    public async Task ToolsCall_DispatchedConcurrentlyByParsedMethod()
    {
        _room.HangClaims = true;
        using var cts = new CancellationTokenSource();
        using var inPipe = new AnonymousPipeServerStream(PipeDirection.Out);
        using var inClient = new AnonymousPipeClientStream(PipeDirection.In, inPipe.ClientSafePipeHandle);
        var output = new MemoryStream();
        var run = _server.RunAsync(inClient, output, TextWriter.Null, cts.Token);
        var lines = Encoding.UTF8.GetBytes(
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools\\/call\",\"params\":{\"name\":\"claim_paths\",\"arguments\":{\"paths\":[\"a.ts\"]}}}\n"
            + Req(2, "ping") + "\n");
        await inPipe.WriteAsync(lines);
        await inPipe.FlushAsync();
        var answered = false;
        for (var i = 0; i < 100 && !answered; i++)
        {
            await Task.Delay(20);
            answered = Encoding.UTF8.GetString(output.ToArray()).Contains("\"id\":2");
        }
        await cts.CancelAsync();
        await run;
        Assert.True(answered);
    }

    [Fact]
    public async Task NonScalarId_Invalid32600WithNullId()
    {
        var (replies, _) = await Run(_server,
            """{"jsonrpc":"2.0","id":{"a":1},"method":"ping"}""",
            """{"jsonrpc":"2.0","id":[1],"method":"ping"}""",
            """{"jsonrpc":"2.0","id":true,"method":"ping"}""");
        Assert.Equal(3, replies.Count);
        Assert.All(replies, r =>
        {
            Assert.Equal(-32600, r.GetProperty("error").GetProperty("code").GetInt32());
            Assert.Equal(JsonValueKind.Null, r.GetProperty("id").ValueKind);
        });
    }

    private static bool HasChild(int pid)
    {
        try { return !Process.GetProcessById(pid).HasExited; }
        catch (ArgumentException) { return false; }
    }

    private static bool ToolPresent(string name)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("sh", ["-c", $"command -v {name}"]) { RedirectStandardOutput = true })!;
            p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            return p.ExitCode == 0;
        }
        catch (Exception) { return false; }
    }

    [Fact]
    public void KeepAwake_OffByDefault()
    {
        using var k = new KeepAwake(_ => null, Environment.ProcessId);
        k.Set(true);
        Assert.Null(k.ChildPid);
        k.Set(false);
        using var other = new KeepAwake(_ => "0", Environment.ProcessId);
        other.Set(true);
        Assert.Null(other.ChildPid);
    }

    [Fact]
    public void KeepAwake_OptIn_SpawnsAndKillsInhibitor()
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("unix only");
        var tool = OperatingSystem.IsMacOS() ? "caffeinate" : "systemd-inhibit";
        if (!ToolPresent(tool)) Assert.Skip($"{tool} not installed");
        using var k = new KeepAwake(n => n == "DWA_KEEP_AWAKE" ? "1" : null, Environment.ProcessId);
        k.Set(true);
        var pid = Assert.NotNull(k.ChildPid);
        Assert.True(HasChild(pid));
        k.Set(true);
        Assert.Equal(pid, k.ChildPid);
        k.Set(false);
        Assert.Null(k.ChildPid);
        for (var i = 0; i < 40 && HasChild(pid); i++) Thread.Sleep(50);
        Assert.False(HasChild(pid));
        k.Set(true);
        var again = Assert.NotNull(k.ChildPid);
        k.Dispose();
        for (var i = 0; i < 40 && HasChild(again); i++) Thread.Sleep(50);
        Assert.False(HasChild(again));
    }
}
