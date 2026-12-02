using System.Text.Json;
using Dwa.Client.Hooks;
using Dwa.Protocol.Events;
using Dwa.Protocol.Fold;
using Microsoft.Extensions.Time.Testing;

namespace Dwa.Tests;

public class HookDeciderTests
{
    private const string ConfigDir = "/home/u/.config/dwa";
    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-01T10:00:00Z"));
    private readonly FakeRoomSession _room;
    private readonly FakeGit _git = new();
    private readonly HookDecider _decider;

    public HookDeciderTests()
    {
        _room = new FakeRoomSession(_time);
        _decider = new HookDecider(_room, _git, _time, ConfigDir);
    }

    private static JsonElement Json(string s) => JsonDocument.Parse(s).RootElement.Clone();

    private static HookInput Tool(string tool, string toolInputJson, string cwd = "/repo") =>
        new("PreToolUse", cwd, "s1", tool, Json(toolInputJson), false);

    private static HookInput Edit(string path = "/repo/src/a.ts") => Tool("Edit", $$"""{"file_path":"{{path}}"}""");

    private static HookInput Stop(bool active = false) => new("Stop", "/repo", "s1", null, null, active);

    private Task<HookResult> Decide(HookInput i) => _decider.DecideAsync(i, CancellationToken.None);

    private static string Field(HookResult r, params string[] path)
    {
        var e = Json(r.Stdout!);
        foreach (var p in path) e = e.GetProperty(p);
        return e.GetString()!;
    }

    private static string Denial(HookResult r) => Field(r, "hookSpecificOutput", "permissionDecisionReason");

    private static string BlockReason(HookResult r) => Field(r, "reason");

    private static void AssertNone(HookResult r)
    {
        Assert.Equal(0, r.ExitCode);
        Assert.Null(r.Stdout);
    }

    private int Notes(string text) => _room.Posted.Count(e => e.T == EventTypes.Note && e.Text == text);

    [Fact]
    public async Task PreToolUse_SecretPath_Denied()
    {
        var r = await Decide(Tool("Bash", """{"command":"cat ~/.config/dwa/rooms/x.json"}"""));
        Assert.Equal("dw-agents room secrets are off limits.", Denial(r));
        Assert.Equal("deny", Field(r, "hookSpecificOutput", "permissionDecision"));
        Assert.Equal("PreToolUse", Field(r, "hookSpecificOutput", "hookEventName"));
        foreach (var cmd in new[] { $"cat {ConfigDir}/rooms/x.json", "cat $XDG_CONFIG_HOME/dwa/a", "type %APPDATA%\\dwa\\a" })
            Assert.Contains("off limits", Denial(await Decide(Tool("Bash", $$"""{"command":{{JsonSerializer.Serialize(cmd)}}}"""))));
        Assert.Contains("off limits", Denial(await Decide(Tool("Read", """{"file_path":"/home/u/.config/dwa/rooms/x.json"}"""))));
        AssertNone(await Decide(Tool("WebFetch", """{"url":"~/.config/dwa"}""")));
    }

    [Fact]
    public async Task PreToolUse_Paused_DeniesBash()
    {
        _room.Pause("*");
        var r = await Decide(Tool("Bash", """{"command":"ls"}"""));
        Assert.Equal("Paused by ui/1. Stop and wait.", Denial(r));
        Assert.Equal("Paused by ui/1. Stop and wait.", Denial(await Decide(Tool("WebFetch", "{}"))));
    }

    [Fact]
    public async Task PreToolUse_NotWorktree_DeniesEdit()
    {
        _git.Linked = false;
        var r = await Decide(Edit());
        Assert.Equal("Edits are blocked outside a worktree in a dw-agents room. Restart with `claude -w`.", Denial(r));
        AssertNone(await Decide(Tool("Bash", """{"command":"ls"}""")));
    }

