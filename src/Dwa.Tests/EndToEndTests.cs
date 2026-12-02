using System.Diagnostics;
using System.Text.Json;
using Dwa.Client.Engine;
using Dwa.Client.Git;
using Dwa.Client.Hooks;
using Dwa.Client.Local;
using Dwa.Client.Mcp;
using Dwa.Client.Net;
using Dwa.Protocol.Crypto;
using Dwa.Protocol.Events;
using Dwa.Protocol.Fold;
using Microsoft.Extensions.Time.Testing;
using TaskStatus = Dwa.Protocol.Fold.TaskStatus;

namespace Dwa.Tests;

public class EndToEndTests
{
    private sealed record Agent(RoomSession Session, HookDecider Decider, McpRoom Mcp, string Cwd);

    private sealed class World : IAsyncDisposable
    {
        public required JoinFactory Factory { get; init; }
        public required Uri Dotwire { get; init; }
        public required InviteLink Link { get; init; }
        public required string Password { get; init; }
        public required string Dir { get; init; }
        public required string Remote { get; init; }
        public List<RoomSession> Sessions { get; } = [];

        private string Scratch(string kind) => Directory.CreateDirectory(Path.Combine(Dir, $"{kind}-{Guid.NewGuid():N}")).FullName;

        public async Task<RoomSession> Session(string name, bool human, TimeProvider? time = null)
        {
            var secrets = await JoinFlow.JoinAsync(Link, Password, name, Factory.Server.CreateHandler(),
                Scratch("cfg"), CancellationToken.None);
            var s = await RoomSession.StartAsync(secrets, human, new RoomSessionOptions
            {
                Time = time ?? TimeProvider.System,
                JoinHandler = Factory.Server.CreateHandler(),
                DotwireBase = Dotwire,
                CacheDir = Scratch("cache"),
            }, CancellationToken.None);
            Sessions.Add(s);
            await s.CaughtUp.WaitAsync(TimeSpan.FromSeconds(10));
            return s;
        }

        public async Task<Agent> Agent(string name, TimeProvider? time = null)
        {
            var t = time ?? TimeProvider.System;
            var s = await Session(name, false, time);
            var cwd = Path.Combine(Dir, name);
            Git(Path.Combine(Dir, "main"), "worktree", "add", "-q", "-b", name, cwd, "origin/main");
            var decider = new HookDecider(s, new GitProbe(), t, Scratch("cfg"));
            return new Agent(s, decider, new McpRoom(s, decider), cwd);
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var s in Sessions) await s.DisposeAsync();
            Factory.Dispose();
            try { Directory.Delete(Dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static readonly CancellationToken None = CancellationToken.None;

    private static string Git(string cwd, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["GIT_CONFIG_GLOBAL"] = "/dev/null";
        psi.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        psi.Environment["GIT_AUTHOR_NAME"] = psi.Environment["GIT_COMMITTER_NAME"] = "e2e";
        psi.Environment["GIT_AUTHOR_EMAIL"] = psi.Environment["GIT_COMMITTER_EMAIL"] = "e2e@example.invalid";
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, $"git {string.Join(' ', args)}: {stderr.Result}");
        return stdout.Result.Trim();
    }

    private static async Task<World> NewWorld()
    {
        var url = Environment.GetEnvironmentVariable("DWA_DEV_DOTWIRE");
        if (string.IsNullOrEmpty(url)) Assert.Skip("DWA_DEV_DOTWIRE not set");
        var pem = File.ReadAllText(Environment.GetEnvironmentVariable("DWA_DEV_KEY") ?? throw new InvalidOperationException("DWA_DEV_KEY not set"));
        var f = new JoinFactory(dotwireUrl: url, pem: pem);
        var roomId = Guid.NewGuid();
        var secret = RoomCrypto.NewSecret();
        const string password = "correct horse battery";
        var join = new JoinClient(new HttpClient(f.Server.CreateHandler()) { BaseAddress = f.Server.BaseAddress });
        await join.CreateRoomAsync(f.OperatorKey, roomId, "e2e-room", RoomCrypto.Verifier(RoomCrypto.LinkAuth(secret)),
            RoomCrypto.Verifier(RoomCrypto.PasswordAuth(password, roomId)), None);

        var dir = Directory.CreateTempSubdirectory("dwa-e2e-").FullName;
        var remote = Path.Combine(dir, "remote.git");
        var main = Path.Combine(dir, "main");
        Directory.CreateDirectory(remote);
        Directory.CreateDirectory(Path.Combine(main, "src"));
        Git(remote, "init", "-q", "--bare", "-b", "main");
        Git(main, "init", "-q", "-b", "main");
        File.WriteAllText(Path.Combine(main, "src", "shared.ts"), "export const v = 1;\n");
        Git(main, "add", ".");
        Git(main, "commit", "-q", "-m", "init");
        Git(main, "remote", "add", "origin", remote);
        Git(main, "push", "-q", "-u", "origin", "main");
        Git(main, "fetch", "-q");
        return new World
        {
            Factory = f, Dotwire = new Uri(url), Link = new InviteLink(f.Server.BaseAddress, roomId, secret),
            Password = password, Dir = dir, Remote = remote,
        };
    }

    private static async Task Eventually(Func<bool> condition, string what, int seconds = 5)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(seconds);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail($"timed out: {what}");
            await Task.Delay(25);
        }
    }

