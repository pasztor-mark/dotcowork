using System.Diagnostics;
using System.Text.Json.Nodes;
using Dwa.Client.Cli;
using Dwa.Client.Engine;
using Dwa.Client.Local;
using Dwa.Client.Net;
using Dwa.Protocol;
using Dwa.Protocol.Crypto;
using Dwa.Protocol.Events;
using Dwa.Protocol.Fold;
using Microsoft.Extensions.Time.Testing;
using TaskStatus = Dwa.Protocol.Fold.TaskStatus;

namespace Dwa.Tests;

public class CliTests
{
    private const string Password = "correct horse battery";

    private sealed class Scratch : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("dwa-cli-").FullName;
        public string Config => Path.Combine(Root, "config");
        public string Cwd => Path.Combine(Root, "repo");
        public string Settings => Path.Combine(Root, "home", ".claude", "settings.json");
        public string Cache => Path.Combine(Root, "cache");
        public StringWriter Out { get; } = new();
        public StringWriter Err { get; } = new();
        public Queue<string> Hidden { get; } = new();
        public Queue<string> Lines { get; } = new();
        public List<string[]> ClaudeCalls { get; } = [];
        public string ClaudeList { get; set; } = "";
        public int ClaudeInstallCode { get; set; }
        public List<string> Prompts { get; } = [];
        public List<string> Copied { get; } = [];
        public bool ClipboardWorks { get; set; } = true;

        public Scratch(bool git = true)
        {
            Directory.CreateDirectory(Cwd);
            if (git) Git("init", "-q");
        }

        public void Git(params string[] args)
        {
            var psi = new ProcessStartInfo("git") { WorkingDirectory = Cwd, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi)!;
            p.WaitForExit();
            Assert.Equal(0, p.ExitCode);
        }

        public CliEnv Env(HttpMessageHandler? join = null, bool interactive = true, Func<RoomSecrets, CancellationToken, Task<IRoomSession>>? start = null, string? cwd = null) => new()
        {
            IsInteractive = () => interactive,
            ReadHidden = prompt =>
            {
                Prompts.Add(prompt);
                return Hidden.Dequeue();
            },
            ReadLine = prompt =>
            {
                Prompts.Add(prompt);
                return Lines.Count > 0 ? Lines.Dequeue() : "n";
            },
            Out = Out,
            Err = Err,
            Cwd = cwd ?? Cwd,
            ProjectDir = null,
            ConfigDir = Config,
            CacheDir = id => Path.Combine(Cache, id.ToString("D")),
            SettingsPath = Settings,
            DwaPath = "/opt/dwa/dwa",
            JoinHandler = join,
            RunClaude = (args, _) =>
            {
                ClaudeCalls.Add(args);
                return Task.FromResult<(int, string)?>(args[1] == "list" ? (0, ClaudeList) : (ClaudeInstallCode, "boom"));
            },
            StartSession = start ?? ((_, _) => throw new InvalidOperationException("no session expected")),
            CopyToClipboard = t =>
            {
                Copied.Add(t);
                return ClipboardWorks;
            },
        };

        public Task<int> Run(CliEnv env, params string[] args) => Commands.RunAsync(args, env, CancellationToken.None);

        public void Dispose() => Directory.Delete(Root, true);
    }

    private static RoomSecrets Secrets(string name = "mark", Guid? id = null) =>
        new(new Uri("https://dwa.example.com/"), id ?? Guid.NewGuid(), "hackroom", RoomCrypto.NewSecret(), RoomCrypto.NewSecret(), name,
            B64Url.Encode(RoomCrypto.NewSecret()));

    private static async Task<(InviteLink Link, JoinFactory Factory)> NewRoom(string password = Password)
    {
        var f = new JoinFactory();
        var roomId = Guid.NewGuid();
        var secret = RoomCrypto.NewSecret();
        var join = new JoinClient(new HttpClient(f.Server.CreateHandler()) { BaseAddress = f.Server.BaseAddress });
        await join.CreateRoomAsync(f.OperatorKey, roomId, "cli-room", RoomCrypto.Verifier(RoomCrypto.LinkAuth(secret)),
            RoomCrypto.Verifier(RoomCrypto.PasswordAuth(password, roomId)), CancellationToken.None);
        return (new InviteLink(f.Server.BaseAddress, roomId, secret), f);
    }

    private static (int Code, string Out, string Err) RunDwa(string[] args, Dictionary<string, string?> env)
    {
        var psi = new ProcessStartInfo("dotnet") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "dcw.dll"));
        foreach (var a in args) psi.ArgumentList.Add(a);
        foreach (var (k, v) in env)
            if (v is null) psi.Environment.Remove(k);
            else psi.Environment[k] = v;
        using var p = Process.Start(psi)!;
        p.StandardInput.Close();
        var o = p.StandardOutput.ReadToEndAsync();
        var e = p.StandardError.ReadToEndAsync();
        Assert.True(p.WaitForExit(30_000));
        return (p.ExitCode, o.Result, e.Result);
    }

    [Fact]
    public void Approve_NonInteractive_Exits3()
    {
        using var s = new Scratch();
        var r = RunDwa(["approve", "all"], new() { ["DWA_ALLOW_NONINTERACTIVE_FOR_TESTS"] = null, ["XDG_CONFIG_HOME"] = s.Config });
        Assert.Equal(3, r.Code);
        Assert.Contains("This command needs an interactive terminal.", r.Err);
    }