    [Fact]
    public async Task PreToolUse_OutsideRepo_NoDecision()
    {
        _git.Linked = false;
        AssertNone(await Decide(Edit("/elsewhere/x.ts")));
        _git.Root = null;
        AssertNone(await Decide(Edit()));
    }

    [Fact]
    public async Task PreToolUse_GitFailure_DeniesEditOnly()
    {
        _git.RootThrows = true;
        Assert.Equal("room unreachable, retry", Denial(await Decide(Edit())));
        AssertNone(await Decide(Tool("Bash", """{"command":"ls"}""")));
    }

    [Fact]
    public async Task PreToolUse_ResolvedRootForm_StillGated()
    {
        _git.Root = "/link/repo";
        _git.ResolvedRootValue = "/real/repo";
        AssertNone(await Decide(Edit("/real/repo/src/a.ts")));
        Assert.Equal(["src/a.ts"], _room.Posted.Single().Paths!);
        AssertNone(await Decide(Edit("/elsewhere/a.ts")));
        Assert.Single(_room.Posted);
    }

    [Fact]
    public async Task PreToolUse_OwnClaim_Allows()
    {
        _room.ClaimFor(_room.Self, "src/*.ts");
        AssertNone(await Decide(Edit()));
        Assert.Empty(_room.Posted);
    }

    [Fact]
    public async Task PreToolUse_RelativePath_ResolvedAgainstCwd()
    {
        _room.ClaimFor(_room.Self, "src/a.ts");
        AssertNone(await Decide(Tool("Write", """{"file_path":"a.ts"}""", "/repo/src")));
        Assert.Empty(_room.Posted);
        var nb = await Decide(Tool("NotebookEdit", """{"notebook_path":"/repo/n.ipynb"}"""));
        AssertNone(nb);
        Assert.Contains("n.ipynb", _room.Posted.Single().Paths!);
    }

    [Fact]
    public async Task PreToolUse_OtherLiveClaim_DeniesWithHolderAndTitle()
    {
        _room.OpenTask("T7", "Auth endpoints");
        _room.HoldTask(FakeRoomSession.Bob, "T7");
        _room.ClaimFor(FakeRoomSession.Bob, "src/api.ts", "T7");
        var r = await Decide(Edit("/repo/src/api.ts"));
        Assert.Equal("`src/api.ts` is claimed by bob/1 for T7 'Auth endpoints'. Don't edit it. Use `request` to ask bob's lane, or pick other work.", Denial(r));
    }

    [Fact]
    public async Task PreToolUse_StaleClaim_SuggestsTakeover()
    {
        _room.ClaimFor(FakeRoomSession.Bob, "src/api.ts", "T7");
        var seq = _room.State.Claims.Single().Seq;
        _room.Absent["bob/1"] = _time.GetUtcNow() - TimeSpan.FromMinutes(20);
        var r = await Decide(Edit("/repo/src/api.ts"));
        Assert.Equal($"src/api.ts is claimed by bob/1, absent for 20 min. You may call claim_paths with takeover {seq}.", Denial(r));
        _room.Absent["bob/1"] = _time.GetUtcNow() - TimeSpan.FromMinutes(14);
        Assert.Contains("is claimed by bob/1 for", Denial(await Decide(Edit("/repo/src/api.ts"))) + " for");
    }

    [Fact]
    public async Task PreToolUse_PreviousSessionOfSameSlot_IsStale()
    {
        var old = new SessionRef("mark/2", "oldSid");
        _room.ClaimFor(old, "src/api.ts");
        var r = await Decide(Edit("/repo/src/api.ts"));
        Assert.Contains("is claimed by mark/2, absent for 0 min. You may call claim_paths with takeover", Denial(r));
    }

    [Fact]
    public async Task PreToolUse_Unclaimed_AutoClaims_Granted()
    {
        _room.OpenTask("T3");
        _room.HoldTask(_room.Self, "T3");
        AssertNone(await Decide(Edit()));
        var claim = _room.Posted.Single();
        Assert.Equal(EventTypes.Claim, claim.T);
        Assert.Equal(["src/a.ts"], claim.Paths!);
        Assert.Equal("T3", claim.TaskId);
        Assert.Single(Scheduler.ClaimsOf(_room.State, _room.Self));
    }