    private static T Locked<T>(IRoomSession s, Func<RoomState, T> read)
    {
        lock (s.SyncRoot) return read(s.State);
    }

    private static Task AllSee(IEnumerable<IRoomSession> sessions, Func<RoomState, bool> condition, string what) =>
        Task.WhenAll(sessions.Select(s => Eventually(() => Locked(s, condition), $"{what} ({s.Name})")));

    private static async Task<string> Tool(Agent a, string name, string args = "{}")
    {
        using var doc = JsonDocument.Parse(args);
        return await McpTools.CallAsync(name, doc.RootElement, a.Mcp, a.Cwd, (_, _, _) => Task.FromResult(new ElicitResult(ElicitAction.Unsupported, default)), None);
    }

    private static async Task Human(RoomSession human, RoomEvent e) =>
        Assert.True(await human.PostAndWaitAsync(e with { Human = true }, TimeSpan.FromSeconds(5), None));

    private static Task<HookResult> Stop(Agent a, bool active = false) =>
        a.Decider.DecideAsync(new HookInput("Stop", a.Cwd, null, null, null, active), None);

    private static Task<HookResult> Edit(Agent a, string relative) =>
        a.Decider.DecideAsync(new HookInput("PreToolUse", a.Cwd, null, "Edit",
            JsonSerializer.SerializeToElement(new { file_path = Path.Combine(a.Cwd, relative), old_string = "a", new_string = "b" }), false), None);

    private static Task<HookResult> Bash(Agent a) =>
        a.Decider.DecideAsync(new HookInput("PreToolUse", a.Cwd, null, "Bash",
            JsonSerializer.SerializeToElement(new { command = "ls" }), false), None);

    private static string? DenyReason(HookResult r) =>
        r.Stdout is null ? null
            : JsonDocument.Parse(r.Stdout).RootElement.TryGetProperty("hookSpecificOutput", out var o)
              && o.GetProperty("permissionDecision").GetString() == "deny"
                ? o.GetProperty("permissionDecisionReason").GetString()
                : null;

    private static string BlockReason(HookResult r)
    {
        Assert.NotNull(r.Stdout);
        var root = JsonDocument.Parse(r.Stdout).RootElement;
        Assert.Equal("block", root.GetProperty("decision").GetString());
        return root.GetProperty("reason").GetString()!;
    }

