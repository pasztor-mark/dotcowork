using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Text.RegularExpressions;
using Dwa.Client.Engine;
using Dwa.Client.Local;
using Dwa.Client.Net;
using Dwa.Client.Ui;
using Dwa.Protocol.Crypto;
using Dwa.Protocol.Events;
using Dwa.Protocol.Fold;
using TaskStatus = Dwa.Protocol.Fold.TaskStatus;

namespace Dwa.Client.Cli;

internal sealed class CliEnv
{
    public Func<bool> IsInteractive { get; init; } = Tty.IsInteractive;
    public Func<string, string> ReadHidden { get; init; } = Tty.ReadHidden;
    public Func<string, string?> ReadLine { get; init; } = prompt =>
    {
        Console.Error.Write(prompt);
        return Console.ReadLine();
    };
    public TextWriter Out { get; init; } = Console.Out;
    public TextWriter Err { get; init; } = Console.Error;
    public string Cwd { get; init; } = Environment.CurrentDirectory;
    public string? ProjectDir { get; init; } = Environment.GetEnvironmentVariable("CLAUDE_PROJECT_DIR");
    public string ConfigDir { get; init; } = DwaPaths.ConfigDir;
    public Func<Guid, string> CacheDir { get; init; } = DwaPaths.CacheDir;
    public string SettingsPath { get; init; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "settings.json");
    public string DwaPath { get; init; } = Environment.ProcessPath ?? "dcw";
    public HttpMessageHandler? JoinHandler { get; init; }
    public Func<string[], CancellationToken, Task<(int Code, string Output)?>> RunClaude { get; init; } = Commands.RunClaudeAsync;
    public Func<RoomSecrets, CancellationToken, Task<IRoomSession>> StartSession { get; init; } = UiCommand.StartAsync;
    public Func<string, bool> CopyToClipboard { get; init; } = Clipboard.TryCopy;

    public bool Confirm(string question) =>
        IsInteractive() && ReadLine($"{question} [y/N] ")?.Trim().ToLowerInvariant() is "y" or "yes";
}

internal static partial class Commands
{
    private const string NeedsTty = "This command needs an interactive terminal.";
    private const string UsageText =
        "usage: dcw --version | hook <event> | hook wait | status | mcp | ui [--no-open]\n" +
        "       dcw create [--server URL] [--name ROOM] | join <link> [--name N] [--replace-statusline]\n" +
        "       dcw approve <ids...|all> | drop <id> <reason> | edit <id> [--title T] [--prio N] [--lane L]\n" +
        "       dcw pause [target] | resume [target] | rooms | leave [roomId] | invite [--print]";
    private static readonly TimeSpan PostWait = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan ProcessTimeout = TimeSpan.FromMinutes(2);

    internal static string Usage => UsageText;

    public static async Task<int> MainAsync(string[] args)
    {
        using var cts = new CancellationTokenSource();
        ConsoleCancelEventHandler onCancel = (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };
        Console.CancelKeyPress += onCancel;
        try
        {
            return await RunAsync(args, new CliEnv(), cts.Token);
        }
        finally
        {
            Console.CancelKeyPress -= onCancel;
        }
    }

    public static async Task<int> RunAsync(string[] args, CliEnv env, CancellationToken ct)
    {
        var rest = args[1..];
        try
        {
            return args[0] switch
            {
                "create" => await CreateAsync(rest, env, ct),
                "join" => await JoinAsync(rest, env, ct),
                "approve" => await ApproveAsync(rest, env, ct),
                "drop" => await DropAsync(rest, env, ct),
                "edit" => await EditAsync(rest, env, ct),
                "pause" => await PauseAsync(rest, env, EventTypes.Pause, ct),
                "resume" => await PauseAsync(rest, env, EventTypes.Resume, ct),
                "rooms" => Rooms(env),
                "leave" => await LeaveAsync(rest, env),
                "invite" => await InviteAsync(rest, env),
                _ => Fail(env, UsageText, 2),
            };
        }
        catch (OperationCanceledException e) when (ct.IsCancellationRequested || e is not TaskCanceledException)
        {
            env.Err.WriteLine();
            return 130;
        }
        catch (JoinException e)
        {
            return Fail(env, JoinMessage(e, args[0] == "create"), 1);
        }
        catch (Exception e) when (e is HttpRequestException or TimeoutException or TaskCanceledException)
        {
            return Fail(env, "Could not reach the server.", 1);
        }
    }

