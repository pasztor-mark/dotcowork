using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Dwa.Client.Cli;
using Dwa.Client.Engine;
using Dwa.Client.Local;
using Dwa.Client.Net;
using Dwa.Protocol.Crypto;

namespace Dwa.Client.Ui;

internal static class UiCommand
{
    private static readonly TimeSpan CatchUp = TimeSpan.FromSeconds(15);

    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Any(a => a != "--no-open"))
        {
            Console.Error.WriteLine("usage: dcw ui [--no-open]");
            return 2;
        }
        var noOpen = args.Contains("--no-open");
        var cwd = Environment.CurrentDirectory;
        using var cts = new CancellationTokenSource();
        var signals = new List<PosixSignalRegistration>();
        foreach (var signal in new[] { PosixSignal.SIGINT, PosixSignal.SIGTERM, PosixSignal.SIGHUP })
        {
            try
            {
                signals.Add(PosixSignalRegistration.Create(signal, ctx =>
                {
                    if (cts.IsCancellationRequested)
                    {
                        ctx.Cancel = false;
                        return;
                    }
                    ctx.Cancel = true;
                    cts.Cancel();
                }));
            }
            catch (Exception e) when (e is PlatformNotSupportedException or InvalidOperationException)
            {
            }
        }

        UiServer? server = null;
        IRoomSession? session = null;
        try
        {
            var binding = ProjectBinding.Find(cwd, Environment.GetEnvironmentVariable("CLAUDE_PROJECT_DIR"));
            if (binding is not null && SecretStore.Load(binding.RoomId) is { } secrets)
                session = await StartAsync(secrets, cts.Token);
            server = await UiServer.StartAsync(session, (link, password, name, ct) => JoinAsync(cwd, link, password, name, ct), null, cts.Token);
            if (noOpen)
            {
#if DEBUG
                if (Environment.GetEnvironmentVariable("DWA_UI_TEST") == "1") Console.Error.WriteLine($"DWA_UI_TOKEN={server.Token}");
#endif
            }
            else if (!Open(server.Url))
            {
                Console.Error.WriteLine("dcw ui: could not open a browser");
            }
            Console.WriteLine($"UI opened on 127.0.0.1:{server.Port}");
            try
            {
                await Task.Delay(Timeout.Infinite, cts.Token);
            }
            catch (OperationCanceledException)
            {
            }
            return 0;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Console.Error.WriteLine($"dcw ui: {e.GetType().Name}: {e.Message}");
            return 1;
        }
        finally
        {
            if (server is not null)
            {
                session = server.Session;
                await server.DisposeAsync();
            }
            if (session is IAsyncDisposable d) await d.DisposeAsync();
            foreach (var s in signals) s.Dispose();
        }
    }

    internal static async Task<IRoomSession> StartAsync(RoomSecrets secrets, CancellationToken ct)
    {
        var session = await RoomSession.StartAsync(secrets, true, ct);
        try
        {
            await session.CaughtUp.WaitAsync(CatchUp, ct);
            return session;
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }
    }

    internal sealed record JoinSteps(
        Func<Guid, RoomSecrets?> Load,
        Func<InviteLink, string, string, CancellationToken, Task<RoomSecrets>> Join,
        Action<ProjectBinding> Bind,
        Func<RoomSecrets, CancellationToken, Task<IRoomSession>> Start);

    internal static async Task<IRoomSession> JoinAsync(InviteLink link, string password, string name, JoinSteps steps, CancellationToken ct)
    {
        var secrets = steps.Load(link.RoomId) ?? await steps.Join(link, password, name, ct);
        steps.Bind(new ProjectBinding(link.Server, link.RoomId));
        return await steps.Start(secrets, ct);
    }

    private static Task<IRoomSession> JoinAsync(string cwd, InviteLink link, string password, string name, CancellationToken ct) =>
        JoinAsync(link, password, name, new JoinSteps(
            SecretStore.Load,
            JoinFlow.JoinAsync,
            binding => ProjectBinding.Write(RepoRoot(cwd), binding),
            StartAsync), ct);

    private static string RepoRoot(string cwd) => Onboarding.GitRoot(cwd) ?? cwd;

    private static bool Open(string url)
    {
        var psi = OperatingSystem.IsMacOS() ? new ProcessStartInfo("open")
            : OperatingSystem.IsWindows() ? new ProcessStartInfo("cmd")
            : new ProcessStartInfo("xdg-open");
        if (OperatingSystem.IsWindows())
        {
            psi.ArgumentList.Add("/c");
            psi.ArgumentList.Add("start");
            psi.ArgumentList.Add("");
        }
        psi.ArgumentList.Add(url);
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        try
        {
            using var p = Process.Start(psi);
            return p is not null;
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }
}