    private static async Task ProposeAndApprove(Agent proposer, RoomSession human, RoomSession[] all, params (string Id, string Lane)[] tasks)
    {
        var list = string.Join(',', tasks.Select(t => $$"""{"taskId":"{{t.Id}}","title":"do {{t.Id}}","detail":"detail {{t.Id}}","lane":"{{t.Lane}}","prio":2}"""));
        Assert.StartsWith("Proposed", await Tool(proposer, "propose_tasks", $$"""{"tasks":[{{list}}]}"""));
        await AllSee([human], st => tasks.All(t => st.Tasks.ContainsKey(t.Id)), "proposals reach human");
        await Human(human, new RoomEvent { T = EventTypes.TaskApprove, TaskIds = tasks.Select(t => t.Id).ToArray() });
        await AllSee(all, st => tasks.All(t => st.Tasks[t.Id].Status == TaskStatus.Open), "approved everywhere");
    }

    [Fact]
    public async Task Kickoff_ToTwoAgentsWorking()
    {
        await using var w = await NewWorld();
        var human = await w.Session("mark", true);
        var alice = await w.Agent("alice");
        var bob = await w.Agent("bob");
        RoomSession[] all = [human, alice.Session, bob.Session];

        Assert.Equal("Brief posted.", await Tool(alice, "post_brief", """{"text":"Build the todo app"}"""));
        Assert.Equal("Config updated.", await Tool(alice, "set_config", """{"check":"true"}"""));
        Assert.Equal("Lane set.", await Tool(alice, "set_lane", """{"lane":"api"}"""));
        Assert.Equal("Lane set.", await Tool(bob, "set_lane", """{"lane":"ui"}"""));
        await ProposeAndApprove(alice, human, all, ("T1", "api"), ("T2", "ui"), ("T3", "api"));
        await AllSee(all, st => st.Brief == "Build the todo app" && st.Config.Check == "true" && st.Lanes.Count == 2, "brief, config, lanes");

        var a = BlockReason(await Stop(alice));
        var b = BlockReason(await Stop(bob));
        Assert.StartsWith("Your next task: T1 ", a);
        Assert.StartsWith("Your next task: T2 ", b);
        Assert.Contains("`true`", a);
        await AllSee(all, st => st.Tasks["T1"].Holder == alice.Session.Self && st.Tasks["T2"].Holder == bob.Session.Self
            && st.Tasks["T3"].Status == TaskStatus.Open, "two agents working");
        Assert.Contains("Current task: T1", await Tool(alice, "room_state"));
        Assert.Contains("e2e-room", await Tool(bob, "room_state"));
    }

    [Fact]
    public async Task ConcurrentEditGate_OneWinner()
    {
        await using var w = await NewWorld();
        var alice = await w.Agent("alice");
        var bob = await w.Agent("bob");

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var racers = new[] { alice, bob }.Select(a => Task.Run(async () =>
        {
            await gate.Task;
            return await Edit(a, "src/shared.ts");
        })).ToArray();
        gate.SetResult();
        var results = await Task.WhenAll(racers);
        var reasons = results.Select(DenyReason).ToArray();
        Assert.Single(reasons, r => r is null);
        var winner = reasons[0] is null ? alice : bob;
        var loser = reasons[0] is null ? bob : alice;
        var denied = Assert.Single(reasons, r => r is not null)!;
        Assert.Contains($"`src/shared.ts` is claimed by {winner.Session.Self.Sender}", denied);
        await AllSee([alice.Session, bob.Session], st => st.Claims.Count == 1 && st.Claims[0].Holder == winner.Session.Self, "both agree on winner");
        Assert.Null(DenyReason(await Edit(winner, "src/shared.ts")));
        Assert.NotNull(DenyReason(await Edit(loser, "src/shared.ts")));
    }