    internal static string JoinMessage(JoinException e, bool create) => e.Status switch
    {
        404 => "Room not found or link invalid",
        401 => create ? "Operator key rejected" : "Wrong password",
        429 => e.RetryAfter is { } r ? $"Too many attempts, retry in {(int)Math.Ceiling(r.TotalSeconds)} s" : "Too many attempts, retry later",
        409 => create ? "Room already exists" : "Name taken, pick another with --name",
        400 when e.Kind == "invalid_name" => "Invalid name: use 1-24 lowercase letters, digits or '-'",
        _ => $"Server error ({e.Kind})",
    };

    private static int Fail(CliEnv env, string message, int code)
    {
        env.Err.WriteLine(message);
        return code;
    }

    private static int Refuse(CliEnv env) => Fail(env, NeedsTty, 3);

    private sealed record Parsed(List<string> Pos, Dictionary<string, string?> Opts);

    private static Parsed? Parse(string[] args, string[] valued, string[] flags)
    {
        var pos = new List<string>();
        var opts = new Dictionary<string, string?>();
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (valued.Contains(a))
            {
                if (i + 1 >= args.Length) return null;
                opts[a] = args[++i];
            }
            else if (flags.Contains(a))
            {
                opts[a] = null;
            }
            else if (a.StartsWith("--", StringComparison.Ordinal))
            {
                return null;
            }
            else
            {
                pos.Add(a);
            }
        }
        return new Parsed(pos, opts);
    }

    [GeneratedRegex("\\A[A-Za-z0-9-]{1,32}\\z")]
    private static partial Regex TaskIdRx();

    [GeneratedRegex("\\A(\\*|[a-z0-9-]{1,24}(/[1-9][0-9]{0,8})?)\\z")]
    internal static partial Regex TargetRx();

    private static bool IsLocal(string host) => host is "localhost" or "127.0.0.1";

    private static async Task<int> CreateAsync(string[] args, CliEnv env, CancellationToken ct)
    {
        if (Parse(args, ["--server", "--name"], []) is not { Pos.Count: 0 } p) return Fail(env, "usage: dcw create [--server URL] [--name ROOM]", 2);
        if (!env.IsInteractive()) return Refuse(env);
        var serverText = p.Opts.GetValueOrDefault("--server") ?? env.ReadLine("Server URL: ");
        if (!Uri.TryCreate(serverText?.Trim(), UriKind.Absolute, out var given)
            || !(given.Scheme == Uri.UriSchemeHttps || given.Scheme == Uri.UriSchemeHttp && IsLocal(given.Host)))
            return Fail(env, "The server URL must be https (http is allowed only for localhost).", 2);
        var server = new Uri(given.GetLeftPart(UriPartial.Authority) + "/");
        var operatorKey = env.ReadHidden("Operator key: ");
        var password = env.ReadHidden("Room password: ");
        if (password.Length == 0) return Fail(env, "The password must not be empty.", 1);
        if (env.ReadHidden("Repeat password: ") != password) return Fail(env, "Passwords do not match.", 1);
        var roomName = (p.Opts.GetValueOrDefault("--name") ?? env.ReadLine("Room name: "))?.Trim();
        if (string.IsNullOrEmpty(roomName)) return Fail(env, "A room name is required.", 2);

        var roomId = Guid.NewGuid();
        var secret = RoomCrypto.NewSecret();
        var (linkVerifier, pwVerifier) = await Task.Run(
            () => (RoomCrypto.Verifier(RoomCrypto.LinkAuth(secret)), RoomCrypto.Verifier(RoomCrypto.PasswordAuth(password, roomId))), ct);
        using (var http = new HttpClient(env.JoinHandler ?? new SocketsHttpHandler(), env.JoinHandler is null) { BaseAddress = server, Timeout = TimeSpan.FromSeconds(30) })
            await new JoinClient(http).CreateRoomAsync(operatorKey, roomId, roomName, linkVerifier, pwVerifier, ct);

        var link = new InviteLink(server, roomId, secret);
        env.Out.WriteLine($"Room \"{roomName}\" created. Invite link (shown once; share the password separately):");
        env.Out.WriteLine(link.ToString());
        var name = env.ReadLine("Join this room now as? (name, empty to skip): ")?.Trim();
        if (string.IsNullOrEmpty(name)) return 0;
        var secrets = await JoinFlow.JoinAsync(link, password, name, env.JoinHandler, env.ConfigDir, ct);
        await FinishJoinAsync(env, secrets, false, ct);
        return 0;
    }

    private static async Task FinishJoinAsync(CliEnv env, RoomSecrets secrets, bool replaceStatusLine, CancellationToken ct)
    {
        BindAndReport(env, secrets);
        await Onboarding.EnsurePluginAsync(env, ct);
        Onboarding.OfferStatusLine(env, env.DwaPath, replaceStatusLine);
    }

    private static void BindAndReport(CliEnv env, RoomSecrets secrets)
    {
        env.Out.WriteLine($"Joined \"{secrets.RoomName}\" as {secrets.Name}.");
        ProjectBinding.Write(Onboarding.GitRoot(env.Cwd) ?? env.Cwd, new ProjectBinding(secrets.Server, secrets.RoomId));
        Onboarding.OfferGitignore(env, env.Cwd);
    }

    private static async Task<int> JoinAsync(string[] args, CliEnv env, CancellationToken ct)
    {
        if (Parse(args, ["--name"], ["--replace-statusline"]) is not { Pos.Count: 1 } p) return Fail(env, "usage: dcw join <link> [--name N] [--replace-statusline]", 2);
        if (!InviteLink.TryParse(p.Pos[0], out var link) || link is null) return Fail(env, "Invalid invite link.", 2);
        if (!env.IsInteractive()) return Refuse(env);
        var secrets = SecretStore.Load(link.RoomId, env.ConfigDir);
        if (secrets is not null)
        {
            env.Out.WriteLine($"Already joined \"{secrets.RoomName}\" as {secrets.Name}.");
        }
        else
        {
            var name = (p.Opts.GetValueOrDefault("--name") ?? env.ReadLine("Your name: "))?.Trim();
            if (string.IsNullOrEmpty(name)) return Fail(env, "A name is required.", 2);
            var password = env.ReadHidden("Room password: ");
            secrets = await JoinFlow.JoinAsync(link, password, name, env.JoinHandler, env.ConfigDir, ct);
        }
        await FinishJoinAsync(env, secrets, p.Opts.ContainsKey("--replace-statusline"), ct);
        return 0;
    }

    private static RoomSecrets? ResolveRoom(CliEnv env, out string? error)
    {
        error = null;
        if (ProjectBinding.Find(env.Cwd, env.ProjectDir) is not { } binding)
        {
            error = "No room is bound to this directory. Run `dcw join <link>` first.";
            return null;
        }
        var secrets = SecretStore.Load(binding.RoomId, env.ConfigDir);
        if (secrets is null) error = $"No local secrets for room {binding.RoomId:D}. Run `dcw join <link>` first.";
        return secrets;
    }

    private static async Task<int> PostAsync(CliEnv env, RoomSecrets secrets, Func<IRoomSession, (RoomEvent? Event, string Message)> build, CancellationToken ct)
    {
        var session = await env.StartSession(secrets, ct);
        try
        {
            var (e, message) = build(session);
            if (e is not null && !await session.PostAndWaitAsync(e, PostWait, ct))
                return Fail(env, "Posted, but it was not confirmed within 3 s.", 1);
            env.Out.WriteLine(message);
            return 0;
        }
        finally
        {
            if (session is IAsyncDisposable d) await d.DisposeAsync();
        }
    }

    private static async Task<int> HumanPostAsync(string[] args, string[] valued, CliEnv env, string usage, Func<Parsed, bool> valid,
        Func<Parsed, IRoomSession, (RoomEvent? Event, string Message)> build, CancellationToken ct)
    {
        if (!env.IsInteractive()) return Refuse(env);
        if (Parse(args, valued, []) is not { } p || !valid(p)) return Fail(env, usage, 2);
        return ResolveRoom(env, out var error) is { } secrets ? await PostAsync(env, secrets, s => build(p, s), ct) : Fail(env, error!, 1);
    }

    private static Task<int> ApproveAsync(string[] args, CliEnv env, CancellationToken ct) =>
        HumanPostAsync(args, [], env, "usage: dcw approve <ids...|all>",
            p => p.Pos.Count > 0 && (p.Pos is ["all"] || p.Pos.All(i => TaskIdRx().IsMatch(i))),
            (p, s) =>
            {
                string[] ids;
                lock (s.SyncRoot)
                    ids = p.Pos[0] == "all" && p.Pos.Count == 1
                        ? s.State.Tasks.Values.Where(t => t.Status is TaskStatus.Proposed or TaskStatus.Blocked).OrderBy(t => t.AddedSeq).Select(t => t.Id).ToArray()
                        : [.. p.Pos];
                return ids.Length == 0
                    ? (null, "Nothing to approve.")
                    : (new RoomEvent { T = EventTypes.TaskApprove, TaskIds = ids }, $"Approved {ids.Length} task(s).");
            }, ct);

    private static Task<int> DropAsync(string[] args, CliEnv env, CancellationToken ct) =>
        HumanPostAsync(args, [], env, "usage: dcw drop <id> <reason>", p => p.Pos.Count >= 2 && TaskIdRx().IsMatch(p.Pos[0]),
            (p, _) => (new RoomEvent { T = EventTypes.TaskDrop, TaskId = p.Pos[0], Reason = string.Join(' ', p.Pos.Skip(1)) }, $"Dropped {p.Pos[0]}."), ct);

    private static Task<int> EditAsync(string[] args, CliEnv env, CancellationToken ct) =>
        HumanPostAsync(args, ["--title", "--prio", "--lane"], env, "usage: dcw edit <id> [--title T] [--prio N] [--lane L]",
            p => p.Pos.Count == 1 && TaskIdRx().IsMatch(p.Pos[0]) && p.Opts.Count > 0 && p.Opts.GetValueOrDefault("--title")?.Trim().Length != 0
                && p.Opts.GetValueOrDefault("--lane")?.Trim().Length != 0
                && (!p.Opts.TryGetValue("--prio", out var prio) || int.TryParse(prio, out _)),
            (p, _) => (new RoomEvent
            {
                T = EventTypes.TaskEdit,
                TaskId = p.Pos[0],
                Title = p.Opts.GetValueOrDefault("--title"),
                Lane = p.Opts.GetValueOrDefault("--lane"),
                Prio = p.Opts.TryGetValue("--prio", out var prio) ? int.Parse(prio!) : null,
            }, $"Edited {p.Pos[0]}."), ct);

    private static async Task<int> PauseAsync(string[] args, CliEnv env, string type, CancellationToken ct)
    {
        if (!env.IsInteractive()) return Refuse(env);
        if (Parse(args, [], []) is not { Pos.Count: <= 1 } p) return Fail(env, $"usage: dcw {type} [target]", 2);
        var target = p.Pos.Count == 1 ? p.Pos[0] : null;
        if (target is not null && !TargetRx().IsMatch(target)) return Fail(env, "The target must be *, a person, or person/slot.", 2);
        var secrets = ResolveRoom(env, out var error);
        if (secrets is null) return Fail(env, error!, 1);
        target ??= secrets.Name;
        return await PostAsync(env, secrets,
            _ => (new RoomEvent { T = type, Target = target }, $"{(type == EventTypes.Pause ? "Paused" : "Resumed")} {target}."), ct);
    }

    private static int Rooms(CliEnv env)
    {
        var rooms = SecretStore.All(env.ConfigDir);
        if (rooms.Count == 0)
        {
            env.Out.WriteLine("No rooms joined.");
            return 0;
        }
        foreach (var r in rooms)
            env.Out.WriteLine($"{r.RoomName}  {r.Server.GetLeftPart(UriPartial.Authority)}  {r.RoomId:D}  as {r.Name}");
        return 0;
    }

    private static Task<int> InviteAsync(string[] args, CliEnv env)
    {
        if (Parse(args, [], ["--print"]) is not { Pos.Count: 0 } p) return Task.FromResult(Fail(env, "usage: dcw invite [--print]", 2));
        var print = p.Opts.ContainsKey("--print");
        if (print && !env.IsInteractive()) return Task.FromResult(Refuse(env));
        var secrets = ResolveRoom(env, out var error);
        if (secrets is null) return Task.FromResult(Fail(env, error!, 1));
        var message = InviteMessage(secrets);
        if (print)
        {
            env.Out.Write(message);
            return Task.FromResult(0);
        }
        if (!env.CopyToClipboard(message))
            return Task.FromResult(Fail(env, "No clipboard available. Run `dcw invite --print` in a terminal.", 1));
        env.Out.WriteLine($"Invite for \"{secrets.RoomName}\" copied to the clipboard. Send the password separately.");
        return Task.FromResult(0);
    }

    private static string InviteMessage(RoomSecrets secrets)
    {
        var link = new InviteLink(secrets.Server, secrets.RoomId, secrets.RoomSecret).ToString();
        var version = (typeof(Commands).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0").Split('+')[0];
        return string.Join('\n',
            $"Join the dotcowork room \"{secrets.RoomName}\":",
            "  cd <your clone of the project>",
            $"  npx dotcowork@{version} join '{link}'",
            "I'll send the room password separately.") + "\n";
    }

    private static Task<int> LeaveAsync(string[] args, CliEnv env)
    {
        if (Parse(args, [], []) is not { Pos.Count: <= 1 } p) return Task.FromResult(Fail(env, "usage: dcw leave [roomId]", 2));
        Guid roomId;
        if (p.Pos.Count == 1)
        {
            if (!Guid.TryParse(p.Pos[0], out roomId)) return Task.FromResult(Fail(env, "Invalid room id.", 2));
        }
        else if (ProjectBinding.Find(env.Cwd, env.ProjectDir) is { } binding)
        {
            roomId = binding.RoomId;
        }
        else
        {
            return Task.FromResult(Fail(env, "No room is bound to this directory. Give a room id (see `dcw rooms`).", 1));
        }
        var secrets = SecretStore.Load(roomId, env.ConfigDir);
        if (!env.Confirm($"Leave room \"{secrets?.RoomName ?? roomId.ToString("D")}\" ({roomId:D})? This deletes its local secrets and the project binding."))
            return Task.FromResult(Fail(env, "Aborted.", 1));
        SecretStore.Delete(roomId, env.ConfigDir);
        ProjectBinding.Remove(env.Cwd, env.ProjectDir, roomId);
        if (Directory.Exists(env.CacheDir(roomId))) Directory.Delete(env.CacheDir(roomId), true);
        env.Out.WriteLine("Left the room.");
        return Task.FromResult(0);
    }

    internal static async Task<(int Code, string Output)?> RunClaudeAsync(string[] args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo("claude") { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        try
        {
            using var p = Process.Start(psi);
            if (p is null) return null;
            p.StandardInput.Close();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(ProcessTimeout);
            var stdout = p.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = p.StandardError.ReadToEndAsync(timeout.Token);
            try
            {
                await p.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                p.Kill(true);
                throw;
            }
            return (p.ExitCode, await stdout + await stderr);
        }
        catch (Win32Exception)
        {
            return null;
        }
    }
}