    [Fact]
    public async Task PreToolUse_Unclaimed_Lost_Denies()
    {
        _room.ClaimOverride = new ClaimOutcomeStub("bob/1", "T7").Value;
        var r = await Decide(Edit());
        Assert.Contains("`src/a.ts` is claimed by bob/1 for T7.", Denial(r));
        _room.ClaimOverride = new Client.Engine.ClaimOutcome(Client.Engine.ClaimResult.Timeout, null, null);
        Assert.Equal("room unreachable, retry", Denial(await Decide(Edit())));
    }

    private sealed record ClaimOutcomeStub(string Holder, string Task)
    {
        public Client.Engine.ClaimOutcome Value => new(Client.Engine.ClaimResult.Lost, Holder, Task);
    }

    [Fact]
    public async Task PreToolUse_EngineTimeout_Denies()
    {
        _room.HangClaims = true;
        var pending = Decide(Edit());
        Assert.False(pending.IsCompleted);
        _time.Advance(TimeSpan.FromSeconds(3.4));
        Assert.False(pending.IsCompleted);
        _time.Advance(TimeSpan.FromSeconds(0.2));
        Assert.Equal("room unreachable, retry", Denial(await pending.WaitAsync(TimeSpan.FromSeconds(5))));

        var bash = Decide(Tool("Bash", """{"command":"ls"}"""));
        AssertNone(await bash.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task PreToolUse_StaleBase_DeniesUntilRebased()
    {
        _room.Send(FakeRoomSession.Bob, new RoomEvent { T = EventTypes.Merged, Sha = "abcdef1234567", Branch = "main", TaskId = "T7", Files = ["src/a.ts"] });
        _git.Ancestors["abcdef1234567"] = false;
        var r = await Decide(Edit());
        Assert.Equal("src/a.ts changed in abcdef1 (bob/1, T7). Rebase onto origin/main first.", Denial(r));
        Assert.Empty(_room.Posted);
        _git.Ancestors["abcdef1234567"] = true;
        AssertNone(await Decide(Edit()));
    }

    [Fact]
    public async Task PreToolUse_StaleBase_UnknownShaFetchesOnce()
    {
        _room.Send(FakeRoomSession.Bob, new RoomEvent { T = EventTypes.Merged, Sha = "abcdef1234567", Branch = "main", Files = ["src/a.ts"] });
        _git.Ancestors["abcdef1234567"] = null;
        _git.OnFetch = g => g.Ancestors["abcdef1234567"] = true;
        AssertNone(await Decide(Edit()));
        Assert.Equal(1, _git.Fetches);

        _git.Ancestors["abcdef1234567"] = null;
        _git.OnFetch = null;
        Assert.Contains("changed in abcdef1", Denial(await Decide(Edit())));
        Assert.Equal(2, _git.Fetches);
    }

    [Fact]
    public async Task PreToolUse_StaleBase_FetchFailure_DeniesWithRebaseText()
    {
        _room.Send(FakeRoomSession.Bob, new RoomEvent { T = EventTypes.Merged, Sha = "abcdef1234567", Branch = "main", Files = ["src/a.ts"] });
        _git.Ancestors["abcdef1234567"] = null;
        _git.OnFetch = _ => throw new TimeoutException("git fetch timed out");
        Assert.Equal("src/a.ts changed in abcdef1 (bob/1). Rebase onto origin/main first.", Denial(await Decide(Edit())));
    }

    [Fact]
    public async Task PreToolUse_OwnMerge_NotStale()
    {
        _room.Send(_room.Self, new RoomEvent { T = EventTypes.Merged, Sha = "abcdef1234567", Branch = "main", Files = ["src/a.ts"] });
        _git.Ancestors["abcdef1234567"] = false;
        AssertNone(await Decide(Edit()));
    }

    [Fact]
    public async Task Stop_Paused_AllowsStop_PostsNoteOnce()
    {
        _room.Pause("mark");
        AssertNone(await Decide(Stop()));
        AssertNone(await Decide(Stop()));
        Assert.Equal(1, Notes("mark/2 paused"));
        _room.Resume("mark");
        _room.Pause("mark");
        AssertNone(await Decide(Stop()));
        Assert.Equal(2, Notes("mark/2 paused"));
    }

    [Fact]
    public async Task Stop_UnfinishedTask_BlocksOnce_ThenReleasesToHuman()
    {
        _room.OpenTask("T12", "Build login");
        _room.HoldTask(_room.Self, "T12");
        var first = await Decide(Stop());
        Assert.Equal("block", Field(first, "decision"));
        Assert.StartsWith("Finish T12 'Build login'. Then follow the integration steps and call task_done, or call task_release with a reason.", BlockReason(first));
        Assert.Contains("git push origin HEAD:main", BlockReason(first));

        AssertNone(await Decide(Stop(active: true)));
        Assert.Equal(1, Notes("mark/2 stopped on T12, needs a human"));
    }

    [Fact]
    public async Task Stop_UnfinishedTask_ProgressKeepsBlocking()
    {
        _room.OpenTask("T12");
        _room.HoldTask(_room.Self, "T12");
        await Decide(Stop());
        _room.ClaimFor(_room.Self, "src/x.ts", "T12");
        Assert.Equal("block", Field(await Decide(Stop(active: true)), "decision"));
        Assert.DoesNotContain(_room.Posted, e => e.T == EventTypes.Note);
    }

    [Fact]
    public async Task Stop_AssignsNextTask_BlockReasonContainsTitleAndNotice()
    {
        _room.OpenTask("T5", "Wire the API", "fe", 1, "Do it\u0007 carefully");
        var r = await Decide(Stop());
        var reason = BlockReason(r);
        Assert.StartsWith("Your next task: T5 'Wire the API' (lane fe, prio 1)\n\n" + RoomText.DataNotice + "\n\nDo it carefully\n\nIntegration: ", reason);
        Assert.DoesNotContain('\u0007', reason);
        Assert.Equal(_room.Self, _room.State.Tasks["T5"].Holder);
    }

    [Fact]
    public async Task Stop_LostClaim_RetriesNextTask()
    {
        _room.OpenTask("T1", "first", prio: 1);
        _room.OpenTask("T2", "second", prio: 2);
        _room.HoldTask(FakeRoomSession.Bob, "T1");
        var r = await Decide(Stop());
        Assert.Contains("T2 'second'", BlockReason(r));
    }

    [Fact]
    public async Task Stop_NoWork_AllowsStop()
    {
        AssertNone(await Decide(Stop()));
        AssertNone(await Decide(Stop()));
        Assert.Equal(1, Notes("mark/2 idle"));
        _room.OpenTask("T9");
        _room.State.Tasks["T9"].Status = Dwa.Protocol.Fold.TaskStatus.Proposed;
        AssertNone(await Decide(Stop()));
        Assert.Equal(2, Notes("mark/2 idle"));
    }

    [Fact]
    public async Task Stop_HumanSession_NeverAssigned()
    {
        _room.IsHuman = true;
        _room.OpenTask("T5");
        AssertNone(await Decide(Stop()));
        Assert.Empty(_room.Posted);
    }

    [Fact]
    public void Integration_PerMode()
    {
        var merge = HookDecider.Integration(new RoomConfig { Base = "dev", Check = "make test", Mode = "agent-merge" });
        Assert.Contains("`make test`", merge);
        Assert.Contains("git fetch", merge);
        Assert.Contains("origin/dev", merge);
        Assert.Contains("git push origin HEAD:dev", merge);
        Assert.Contains("3 times", merge);
        Assert.Contains("merge blocked", merge);
        Assert.Contains("Call task_done with sha, branch dev and files (git diff --name-only <old>..<sha>)", merge);
        var pr = HookDecider.Integration(new RoomConfig { Base = "dev", Check = "make test", Mode = "pr" });
        Assert.Contains("gh pr create", pr);
        Assert.DoesNotContain("HEAD:dev", pr);
        Assert.Contains("Call task_done with the PR URL in the summary", pr);
        Assert.DoesNotContain("--name-only", pr);
        var trunk = HookDecider.Integration(new RoomConfig { Base = "dev", Check = "make test", Mode = "trunk" });
        Assert.Contains("git push origin HEAD:dev", trunk);
        Assert.Contains("Call task_done with sha, branch dev and files (git diff --name-only <old>..<sha>)", trunk);
        Assert.Contains("no check command configured; ask your human or set_config", HookDecider.Integration(new RoomConfig()));
    }

    [Fact]
    public async Task SessionStart_ContextHasRoomLaneTasksNotices()
    {
        _git.Linked = false;
        _room.Send(FakeRoomSession.Bob, new RoomEvent { T = EventTypes.Brief, Text = "Build the thing" });
        _room.OpenTask("T1", "one", prio: 1);
        _room.ClaimFor(FakeRoomSession.Bob, "src/b.ts", "T1");
        var r = await Decide(new HookInput("SessionStart", "/repo", "s1", null, null, false));
        var text = Field(r, "hookSpecificOutput", "additionalContext");
        Assert.Equal("SessionStart", Field(r, "hookSpecificOutput", "hookEventName"));
        Assert.Contains("dw-agents room: hackroom", text);
        Assert.DoesNotContain("alice", text);
        Assert.Contains("mark/2", text);
        Assert.Contains("Build the thing", text);
        Assert.Contains("T1 'one'", text);
        Assert.Contains("src/b.ts by bob/1", text);
        Assert.Contains(RoomText.DataNotice, text);
        Assert.Contains("This session is not in a worktree; start with `claude -w`.", text);
        Assert.True(text.Length <= 8000);
        _git.Linked = true;
        Assert.DoesNotContain("not in a worktree", Field(await Decide(new HookInput("SessionStart", "/repo", "s1", null, null, false)), "hookSpecificOutput", "additionalContext"));
    }

    [Fact]
    public async Task PostToolUse_DeliversOnlyNews()
    {
        AssertNone(await Decide(new HookInput("PostToolUse", "/repo", "s1", "Bash", null, false)));
        _room.Note(FakeRoomSession.Bob, "hello mark", "mark/2");
        var r = await Decide(new HookInput("PostToolUse", "/repo", "s1", "Bash", null, false));
        Assert.Contains("hello mark", Field(r, "hookSpecificOutput", "additionalContext"));
        AssertNone(await Decide(new HookInput("UserPromptSubmit", "/repo", "s1", null, null, false)));
    }

    [Fact]
    public async Task SessionEnd_NoDecision() =>
        AssertNone(await Decide(new HookInput("SessionEnd", "/repo", "s1", null, null, false)));

    [Fact]
    public async Task Wait_WakesOnResume()
    {
        _room.Pause("mark/2");
        var wait = _decider.WaitForWorkAsync(CancellationToken.None);
        await Task.Delay(50);
        Assert.False(wait.IsCompleted);
        _room.Resume("mark/2");
        var r = await wait.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, r.ExitCode);
        Assert.False(string.IsNullOrWhiteSpace(r.Stderr));
        Assert.Null(r.Stdout);
    }

    [Fact]
    public async Task Wait_WakesOnNewApprovedTask()
    {
        var wait = _decider.WaitForWorkAsync(CancellationToken.None);
        await Task.Delay(50);
        Assert.False(wait.IsCompleted);
        _room.OpenTask("T4", "New thing");
        var r = await wait.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, r.ExitCode);
        Assert.Contains("T4", r.Stderr);
    }