    [Fact]
    public async Task MergeThenStaleBaseDenied()
    {
        await using var w = await NewWorld();
        var human = await w.Session("mark", true);
        var alice = await w.Agent("alice");
        var bob = await w.Agent("bob");
        RoomSession[] all = [human, alice.Session, bob.Session];
        await ProposeAndApprove(alice, human, all, ("T1", "api"));
        Assert.StartsWith("Your next task: T1 ", BlockReason(await Stop(alice)));

        Assert.Null(DenyReason(await Edit(alice, "src/shared.ts")));
        await AllSee(all, st => st.Claims.Any(c => c.Pattern == "src/shared.ts" && c.TaskId == "T1"), "claim with task");
        var old = Git(alice.Cwd, "rev-parse", "HEAD");
        File.WriteAllText(Path.Combine(alice.Cwd, "src", "shared.ts"), "export const v = 2;\n");
        Git(alice.Cwd, "commit", "-q", "-am", "v2");
        Git(alice.Cwd, "push", "-q", "origin", "HEAD:main");
        var sha = Git(alice.Cwd, "rev-parse", "HEAD");
        var files = Git(alice.Cwd, "diff", "--name-only", $"{old}..{sha}");
        Assert.Equal("src/shared.ts", files);
        Assert.Equal("T1 done.", await Tool(alice, "task_done",
            $$"""{"taskId":"T1","summary":"v2","sha":"{{sha}}","branch":"main","files":["{{Path.Combine(alice.Cwd, files)}}"]}"""));
        await AllSee(all, st => st.Claims.Count == 0 && st.Tasks["T1"].Status == TaskStatus.Done
            && st.Merges.Single().Sha == sha && st.Merges[0].Files.SequenceEqual(["src/shared.ts"]), "merge recorded, claims released");

        var denied = DenyReason(await Edit(bob, "src/shared.ts"));
        Assert.NotNull(denied);
        Assert.Contains($"src/shared.ts changed in {sha[..7]}", denied);
        Assert.Contains("Rebase onto origin/main first", denied);

        Git(bob.Cwd, "fetch", "-q");
        Git(bob.Cwd, "rebase", "-q", "origin/main");
        Assert.Null(DenyReason(await Edit(bob, "src/shared.ts")));
        await AllSee(all, st => st.Claims.Single().Holder == bob.Session.Self, "bob holds the file");
    }