#if DEBUG
    [Fact]
    public void Approve_TestOverrideEnv_IsHonoredInDebug()
    {
        using var s = new Scratch();
        var r = RunDwa(["approve", "all"], new() { ["DWA_ALLOW_NONINTERACTIVE_FOR_TESTS"] = "1", ["XDG_CONFIG_HOME"] = s.Config, ["CLAUDE_PROJECT_DIR"] = null });
        Assert.NotEqual(3, r.Code);
    }
#endif

    [Theory]
    [InlineData("drop", "T1", "no longer needed")]
    [InlineData("edit", "T1", "--title", "x")]
    public async Task DropEdit_NonInteractive_Exit3(params string[] args)
    {
        using var s = new Scratch();
        Assert.Equal(3, await s.Run(s.Env(interactive: false), args));
        Assert.Contains("interactive terminal", s.Err.ToString());
    }

    private static void Bind(Scratch s, RoomSecrets secrets)
    {
        SecretStore.Save(secrets, s.Config);
        ProjectBinding.Write(s.Cwd, new ProjectBinding(secrets.Server, secrets.RoomId));
    }

    [Fact]
    public async Task PauseResume_NonInteractive_AlwaysExit3()
    {
        using var s = new Scratch();
        Bind(s, Secrets("mark"));
        var fake = new FakeRoomSession(new FakeTimeProvider());
        var env = s.Env(interactive: false, start: (_, _) => Task.FromResult<IRoomSession>(fake));
        foreach (var args in new[] { new[] { "pause" }, ["resume"], ["pause", "mark"], ["resume", "mark"], ["pause", "bob"], ["resume", "*"] })
            Assert.Equal(3, await s.Run(env, args));
        Assert.Empty(fake.Posted);
        Assert.Contains("This command needs an interactive terminal.", s.Err.ToString());
    }

    [Fact]
    public async Task PauseResume_Interactive_OwnPersonAndAll_Post()
    {
        using var s = new Scratch();
        Bind(s, Secrets("mark"));
        var fake = new FakeRoomSession(new FakeTimeProvider());
        var env = s.Env(start: (_, _) => Task.FromResult<IRoomSession>(fake));
        Assert.Equal(0, await s.Run(env, "pause"));
        Assert.Equal(0, await s.Run(env, "resume", "mark"));
        Assert.Equal(0, await s.Run(env, "pause", "*"));
        Assert.Equal(0, await s.Run(env, "resume", "*"));
        Assert.Equal(
            [(EventTypes.Pause, "mark"), (EventTypes.Resume, "mark"), (EventTypes.Pause, "*"), (EventTypes.Resume, "*")],
            fake.Posted.Select(e => (e.T, e.Target)).ToArray());
    }

    [Fact]
    public async Task Pause_OtherTarget_Interactive_Posts()
    {
        using var s = new Scratch();
        Bind(s, Secrets("mark"));
        var fake = new FakeRoomSession(new FakeTimeProvider());
        Assert.Equal(0, await s.Run(s.Env(start: (_, _) => Task.FromResult<IRoomSession>(fake)), "pause", "bob/1"));
        Assert.Equal("bob/1", Assert.Single(fake.Posted).Target);
    }

    [Fact]
    public async Task ApproveAll_ResolvesProposedAndBlocked()
    {
        using var s = new Scratch();
        Bind(s, Secrets("mark"));
        var fake = new FakeRoomSession(new FakeTimeProvider());
        fake.Send(FakeRoomSession.Bob, new RoomEvent { T = EventTypes.TaskAdd, TaskId = "T1", Title = "a", Lane = "x", Prio = 2 });
        fake.Send(FakeRoomSession.Bob, new RoomEvent { T = EventTypes.TaskAdd, TaskId = "T2", Title = "b", Lane = "x", Prio = 2 });
        fake.Send(FakeRoomSession.Mark, new RoomEvent { T = EventTypes.TaskApprove, TaskIds = ["T2"], Human = true });
        fake.Send(FakeRoomSession.Bob, new RoomEvent { T = EventTypes.TaskAdd, TaskId = "T3", Title = "c", Lane = "x", Prio = 2 });
        var env = s.Env(start: (_, _) => Task.FromResult<IRoomSession>(fake));
        Assert.Equal(0, await s.Run(env, "approve", "all"));
        var posted = Assert.Single(fake.Posted);
        Assert.Equal(EventTypes.TaskApprove, posted.T);
        Assert.Equal(["T1", "T3"], posted.TaskIds!);
        fake.Send(FakeRoomSession.Mark, new RoomEvent { T = EventTypes.TaskApprove, TaskIds = ["T1", "T3"], Human = true });
        Assert.Equal(0, await s.Run(env, "approve", "all"));
        Assert.Single(fake.Posted);
        Assert.Contains("Nothing to approve.", s.Out.ToString());
    }

    [Fact]
    public async Task DropAndEdit_PostEvents()
    {
        using var s = new Scratch();
        Bind(s, Secrets());
        var fake = new FakeRoomSession(new FakeTimeProvider());
        var env = s.Env(start: (_, _) => Task.FromResult<IRoomSession>(fake));
        Assert.Equal(0, await s.Run(env, "drop", "T4", "out", "of", "scope"));
        Assert.Equal(0, await s.Run(env, "edit", "T4", "--title", "New", "--prio", "1", "--lane", "ops"));
        Assert.Equal(2, await s.Run(env, "edit", "T4"));
        Assert.Equal(2, await s.Run(env, "edit", "T4", "--prio", "high"));
        Assert.Equal(("T4", "out of scope"), (fake.Posted[0].TaskId, fake.Posted[0].Reason));
        var edit = fake.Posted[1];
        Assert.Equal((EventTypes.TaskEdit, "T4", "New", 1, "ops"), (edit.T, edit.TaskId, edit.Title, edit.Prio, edit.Lane));
    }

    [Fact]
    public async Task InvalidIdsAndTargets_AreRejectedBeforePosting()
    {
        using var s = new Scratch();
        Bind(s, Secrets("mark"));
        var fake = new FakeRoomSession(new FakeTimeProvider());
        var env = s.Env(start: (_, _) => Task.FromResult<IRoomSession>(fake));
        Assert.Equal(2, await s.Run(env, "approve", "T 1"));
        Assert.Equal(2, await s.Run(env, "drop", "bad/id", "reason"));
        Assert.Equal(2, await s.Run(env, "edit", "T_1", "--title", "x"));
        Assert.Equal(2, await s.Run(env, "pause", "Bob Smith"));
        Assert.Empty(fake.Posted);
    }

    [Fact]
    public async Task HumanCommand_WithoutRoom_Exits1()
    {
        using var s = new Scratch();
        Assert.Equal(1, await s.Run(s.Env(), "approve", "all"));
        Assert.Contains("No room is bound", s.Err.ToString());
    }

    [Fact]
    public async Task Join_WritesSecrets0600_AndBinding()
    {
        using var s = new Scratch();
        var (link, f) = await NewRoom();
        using var _ = f;
        s.Hidden.Enqueue(Password);
        var code = await s.Run(s.Env(f.Server.CreateHandler()), "join", link.ToString(), "--name", "mark");
        Assert.True(code == 0, s.Err.ToString());
        var file = Path.Combine(s.Config, "rooms", $"{link.RoomId:D}.json");
        Assert.True(File.Exists(file));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(Path.Combine(s.Config, "rooms")));
        }
        var stored = SecretStore.Load(link.RoomId, s.Config)!;
        Assert.Equal(("cli-room", "mark"), (stored.RoomName, stored.Name));
        Assert.Equal(link.RoomId, ProjectBinding.Find(s.Cwd, null)!.RoomId);
        Assert.DoesNotContain(Password, s.Out + s.Err.ToString());
        Assert.Equal([["plugin", "list"]], s.ClaudeCalls);
        Assert.False(File.Exists(s.Settings));
        Assert.False(File.Exists(Path.Combine(s.Cwd, ".gitignore")));
    }

    [Fact]
    public async Task Join_ShowsOnboardingAndAppliesOnY()
    {
        using var s = new Scratch();
        var (link, f) = await NewRoom();
        using var _ = f;
        s.Hidden.Enqueue(Password);
        foreach (var answer in new[] { "y", "y", "y" }) s.Lines.Enqueue(answer);
        var code = await s.Run(s.Env(f.Server.CreateHandler()), "join", link.ToString(), "--name", "mark");
        Assert.True(code == 0, s.Err.ToString());
        Assert.Contains(".claude/dwa.json", File.ReadAllText(Path.Combine(s.Cwd, ".gitignore")));
        Assert.Equal(
            [["plugin", "list"], ["plugin", "marketplace", "add", "pasztor-mark/dotcowork"], ["plugin", "install", "dotcowork@dotcowork"]],
            s.ClaudeCalls);
        var shown = s.Out.ToString();
        Assert.Contains("claude plugin marketplace add pasztor-mark/dotcowork", shown);
        Assert.Contains("""{"statusLine":{"type":"command","command":"\"/opt/dwa/dwa\" status","refreshInterval":5}}""", shown);
        Assert.Equal("\"/opt/dwa/dwa\" status", JsonNode.Parse(File.ReadAllText(s.Settings))!["statusLine"]!["command"]!.GetValue<string>());
    }

    [Fact]
    public async Task Join_WrongPassword_MessageAndExit1()
    {
        using var s = new Scratch();
        var (link, f) = await NewRoom();
        using var _ = f;
        s.Hidden.Enqueue("not the password");
        Assert.Equal(1, await s.Run(s.Env(f.Server.CreateHandler()), "join", link.ToString(), "--name", "mark"));
        Assert.Contains("Wrong password", s.Err.ToString());
        Assert.False(File.Exists(Path.Combine(s.Config, "rooms", $"{link.RoomId:D}.json")));
        Assert.Null(ProjectBinding.Find(s.Cwd, null));
        Assert.Empty(s.ClaudeCalls);
    }

    [Fact]
    public async Task Join_UnknownRoom_And_NameTaken_Messages()
    {
        using var s = new Scratch();
        var (link, f) = await NewRoom();
        using var _ = f;
        s.Hidden.Enqueue(Password);
        var unknown = new InviteLink(link.Server, Guid.NewGuid(), link.Secret);
        Assert.Equal(1, await s.Run(s.Env(f.Server.CreateHandler()), "join", unknown.ToString(), "--name", "mark"));
        Assert.Contains("Room not found or link invalid", s.Err.ToString());

        s.Hidden.Enqueue(Password);
        Assert.Equal(0, await s.Run(s.Env(f.Server.CreateHandler()), "join", link.ToString(), "--name", "mark"));
        using var other = new Scratch();
        other.Hidden.Enqueue(Password);
        Assert.Equal(1, await other.Run(other.Env(f.Server.CreateHandler()), "join", link.ToString(), "--name", "mark"));
        Assert.Contains("Name taken, pick another with --name", other.Err.ToString());
    }

    [Fact]
    public void JoinMessage_MapsStatuses()
    {
        Assert.Equal("Too many attempts, retry in 31 s", Commands.JoinMessage(new JoinException("locked", 429, TimeSpan.FromSeconds(30.2)), false));
        Assert.Equal("Wrong password", Commands.JoinMessage(new JoinException("bad_password", 401), false));
        Assert.Equal("Room not found or link invalid", Commands.JoinMessage(new JoinException("not_found", 404), false));
        Assert.Equal("Name taken, pick another with --name", Commands.JoinMessage(new JoinException("name_taken", 409), false));
    }

    [Fact]
    public async Task Join_AlreadyJoined_ReusesSecretsWithoutPrompt()
    {
        using var s = new Scratch();
        var secrets = Secrets();
        SecretStore.Save(secrets, s.Config);
        var link = new InviteLink(secrets.Server, secrets.RoomId, secrets.RoomSecret);
        Assert.Equal(0, await s.Run(s.Env(), "join", link.ToString()));
        Assert.Contains("Already joined", s.Out.ToString());
        Assert.Equal(secrets.RoomId, ProjectBinding.Find(s.Cwd, null)!.RoomId);
        Assert.DoesNotContain(s.Prompts, p => p.Contains("password", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Join_NonInteractive_Exits3_AndInvalidLink_Exits2()
    {
        using var s = new Scratch();
        var link = new InviteLink(new Uri("https://dwa.example.com/"), Guid.NewGuid(), RoomCrypto.NewSecret());
        Assert.Equal(3, await s.Run(s.Env(interactive: false), "join", link.ToString()));
        Assert.Equal(2, await s.Run(s.Env(), "join", "not a link"));
    }

    [Fact]
    public void StatuslineMerge_PreservesOtherKeys()
    {
        using var s = new Scratch();
        Directory.CreateDirectory(Path.GetDirectoryName(s.Settings)!);
        File.WriteAllText(s.Settings, """{"theme":"dark","hooks":{"Stop":[{"a":1}]},"permissions":{"allow":["Bash(ls)"]},"n":1.5}""");
        Assert.Equal(StatusLineOutcome.Written, Onboarding.MergeStatusLine(s.Settings, "/x/dwa", false));
        var root = JsonNode.Parse(File.ReadAllText(s.Settings))!.AsObject();
        Assert.Equal("dark", (string?)root["theme"]);
        Assert.Equal("""{"Stop":[{"a":1}]}""", root["hooks"]!.ToJsonString());
        Assert.Equal("""{"allow":["Bash(ls)"]}""", root["permissions"]!.ToJsonString());
        Assert.Equal(1.5, (double)root["n"]!);
        Assert.True(JsonNode.DeepEquals(new JsonObject { ["type"] = "command", ["command"] = "\"/x/dwa\" status", ["refreshInterval"] = 5 }, root["statusLine"]));
        Assert.Equal(StatusLineOutcome.Unchanged, Onboarding.MergeStatusLine(s.Settings, "/x/dwa", false));
    }

    [Fact]
    public void StatuslineMerge_CreatesMissingFile()
    {
        using var s = new Scratch();
        Assert.Equal(StatusLineOutcome.Written, Onboarding.MergeStatusLine(s.Settings, "/x/dwa", false));
        Assert.Equal("\"/x/dwa\" status", (string?)JsonNode.Parse(File.ReadAllText(s.Settings))!["statusLine"]!["command"]);
    }

    [Fact]
    public void StatuslineMerge_RefusesExistingDifferent()
    {
        using var s = new Scratch();
        Directory.CreateDirectory(Path.GetDirectoryName(s.Settings)!);
        const string original = """{"statusLine":{"type":"command","command":"other-tool"},"keep":true}""";
        File.WriteAllText(s.Settings, original);
        Assert.Equal(StatusLineOutcome.Conflict, Onboarding.MergeStatusLine(s.Settings, "/x/dwa", false));
        Assert.Equal(original, File.ReadAllText(s.Settings));
        Assert.Equal(StatusLineOutcome.Written, Onboarding.MergeStatusLine(s.Settings, "/x/dwa", true));
        var root = JsonNode.Parse(File.ReadAllText(s.Settings))!;
        Assert.Equal("\"/x/dwa\" status", (string?)root["statusLine"]!["command"]);
        Assert.True((bool)root["keep"]!);
    }

    [Fact]
    public async Task OfferStatusLine_ConflictAndInvalidJson_LeaveFileUntouched()
    {
        using var s = new Scratch();
        Directory.CreateDirectory(Path.GetDirectoryName(s.Settings)!);
        const string original = """{"statusLine":{"type":"command","command":"other-tool"}}""";
        File.WriteAllText(s.Settings, original);
        s.Lines.Enqueue("y");
        Onboarding.OfferStatusLine(s.Env(), "/x/dwa", false);
        Assert.Equal(original, File.ReadAllText(s.Settings));
        Assert.Contains("--replace-statusline", s.Err.ToString());
        Assert.Single(s.Lines);

        File.WriteAllText(s.Settings, "{ not json");
        Onboarding.OfferStatusLine(s.Env(), "/x/dwa", false);
        Assert.Equal("{ not json", File.ReadAllText(s.Settings));
        await Task.CompletedTask;
    }

    [Fact]
    public async Task EnsurePlugin_AlreadyInstalled_RunsNothing()
    {
        using var s = new Scratch();
        s.ClaudeList = "  dotcowork@dotcowork  enabled";
        await Onboarding.EnsurePluginAsync(s.Env(), CancellationToken.None);
        Assert.Equal([["plugin", "list"]], s.ClaudeCalls);
    }

    [Fact]
    public async Task EnsurePlugin_Declined_RunsNothing()
    {
        using var s = new Scratch();
        await Onboarding.EnsurePluginAsync(s.Env(), CancellationToken.None);
        Assert.Equal([["plugin", "list"]], s.ClaudeCalls);
        Assert.Contains("claude plugin install dotcowork@dotcowork", s.Out.ToString());
    }

    [Fact]
    public async Task EnsurePlugin_NonInteractive_DefaultsToNo()
    {
        using var s = new Scratch();
        s.Lines.Enqueue("y");
        await Onboarding.EnsurePluginAsync(s.Env(interactive: false), CancellationToken.None);
        Assert.Equal([["plugin", "list"]], s.ClaudeCalls);
    }

    [Fact]
    public async Task EnsurePlugin_InstallFailure_StopsAndReports()
    {
        using var s = new Scratch();
        s.Lines.Enqueue("y");
        s.ClaudeInstallCode = 1;
        await Onboarding.EnsurePluginAsync(s.Env(), CancellationToken.None);
        Assert.Equal(2, s.ClaudeCalls.Count);
        Assert.Contains("failed (exit 1)", s.Err.ToString());
    }

    [Fact]
    public async Task Rooms_NeverPrintsSecrets()
    {
        using var s = new Scratch();
        var a = Secrets("mark");
        var b = Secrets("anna");
        SecretStore.Save(a, s.Config);
        SecretStore.Save(b, s.Config);
        Assert.Equal(0, await s.Run(s.Env(), "rooms"));
        var output = s.Out.ToString() + s.Err;
        foreach (var r in new[] { a, b })
        {
            Assert.Contains(r.RoomId.ToString("D"), output);
            Assert.Contains($"as {r.Name}", output);
            Assert.DoesNotContain(B64Url.Encode(r.RoomSecret), output);
            Assert.DoesNotContain(B64Url.Encode(r.PasswordKey), output);
            Assert.DoesNotContain(r.MemberSecret, output);
        }
        Assert.Contains("hackroom", output);
        Assert.Contains("https://dwa.example.com", output);
    }

    [Fact]
    public async Task Leave_DeletesSecretsBindingAndCache_AfterConfirm()
    {
        using var s = new Scratch();
        var secrets = Secrets();
        Bind(s, secrets);
        var cache = Path.Combine(s.Cache, secrets.RoomId.ToString("D"));
        Directory.CreateDirectory(cache);
        File.WriteAllText(Path.Combine(cache, "events.jsonl"), "x");

        s.Lines.Enqueue("n");
        Assert.Equal(1, await s.Run(s.Env(), "leave"));
        Assert.NotNull(SecretStore.Load(secrets.RoomId, s.Config));

        s.Lines.Enqueue("y");
        Assert.Equal(0, await s.Run(s.Env(), "leave", secrets.RoomId.ToString("D")));
        Assert.Null(SecretStore.Load(secrets.RoomId, s.Config));
        Assert.Null(ProjectBinding.Find(s.Cwd, null));
        Assert.False(Directory.Exists(cache));
    }

    [Fact]
    public async Task Invite_CopiesMessage_PrintsNoLink()
    {
        using var s = new Scratch();
        var secrets = Secrets("mark");
        Bind(s, secrets);
        var link = new InviteLink(secrets.Server, secrets.RoomId, secrets.RoomSecret).ToString();
        Assert.Equal(0, await s.Run(s.Env(interactive: false), "invite"));
        var message = Assert.Single(s.Copied);
        Assert.Contains("npx dotcowork@", message);
        Assert.Contains($"join '{link}'", message);
        Assert.Contains("I'll send the room password separately.", message);
        Assert.Equal($"Invite for \"hackroom\" copied to the clipboard. Send the password separately.{Environment.NewLine}", s.Out.ToString());
        Assert.DoesNotContain(link, s.Out.ToString());
        Assert.DoesNotContain(link, s.Err.ToString());
    }

    [Fact]
    public async Task Invite_NoClipboard_HintsPrint()
    {
        using var s = new Scratch();
        var secrets = Secrets("mark");
        Bind(s, secrets);
        s.ClipboardWorks = false;
        Assert.Equal(1, await s.Run(s.Env(), "invite"));
        Assert.Contains("dcw invite --print", s.Err.ToString());
        var link = new InviteLink(secrets.Server, secrets.RoomId, secrets.RoomSecret).ToString();
        Assert.DoesNotContain(link, s.Out.ToString());
        Assert.DoesNotContain(link, s.Err.ToString());
    }

    [Fact]
    public async Task Invite_Print_NeedsTty()
    {
        using var s = new Scratch();
        Bind(s, Secrets("mark"));
        Assert.Equal(3, await s.Run(s.Env(interactive: false), "invite", "--print"));
        Assert.Empty(s.Copied);
        Assert.Contains("This command needs an interactive terminal.", s.Err.ToString());
    }

    [Fact]
    public async Task Invite_Print_Tty_PrintsMessage()
    {
        using var s = new Scratch();
        var secrets = Secrets("mark");
        Bind(s, secrets);
        var link = new InviteLink(secrets.Server, secrets.RoomId, secrets.RoomSecret).ToString();
        Assert.Equal(0, await s.Run(s.Env(), "invite", "--print"));
        Assert.Contains(link, s.Out.ToString());
        Assert.Empty(s.Copied);
    }

    [Fact]
    public async Task Invite_NotBound_Error()
    {
        using var s = new Scratch();
        Assert.Equal(1, await s.Run(s.Env(), "invite"));
        Assert.Contains("dcw join <link>", s.Err.ToString());
        Assert.Empty(s.Copied);
    }

    [Fact]
    public async Task Invite_BadArgs_Usage()
    {
        using var s = new Scratch();
        Assert.Equal(2, await s.Run(s.Env(), "invite", "x"));
        Assert.Contains("usage: dcw invite [--print]", s.Err.ToString());
        Assert.Empty(s.Copied);
    }

    [Fact]
    public async Task Leave_FromWorktree_DeletesMainRepoBinding()
    {
        using var s = new Scratch();
        File.WriteAllText(Path.Combine(s.Cwd, "f"), "x");
        s.Git("add", "f");
        s.Git("-c", "user.name=t", "-c", "user.email=t@t", "-c", "commit.gpgsign=false", "commit", "-q", "-m", "init");
        var wt = Path.Combine(s.Root, "wt");
        s.Git("worktree", "add", "-q", wt);
        var secrets = Secrets();
        Bind(s, secrets);
        Assert.Equal(secrets.RoomId, ProjectBinding.Find(wt, null)!.RoomId);
        s.Lines.Enqueue("y");
        Assert.Equal(0, await s.Run(s.Env(cwd: wt), "leave"));
        Assert.Null(ProjectBinding.Find(wt, null));
        Assert.False(File.Exists(Path.Combine(s.Cwd, ".claude", "dwa.json")));
        Assert.Null(SecretStore.Load(secrets.RoomId, s.Config));
    }

    [Fact]
    public async Task Create_RejectsPlainHttpRemote_AndPasswordMismatch()
    {
        using var s = new Scratch();
        Assert.Equal(2, await s.Run(s.Env(), "create", "--server", "http://dwa.example.com", "--name", "r"));
        Assert.Contains("must be https", s.Err.ToString());
        Assert.Empty(s.Hidden);
        s.Hidden.Enqueue("key");
        s.Hidden.Enqueue("one");
        s.Hidden.Enqueue("two");
        Assert.Equal(1, await s.Run(s.Env(new FailingHandler()), "create", "--server", "http://localhost:5000", "--name", "r"));
        Assert.Contains("Passwords do not match", s.Err.ToString());
        Assert.Equal(3, await s.Run(s.Env(interactive: false), "create", "--server", "https://dwa.example.com"));
    }

    private sealed class FailingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            throw new InvalidOperationException("no request expected");
    }

    [Fact]
    public void StatusLineCommand_QuotesAndUsesForwardSlashes()
    {
        Assert.Equal("\"C:/Users/John Doe/dwa/dwa.exe\" status", Onboarding.StatusLineCommand(@"C:\Users\John Doe\dwa\dwa.exe"));
        Assert.Equal("\"/Users/john doe/bin/dwa\" status", Onboarding.StatusLineCommand("/Users/john doe/bin/dwa"));
    }

    [Fact]
    public async Task Create_JoinNow_OffersPluginAndStatusLine()
    {
        using var s = new Scratch();
        using var f = new JoinFactory();
        foreach (var h in new[] { f.OperatorKey, Password, Password }) s.Hidden.Enqueue(h);
        foreach (var answer in new[] { "mark", "n", "y", "y" }) s.Lines.Enqueue(answer);
        var code = await s.Run(s.Env(f.Server.CreateHandler()), "create", "--server", f.Server.BaseAddress.ToString(), "--name", "r");
        Assert.True(code == 0, s.Err.ToString());
        Assert.Equal(
            [["plugin", "list"], ["plugin", "marketplace", "add", "pasztor-mark/dotcowork"], ["plugin", "install", "dotcowork@dotcowork"]],
            s.ClaudeCalls);
        Assert.Equal("\"/opt/dwa/dwa\" status", JsonNode.Parse(File.ReadAllText(s.Settings))!["statusLine"]!["command"]!.GetValue<string>());
    }

    [Fact]
    public async Task Create_WrongOperatorKey_Message()
    {
        using var s = new Scratch();
        using var f = new JoinFactory();
        foreach (var h in new[] { "wrong-key", Password, Password }) s.Hidden.Enqueue(h);
        Assert.Equal(1, await s.Run(s.Env(f.Server.CreateHandler()), "create", "--server", f.Server.BaseAddress.ToString(), "--name", "r"));
        Assert.Contains("Operator key rejected", s.Err.ToString());
        Assert.DoesNotContain("/join/", s.Out.ToString());
    }

    private static async Task Eventually(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail($"timed out: {what}");
            await Task.Delay(25);
        }
    }

    [Fact]
    public async Task Create_Then_Join_EndToEnd()
    {
        var url = Environment.GetEnvironmentVariable("DWA_DEV_DOTWIRE");
        if (string.IsNullOrEmpty(url)) Assert.Skip("DWA_DEV_DOTWIRE not set");
        var pem = File.ReadAllText(Environment.GetEnvironmentVariable("DWA_DEV_KEY") ?? throw new InvalidOperationException("DWA_DEV_KEY not set"));
        using var f = new JoinFactory(dotwireUrl: url, pem: pem);
        using var op = new Scratch();
        foreach (var h in new[] { f.OperatorKey, Password, Password }) op.Hidden.Enqueue(h);
        op.Lines.Enqueue("mark");
        var code = await op.Run(op.Env(f.Server.CreateHandler()), "create", "--server", f.Server.BaseAddress.ToString(), "--name", "e2e-room");
        Assert.True(code == 0, op.Err.ToString());
        var output = op.Out.ToString();
        var linkText = output.Split('\n').Select(l => l.Trim()).Single(l => l.Contains("/join/"));
        Assert.Equal(1, output.Split("/join/").Length - 1);
        Assert.True(InviteLink.TryParse(linkText, out var link));
        Assert.DoesNotContain(Password, output + op.Err);
        var mine = SecretStore.Load(link!.RoomId, op.Config)!;
        Assert.Equal(("e2e-room", "mark"), (mine.RoomName, mine.Name));
        Assert.Equal(link.RoomId, ProjectBinding.Find(op.Cwd, null)!.RoomId);

        using var mate = new Scratch();
        mate.Hidden.Enqueue(Password);
        Assert.Equal(0, await mate.Run(mate.Env(f.Server.CreateHandler()), "join", linkText, "--name", "anna"));
        var anna = SecretStore.Load(link.RoomId, mate.Config)!;
        Assert.Equal("anna", anna.Name);

        Task<RoomSession> Start(RoomSecrets secrets, bool human) => RoomSession.StartAsync(secrets, human, new RoomSessionOptions
        {
            JoinHandler = f.Server.CreateHandler(),
            DotwireBase = new Uri(url),
            CacheDir = Directory.CreateTempSubdirectory("dwa-cache-").FullName,
        }, CancellationToken.None);

        await using var agent = await Start(anna, false);
        await agent.CaughtUp.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(await agent.PostAndWaitAsync(new RoomEvent { T = EventTypes.TaskAdd, TaskId = "T1", Title = "do it", Lane = "x", Prio = 2 }, TimeSpan.FromSeconds(3), CancellationToken.None));
        lock (agent.SyncRoot) Assert.Equal(TaskStatus.Proposed, agent.State.Tasks["T1"].Status);

        var approveEnv = op.Env(f.Server.CreateHandler(), start: async (secrets, ct) =>
        {
            var session = await Start(secrets, true);
            await session.CaughtUp.WaitAsync(TimeSpan.FromSeconds(10), ct);
            return session;
        });
        Assert.Equal(0, await op.Run(approveEnv, "approve", "all"));
        await Eventually(() =>
        {
            lock (agent.SyncRoot) return agent.State.Tasks["T1"].Status == TaskStatus.Open;
        }, "T1 approved");
    }
}