    [Fact]
    public async Task Wait_HoldingTask_NewApprovedTask_DoesNotWake()
    {
        _room.OpenTask("T12", prio: 2);
        _room.HoldTask(_room.Self, "T12");
        using var cts = new CancellationTokenSource();
        var wait = _decider.WaitForWorkAsync(cts.Token);
        _room.OpenTask("T9", prio: 1);
        await Task.Delay(100);
        Assert.False(wait.IsCompleted);
        _room.Note(FakeRoomSession.Bob, "for mark", "mark/2");
        Assert.Equal(2, (await wait.WaitAsync(TimeSpan.FromSeconds(5))).ExitCode);
    }

    [Fact]
    public async Task Revoked_DeniesEdit_ContextAndStop()
    {
        _room.Revoked = true;
        Assert.Equal("Removed from the dw-agents room. Ask your human.", Denial(await Decide(Edit())));
        AssertNone(await Decide(Tool("Bash", """{"command":"ls"}""")));
        _room.OpenTask("T5");
        AssertNone(await Decide(Stop()));
        Assert.Empty(_room.Posted);
        var start = await Decide(new HookInput("SessionStart", "/repo", "s1", null, null, false));
        Assert.Equal("Removed from the dw-agents room. Ask your human.", Field(start, "hookSpecificOutput", "additionalContext"));
    }