    [Fact]
    public async Task PauseAll_DeniesEveryTool_ResumeWakes()
    {
        await using var w = await NewWorld();
        var human = await w.Session("mark", true);
        var bob = await w.Agent("bob");
        Assert.Null(DenyReason(await Bash(bob)));

        await Human(human, new RoomEvent { T = EventTypes.Pause, Target = "*" });
        await AllSee([bob.Session], st => st.Pauses.TryGetValue("*", out var p) && p.Paused, "bob sees pause");
        Assert.Equal($"Paused by {human.Self.Sender}. Stop and wait.", DenyReason(await Bash(bob)));
        Assert.NotNull(DenyReason(await Edit(bob, "src/shared.ts")));

        var waiter = bob.Decider.WaitForWorkAsync(None);
        await Task.Delay(300);
        Assert.False(waiter.IsCompleted);
        await Human(human, new RoomEvent { T = EventTypes.Resume, Target = "*" });
        var woke = await waiter.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, woke.ExitCode);
        Assert.Equal("Resumed; continue your task.", woke.Stderr);
        Assert.Null(DenyReason(await Bash(bob)));
    }

    [Fact]
    public async Task ReleasedTwice_BlockedNotReassigned()
    {
        await using var w = await NewWorld();
        var human = await w.Session("mark", true);
        var alice = await w.Agent("alice");
        var bob = await w.Agent("bob");
        RoomSession[] all = [human, alice.Session, bob.Session];
        await ProposeAndApprove(alice, human, all, ("T1", "api"));

        Assert.StartsWith("Your next task: T1 ", BlockReason(await Stop(alice)));
        Assert.Equal("T1 released.", await Tool(alice, "task_release", """{"taskId":"T1","reason":"stuck"}"""));
        await AllSee([bob.Session], st => st.Tasks["T1"].Status == TaskStatus.Open, "bob sees T1 open");
        Assert.Equal(HookResult.None, await Stop(alice));

        Assert.StartsWith("Your next task: T1 ", BlockReason(await Stop(bob)));
        Assert.Equal("T1 released and now blocked; a human must look at it.", await Tool(bob, "task_release", """{"taskId":"T1","reason":"stuck too"}"""));
        await AllSee(all, st => st.Tasks["T1"].Status == TaskStatus.Blocked && st.Tasks["T1"].Holder is null && st.Blocked.Count == 1, "blocked everywhere");

        Assert.Equal(HookResult.None, await Stop(alice));
        Assert.Equal(HookResult.None, await Stop(bob));
        await AllSee(all, st => st.Tasks["T1"].Status == TaskStatus.Blocked, "still blocked");
        Assert.Contains("Blocked (need a human):", await Tool(bob, "room_state"));
    }

    [Fact]
    public async Task CrossLaneRequest_AutoApproved_ThenDepthLimited()
    {
        await using var w = await NewWorld();
        var human = await w.Session("mark", true);
        var alice = await w.Agent("alice");
        var bob = await w.Agent("bob");
        RoomSession[] all = [human, alice.Session, bob.Session];
        await Tool(alice, "set_lane", """{"lane":"api"}""");
        await Tool(bob, "set_lane", """{"lane":"ui"}""");

        Assert.Equal("Request T1 posted and approved automatically.",
            await Tool(alice, "request", """{"lane":"ui","title":"button for export","detail":"needs a button"}"""));
        await AllSee(all, st => st.Tasks.TryGetValue("T1", out var t) && t.Status == TaskStatus.Open && t.RequestedBy == alice.Session.Self.Sender, "request open");

        Assert.StartsWith("Your next task: T1 ", BlockReason(await Stop(bob)));
        await AllSee(all, st => st.Tasks["T1"].Holder == bob.Session.Self, "bob works on request");
        Assert.Equal("Request T2 posted; a human must approve it.",
            await Tool(bob, "request", """{"lane":"api","title":"endpoint for button","detail":"needs data"}"""));
        await AllSee(all, st => st.Tasks.TryGetValue("T2", out var t) && t.Status == TaskStatus.Proposed && !t.AutoApproved, "nested request needs a human");
    }

    [Fact]
    public async Task UsageGuard_PausesThenResumesAfterReset()
    {
        await using var w = await NewWorld();
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var alice = await w.Agent("alice");
        var bob = await w.Agent("bob", time);
        var reset = time.GetUtcNow().AddHours(1).ToUnixTimeSeconds();

        var status = JsonSerializer.SerializeToElement(new { rate_limits = new { five_hour = new { used_percentage = 92, resets_at = reset } } });
        var line = await bob.Decider.OnStatusAsync(status, None);
        Assert.Contains("bob/1", line);
        var until = DateTimeOffset.FromUnixTimeSeconds(reset) + TimeSpan.FromMinutes(2);
        await AllSee([alice.Session, bob.Session], st => st.Pauses.TryGetValue("bob/1", out var p) && p.Paused
            && st.PauseDetails["bob/1"] == ("usage", until), "bob paused for usage");
        var denied = DenyReason(await Bash(bob));
        Assert.NotNull(denied);
        Assert.StartsWith("Usage at 92 %, paused until ", denied);
        Assert.Null(DenyReason(await Bash(alice)));

        var waiter = bob.Decider.WaitForWorkAsync(None);
        await Task.Delay(300);
        Assert.False(waiter.IsCompleted);
        time.Advance(TimeSpan.FromHours(1) + TimeSpan.FromMinutes(3));
        var woke = await waiter.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2, woke.ExitCode);
        Assert.Equal("Usage window reset; continue your task.", woke.Stderr);
        await AllSee([alice.Session, bob.Session], st => !st.Pauses["bob/1"].Paused, "bob resumed everywhere");
        Assert.Null(DenyReason(await Bash(bob)));
    }
}
