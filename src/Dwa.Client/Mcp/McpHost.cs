using System.Runtime.InteropServices;
using System.Text.Json;
using Dwa.Client.Engine;
using Dwa.Client.Git;
using Dwa.Client.Hooks;
using Dwa.Client.Ipc;
using Dwa.Client.Local;
using Dwa.Protocol.Fold;

namespace Dwa.Client.Mcp;

internal sealed class SwitchableHandler : IHookHandler
{
    private volatile IHookHandler? _inner;

    public IHookHandler? Inner
    {
        get => _inner;
        set => _inner = value;
    }

    public Task<HookResult> DecideAsync(HookInput input, CancellationToken ct) =>
        _inner is { } h
            ? h.DecideAsync(input, ct)
            : Task.FromResult(input.Event == "PreToolUse" && HookDecider.IsEdit(input.ToolName)
                ? HookResult.Deny(HookDecider.Unreachable)
                : HookResult.None);

    public Task<HookResult> WaitForWorkAsync(CancellationToken ct) =>
        _inner is { } h ? h.WaitForWorkAsync(ct) : Task.FromResult(HookResult.None);

    public Task<string> OnStatusAsync(JsonElement statusInput, CancellationToken ct) =>
        _inner is { } h ? h.OnStatusAsync(statusInput, ct) : Task.FromResult("◆ dw-agents · room unreachable");
}

internal sealed class RoomHolder
{
    private McpRoom? _value;

    public McpRoom? Value
    {
        get => Volatile.Read(ref _value);
        set => Volatile.Write(ref _value, value);
    }
}

internal static class McpHost
{
    private static readonly TimeSpan EngineRetry = TimeSpan.FromSeconds(10);

    public static async Task<int> RunAsync()
    {
        var err = Console.Error;
        var cwd = Environment.CurrentDirectory;
        var binding = ProjectBinding.Find(cwd, Environment.GetEnvironmentVariable("CLAUDE_PROJECT_DIR"));
        var secrets = binding is null ? null : SecretStore.Load(binding.RoomId);
        var stdin = Console.OpenStandardInput();
        var stdout = Console.OpenStandardOutput();
        using var cts = new CancellationTokenSource();
        var signals = Signals(cts);
        try
        {
            if (secrets is null)
            {
                err.WriteLine("dwa mcp: not in a room (no project binding or no secrets for it)");
                await new McpServer(null, cwd).RunAsync(stdin, stdout, err, cts.Token);
                return 0;
            }

            var handler = new SwitchableHandler();
            Task socket = Task.CompletedTask;
            if (ProcessTree.ClaudePid(Environment.ProcessId) is { } claudePid)
                socket = Task.Run(() => ServeSocketAsync(claudePid, handler, err, cts.Token));
            else
                err.WriteLine("dwa mcp: parent process unknown; hooks cannot reach this engine");

            using var keepAwake = new KeepAwake();
            var current = new RoomHolder();
            var engine = Task.Run(() => EngineAsync(secrets, handler, room => current.Value = room, keepAwake, err, cts.Token));
            try
            {
                await new McpServer(() => current.Value, cwd).RunAsync(stdin, stdout, err, cts.Token);
            }
            finally
            {
                await cts.CancelAsync();
                keepAwake.Set(false);
                if (await engine is { } session) await session.DisposeAsync();
                await socket;
            }
            return 0;
        }
        finally
        {
            foreach (var s in signals) s.Dispose();
        }
    }

    private static List<PosixSignalRegistration> Signals(CancellationTokenSource cts)
    {
        var list = new List<PosixSignalRegistration>();
        foreach (var signal in new[] { PosixSignal.SIGINT, PosixSignal.SIGTERM, PosixSignal.SIGHUP })
        {
            try
            {
                list.Add(PosixSignalRegistration.Create(signal, ctx =>
                {
                    ctx.Cancel = true;
                    cts.Cancel();
                }));
            }
            catch (Exception e) when (e is PlatformNotSupportedException or InvalidOperationException)
            {
            }
        }
        return list;
    }

    private static async Task ServeSocketAsync(int claudePid, IHookHandler handler, TextWriter err, CancellationToken ct)
    {
        try
        {
            await new SocketServer(DwaPaths.SocketPath(claudePid), handler).RunAsync(ct);
        }
        catch (Exception e)
        {
            err.WriteLine($"dwa mcp: hook socket unavailable: {e.GetType().Name}: {e.Message}");
        }
    }

    private static async Task<RoomSession?> EngineAsync(RoomSecrets secrets, SwitchableHandler handler, Action<McpRoom> publish, KeepAwake keepAwake, TextWriter err, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            RoomSession? session = null;
            try
            {
                session = await RoomSession.StartAsync(secrets, false, ct);
                await session.CaughtUp.WaitAsync(ct);
                var decider = new HookDecider(session, new GitProbe(), TimeProvider.System);
                handler.Inner = decider;
                publish(new McpRoom(session, decider));
                session.Changed += () => Evaluate(session, keepAwake);
                Evaluate(session, keepAwake);
                return session;
            }
            catch (Exception e)
            {
                if (session is not null) await session.DisposeAsync();
                if (ct.IsCancellationRequested) return null;
                err.WriteLine($"dwa mcp: room unreachable ({e.GetType().Name}: {e.Message}); retrying in {EngineRetry.TotalSeconds:0} s");
                try { await Task.Delay(EngineRetry, ct); }
                catch (OperationCanceledException) { return null; }
            }
        }
        return null;
    }

    private static void Evaluate(IRoomSession session, KeepAwake keepAwake)
    {
        bool needed;
        lock (session.SyncRoot)
        {
            var st = session.State;
            var self = session.Self;
            needed = Scheduler.CurrentTask(st, self) is not null
                || (Scheduler.EffectivePause(st, self) is { } p && st.PauseDetails.TryGetValue(p.Target, out var d) && d.Reason == "usage");
        }
        keepAwake.Set(needed);
    }
}