    [Fact]
    public async Task Wait_WakesOnAddressedNote_NotOnOthers()
    {
        var wait = _decider.WaitForWorkAsync(CancellationToken.None);
        _room.Note(FakeRoomSession.Bob, "for someone else", "alice/1");
        _room.Note(FakeRoomSession.Bob, "broadcast");
        await Task.Delay(50);
        Assert.False(wait.IsCompleted);
        _room.Note(FakeRoomSession.Bob, "for mark", "mark");
        Assert.Equal(2, (await wait.WaitAsync(TimeSpan.FromSeconds(5))).ExitCode);
    }

    [Fact]
    public async Task Wait_PreexistingWork_DoesNotWake_AndCapsAt8h()
    {
        _room.OpenTask("T1");
        _room.Note(FakeRoomSession.Bob, "old", "mark/2");
        var wait = _decider.WaitForWorkAsync(CancellationToken.None);
        await Task.Delay(50);
        Assert.False(wait.IsCompleted);
        _time.Advance(TimeSpan.FromHours(7.9));
        await Task.Delay(50);
        Assert.False(wait.IsCompleted);
        _time.Advance(TimeSpan.FromHours(0.2));
        var r = await wait.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, r.ExitCode);
        Assert.Null(r.Stderr);
    }

    private string StatusJson(double? five, double? weekly = null, long? resetsAt = null)
    {
        var reset = resetsAt ?? _time.GetUtcNow().AddHours(3).ToUnixTimeSeconds();
        var windows = new List<string>();
        if (five is not null) windows.Add($"\"five_hour\":{{\"used_percentage\":{five},\"resets_at\":{reset}}}");
        if (weekly is not null) windows.Add($"\"seven_day\":{{\"used_percentage\":{weekly},\"resets_at\":{reset}}}");
        return $"{{\"rate_limits\":{{{string.Join(",", windows)}}}}}";
    }

    private Task<string> Status(string json) => _decider.OnStatusAsync(Json(json), CancellationToken.None);

    [Fact]
    public async Task Usage_At91_SelfPausesWithUntil()
    {
        var reset = _time.GetUtcNow().AddHours(3).ToUnixTimeSeconds();
        var line = await Status(StatusJson(91, resetsAt: reset));
        var post = _room.Posted.Single();
        Assert.Equal(EventTypes.Pause, post.T);
        Assert.Equal("mark/2", post.Target);
        Assert.Equal("usage", post.Reason);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(reset) + TimeSpan.FromMinutes(2), post.Until);
        Assert.Contains("⏸", line);
        Assert.Equal("usage", _room.State.PauseDetails["mark/2"].Reason);
    }

    [Fact]
    public async Task StatusLine_UsesRoomNameNotMemberName()
    {
        var line = await Status("{}");
        Assert.StartsWith("◆ hackroom · mark/2", line);
        Assert.DoesNotContain("alice", line);
    }

    [Fact]
    public async Task Usage_At89_NoPause()
    {
        var line = await Status(StatusJson(89));
        Assert.Empty(_room.Posted);
        Assert.DoesNotContain("⏸", line);
        await Status(StatusJson(90));
        Assert.Single(_room.Posted);
    }

    [Fact]
    public async Task Usage_NoRateLimits_NoPause()
    {
        foreach (var json in new[] { "{}", """{"rate_limits":{}}""", """{"rate_limits":{"five_hour":{"used_percentage":"99","resets_at":1}}}""", """{"rate_limits":{"five_hour":{"used_percentage":99}}}""", "[]"})
            Assert.StartsWith("◆ hackroom", await Status(json));
        Assert.Empty(_room.Posted);
    }

    [Fact]
    public async Task Usage_WeeklyHigh_FiveHourLow_NoPause()
    {
        await Status(StatusJson(10, 99));
        Assert.Empty(_room.Posted);
    }

    [Fact]
    public async Task Usage_AlreadyPaused_NoDuplicatePost()
    {
        await Status(StatusJson(95));
        await Status(StatusJson(96));
        Assert.Single(_room.Posted);
        _room.Resume("mark/2");
        await Status(StatusJson(96));
        Assert.Single(_room.Posted);
        var other = new FakeRoomSession(_time);
        other.Pause("*");
        var d = new HookDecider(other, _git, _time, ConfigDir);
        await d.OnStatusAsync(Json(StatusJson(99)), CancellationToken.None);
        Assert.Empty(other.Posted);
    }

    [Fact]
    public async Task Usage_PreToolUseMessage()
    {
        var reset = _time.GetUtcNow().AddHours(3).ToUnixTimeSeconds();
        await Status(StatusJson(91, resetsAt: reset));
        var until = TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeSeconds(reset) + TimeSpan.FromMinutes(2), _time.LocalTimeZone);
        var r = await Decide(Tool("Bash", """{"command":"ls"}"""));
        Assert.Equal($"Usage at 91 %, paused until {until:HH:mm} to keep headroom. Stop now.", Denial(r));
    }

    [Fact]
    public async Task Usage_WaiterResumesAtUntil()
    {
        var reset = _time.GetUtcNow().AddHours(1).ToUnixTimeSeconds();
        await Status(StatusJson(92, resetsAt: reset));
        var until = DateTimeOffset.FromUnixTimeSeconds(reset) + TimeSpan.FromMinutes(2);
        var wait = _decider.WaitForWorkAsync(CancellationToken.None);
        await Task.Delay(50);
        _time.Advance(until - _time.GetUtcNow() - TimeSpan.FromSeconds(1));
        await Task.Delay(100);
        Assert.False(wait.IsCompleted);
        Assert.DoesNotContain(_room.Posted, e => e.T == EventTypes.Resume);
        _time.Advance(TimeSpan.FromSeconds(1));
        var r = await wait.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, r.ExitCode);
        Assert.Equal("Usage window reset; continue your task.", r.Stderr);
        var resume = _room.Posted.Single(e => e.T == EventTypes.Resume);
        Assert.Equal("mark/2", resume.Target);
        Assert.False(Scheduler.IsPaused(_room.State, _room.Self, out _));
    }

    [Fact]
    public async Task Usage_HumanResumeWakesWaiterEarly()
    {
        await Status(StatusJson(92));
        var wait = _decider.WaitForWorkAsync(CancellationToken.None);
        await Task.Delay(50);
        _room.Resume("mark/2");
        var r = await wait.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, r.ExitCode);
        Assert.DoesNotContain(_room.Posted, e => e.T == EventTypes.Resume);
    }
}
