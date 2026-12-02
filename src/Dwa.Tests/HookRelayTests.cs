using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Dwa.Client;
using Dwa.Client.Hooks;
using Dwa.Client.Ipc;
using Dwa.Client.Local;
using Dwa.Client.Mcp;
using Microsoft.Extensions.Time.Testing;

namespace Dwa.Tests;

public sealed class HookRelayTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dwr" + Guid.NewGuid().ToString("N")[..8]);

    public HookRelayTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private static byte[] Line(string json) => Encoding.UTF8.GetBytes(json);

    private string SockPath => Path.Combine(_dir, "s.sock");

    [Fact]
    public async Task SendDetailed_RefusedConnection_IsConnectFailure()
    {
        using var bound = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        bound.Bind(new UnixDomainSocketEndPoint(SockPath));
        Assert.True(File.Exists(SockPath));
        var reply = await SocketClient.SendDetailedAsync(SockPath, Line("{}"), TimeSpan.FromSeconds(2));
        Assert.Null(reply.Result);
        Assert.True(reply.ConnectFailed);
    }

    [Fact]
    public async Task SendDetailed_MissingFile_IsConnectFailure()
    {
        var reply = await SocketClient.SendDetailedAsync(SockPath, Line("{}"), TimeSpan.FromSeconds(2));
        Assert.Null(reply.Result);
        Assert.True(reply.ConnectFailed);
    }

    [Fact]
    public async Task SendDetailed_TimeoutMidRequest_IsNotConnectFailure()
    {
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(SockPath));
        listener.Listen(4);
        var reply = await SocketClient.SendDetailedAsync(SockPath, Line("{}"), TimeSpan.FromMilliseconds(300));
        Assert.Null(reply.Result);
        Assert.False(reply.ConnectFailed);
    }

    [Fact]
    public async Task SendDetailed_Success_ReturnsResult()
    {
        var time = new FakeTimeProvider();
        var decider = new HookDecider(new FakeRoomSession(time), new FakeGit(), time, "/cfg");
        using var cts = new CancellationTokenSource();
        var run = new SocketServer(SockPath, decider).RunAsync(cts.Token);
        for (var i = 0; i < 100 && !File.Exists(SockPath); i++) await Task.Delay(20);
        var reply = await SocketClient.SendDetailedAsync(SockPath,
            Line("""{"op":"hook","input":{"hook_event_name":"UserPromptSubmit","cwd":"/x"}}"""), TimeSpan.FromSeconds(5));
        Assert.NotNull(reply.Result);
        Assert.False(reply.ConnectFailed);
        await cts.CancelAsync();
        await run;
    }

    [Fact]
    public void EditFallback_RefusedAndBound_Denies()
    {
        ProjectBinding.Write(_dir, new ProjectBinding(new Uri("https://join.example"), Guid.NewGuid()));
        var result = Dwa.Client.Program.EditFallback(true, _dir, null);
        Assert.NotNull(result);
        using var doc = JsonDocument.Parse(result.Stdout!);
        Assert.Equal("deny", doc.RootElement.GetProperty("hookSpecificOutput").GetProperty("permissionDecision").GetString());
        Assert.Equal("room unreachable, retry", doc.RootElement.GetProperty("hookSpecificOutput").GetProperty("permissionDecisionReason").GetString());
    }

    [Fact]
    public void EditFallback_BoundViaClaudeProjectDir_Denies()
    {
        var project = Path.Combine(_dir, "proj");
        var elsewhere = Path.Combine(_dir, "else");
        Directory.CreateDirectory(project);
        Directory.CreateDirectory(elsewhere);
        ProjectBinding.Write(project, new ProjectBinding(new Uri("https://join.example"), Guid.NewGuid()));
        Assert.NotNull(Dwa.Client.Program.EditFallback(true, elsewhere, project));
    }

    [Fact]
    public void EditFallback_RefusedAndUnbound_ExitsSilently()
    {
        var bare = Path.Combine(_dir, "bare");
        Directory.CreateDirectory(bare);
        Assert.Null(Dwa.Client.Program.EditFallback(true, bare, null));
    }

    [Fact]
    public void EditFallback_NotConnectFailure_DeniesEvenWhenUnbound()
    {
        var bare = Path.Combine(_dir, "bare");
        Directory.CreateDirectory(bare);
        Assert.NotNull(Dwa.Client.Program.EditFallback(false, bare, null));
    }

    private static RoomSecrets SecretsFor(Guid id) =>
        new(new Uri("https://join.example/"), id, "r", new byte[32], new byte[32], "mark", "c2VjcmV0");

    [Fact]
    public void NoSocket_BoundWithSecrets_DeniesWithMcpHint()
    {
        var id = Guid.NewGuid();
        var config = Path.Combine(_dir, "cfg");
        SecretStore.Save(SecretsFor(id), config);
        ProjectBinding.Write(_dir, new ProjectBinding(new Uri("https://join.example"), id));
        var result = Dwa.Client.Program.NoSocketFallback(_dir, null, config);
        Assert.NotNull(result);
        using var doc = JsonDocument.Parse(result.Stdout!);
        Assert.Equal("deny", doc.RootElement.GetProperty("hookSpecificOutput").GetProperty("permissionDecision").GetString());
        Assert.Equal("room unreachable, retry (is the dotcowork MCP server running? /mcp)",
            doc.RootElement.GetProperty("hookSpecificOutput").GetProperty("permissionDecisionReason").GetString());
    }

    [Fact]
    public void NoSocket_BoundWithoutSecrets_Silent()
    {
        ProjectBinding.Write(_dir, new ProjectBinding(new Uri("https://join.example"), Guid.NewGuid()));
        Assert.Null(Dwa.Client.Program.NoSocketFallback(_dir, null, Path.Combine(_dir, "cfg")));
    }

    [Fact]
    public void NoSocket_Unbound_Silent()
    {
        var bare = Path.Combine(_dir, "bare");
        Directory.CreateDirectory(bare);
        Assert.Null(Dwa.Client.Program.NoSocketFallback(bare, null, Path.Combine(_dir, "cfg")));
    }

    [Fact]
    public void RelayTimeout_StopGetsFourteenSeconds()
    {
        Assert.Equal(TimeSpan.FromSeconds(14), Dwa.Client.Program.RelayTimeout("Stop"));
        Assert.Equal(TimeSpan.FromSeconds(5), Dwa.Client.Program.RelayTimeout("PreToolUse"));
        Assert.Equal(TimeSpan.FromSeconds(5), Dwa.Client.Program.RelayTimeout(null));
    }

    [Fact]
    public async Task Switchable_UnreachableUntilEngineAttached()
    {
        var time = new FakeTimeProvider();
        var handler = new SwitchableHandler();
        var edit = new HookInput("PreToolUse", "/repo", "s", "Edit", JsonDocument.Parse("""{"file_path":"/repo/a.ts"}""").RootElement.Clone(), false);
        var read = new HookInput("PreToolUse", "/repo", "s", "Read", null, false);
        var denied = await handler.DecideAsync(edit, CancellationToken.None);
        Assert.Contains("room unreachable, retry", denied.Stdout);
        Assert.Equal(HookResult.None, await handler.DecideAsync(read, CancellationToken.None));
        Assert.Equal(HookResult.None, await handler.DecideAsync(new HookInput("Stop", "/repo", "s", null, null, false), CancellationToken.None));
        Assert.Equal(HookResult.None, await handler.WaitForWorkAsync(CancellationToken.None));
        Assert.Contains("unreachable", await handler.OnStatusAsync(JsonDocument.Parse("{}").RootElement, CancellationToken.None));

        var room = new FakeRoomSession(time);
        handler.Inner = new HookDecider(room, new FakeGit(), time, "/cfg");
        var after = await handler.OnStatusAsync(JsonDocument.Parse("{}").RootElement, CancellationToken.None);
        Assert.Contains("hackroom", after);
    }
}
