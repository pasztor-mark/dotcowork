using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using Dwa.Client.Hooks;
using Dwa.Client.Ipc;
using Microsoft.Extensions.Time.Testing;

namespace Dwa.Tests;

public sealed class IpcTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dwa" + Guid.NewGuid().ToString("N")[..8]);
    private readonly FakeTimeProvider _time = new();

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private string SockPath => Path.Combine(_dir, "run", "1.sock");

    private HookDecider NewDecider() => new(new FakeRoomSession(_time), new FakeGit(), _time, "/cfg");

    private static byte[] Line(string json) => Encoding.UTF8.GetBytes(json);

    private static async Task<HookResult?> Send(string path, string json, TimeSpan? timeout = null) =>
        await SocketClient.SendAsync(path, Line(json), timeout ?? TimeSpan.FromSeconds(5));

    [Fact]
    public void Ancestors_FirstIsParent()
    {
        var expected = int.Parse(OperatingSystem.IsWindows() ? ParentViaChild() : Ps(Environment.ProcessId));
        var list = ProcessTree.Ancestors(Environment.ProcessId);
        Assert.NotEmpty(list);
        Assert.Equal(expected, list[0]);
        Assert.Equal(expected, ProcessTree.ParentOf(Environment.ProcessId));
    }

    [Fact]
    public void NameOf_OwnProcess_IsKnown()
    {
        var name = ProcessTree.NameOf(Environment.ProcessId);
        Assert.False(string.IsNullOrEmpty(name));
        Assert.False(ProcessTree.IsShell(name));
    }

    [Theory]
    [InlineData("sh", true)]
    [InlineData("bash.exe", true)]
    [InlineData("BASH.EXE", true)]
    [InlineData("dash", true)]
    [InlineData("zsh", true)]
    [InlineData("cmd.exe", true)]
    [InlineData("pwsh", true)]
    [InlineData("powershell.exe", true)]
    [InlineData("claude", false)]
    [InlineData("node.exe", false)]
    [InlineData(null, false)]
    public void IsShell_KnownShellNames(string? name, bool expected) => Assert.Equal(expected, ProcessTree.IsShell(name));

    [Fact]
    public void FirstNonShell_SkipsShellParents()
    {
        var names = new Dictionary<int, string?> { [10] = "sh.exe", [11] = "bash", [12] = "claude.exe", [13] = "explorer.exe" };
        Assert.Equal(12, ProcessTree.FirstNonShell([10, 11, 12, 13], pid => names[pid]));
        Assert.Equal(12, ProcessTree.FirstNonShell([12, 13], pid => names[pid]));
        Assert.Equal(10, ProcessTree.FirstNonShell([10, 11], pid => names[pid]));
        Assert.Null(ProcessTree.FirstNonShell([], pid => names[pid]));
    }

    private static string Ps(int pid)
    {
        using var p = Process.Start(new ProcessStartInfo("ps", $"-o ppid= -p {pid}") { RedirectStandardOutput = true })!;
        var text = p.StandardOutput.ReadToEnd().Trim();
        p.WaitForExit();
        return text;
    }

    private static string ParentViaChild()
    {
        using var child = Process.Start(new ProcessStartInfo("cmd", "/c ping -n 3 127.0.0.1") { RedirectStandardOutput = true })!;
        try { return ProcessTree.ParentOf(child.Id)?.ToString() ?? "-1"; }
        finally { child.Kill(); }
    }

    [Fact]
    public void Ancestors_Terminates()
    {
        var list = ProcessTree.Ancestors(Environment.ProcessId);
        Assert.InRange(list.Count, 1, 32);
        Assert.Equal(list.Count, list.Distinct().Count());
        Assert.All(list, p => Assert.True(p > 1));
        Assert.True(ProcessTree.Ancestors(Environment.ProcessId, 1).Count <= 1);
        Assert.Empty(ProcessTree.Ancestors(1));
    }

    [Fact]
    public async Task Relay_RoundTrip_Under30ms()
    {
        using var cts = new CancellationTokenSource();
        var server = new SocketServer(SockPath, NewDecider());
        var run = server.RunAsync(cts.Token);
        await WaitForSocket(SockPath);
        var req = """{"op":"hook","input":{"hook_event_name":"UserPromptSubmit","cwd":"/x"}}""";
        for (var i = 0; i < 5; i++) Assert.Equal(0, (await Send(SockPath, req))!.ExitCode);
        var times = new List<double>();
        for (var i = 0; i < 50; i++)
        {
            var t = Stopwatch.GetTimestamp();
            var r = await Send(SockPath, req);
            times.Add(Stopwatch.GetElapsedTime(t).TotalMilliseconds);
            Assert.Equal(0, r!.ExitCode);
        }
        times.Sort();
        var p95 = times[(int)Math.Ceiling(times.Count * 0.95) - 1];
        Assert.True(p95 < 30, $"p95 {p95:0.00} ms");
        cts.Cancel();
        await run;
    }

    [Fact]
    public async Task Relay_Status_ReturnsLine()
    {
        using var cts = new CancellationTokenSource();
        var run = new SocketServer(SockPath, NewDecider()).RunAsync(cts.Token);
        await WaitForSocket(SockPath);
        var r = await Send(SockPath, """{"op":"status","input":{"model":{}}}""");
        Assert.Equal(0, r!.ExitCode);
        Assert.Contains("hackroom", r.Stdout);
        cts.Cancel();
        await run;
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"op":"nope"}""")]
    [InlineData("""{"op":"hook"}""")]
    [InlineData("""{"op":"hook","input":[1]}""")]
    public async Task Relay_Malformed_ExitsZero(string request)
    {
        using var cts = new CancellationTokenSource();
        var run = new SocketServer(SockPath, NewDecider()).RunAsync(cts.Token);
        await WaitForSocket(SockPath);
        var r = await Send(SockPath, request);
        Assert.Equal(0, r!.ExitCode);
        Assert.Null(r.Stdout);
        cts.Cancel();
        await run;
    }

    [Fact]
    public async Task Relay_Wait_CancelledWhenClientDisconnects()
    {
        using var cts = new CancellationTokenSource();
        var run = new SocketServer(SockPath, NewDecider()).RunAsync(cts.Token);
        await WaitForSocket(SockPath);
        var r = await Send(SockPath, """{"op":"wait"}""", TimeSpan.FromMilliseconds(200));
        Assert.Null(r);
        cts.Cancel();
        await run;
    }

    [Fact]
    public async Task Relay_StaleSocketFile_Recovered()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SockPath)!);
        File.WriteAllText(SockPath, "stale");
        Assert.True(File.Exists(SockPath));
        using var cts = new CancellationTokenSource();
        var run = new SocketServer(SockPath, NewDecider()).RunAsync(cts.Token);
        await WaitForSocket(SockPath, true);
        var r = await Send(SockPath, """{"op":"hook","input":{"hook_event_name":"Stop"}}""");
        Assert.NotNull(r);
        cts.Cancel();
        await run;
        Assert.False(File.Exists(SockPath));
    }

    [Fact]
    public async Task Server_RefusesLiveSocket()
    {
        using var cts = new CancellationTokenSource();
        var run = new SocketServer(SockPath, NewDecider()).RunAsync(cts.Token);
        await WaitForSocket(SockPath, true);
        await Assert.ThrowsAsync<IOException>(() => new SocketServer(SockPath, NewDecider()).RunAsync(CancellationToken.None));
        cts.Cancel();
        await run;
    }

    [Fact]
    public async Task Server_SocketIsPrivate()
    {
        if (OperatingSystem.IsWindows()) return;
        using var cts = new CancellationTokenSource();
        var run = new SocketServer(SockPath, NewDecider()).RunAsync(cts.Token);
        await WaitForSocket(SockPath, true);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(SockPath));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(Path.GetDirectoryName(SockPath)!));
        cts.Cancel();
        await run;
    }

    [Fact]
    public async Task Client_NoServer_ReturnsNull()
    {
        Assert.Null(await Send(Path.Combine(_dir, "none.sock"), "{}"));
    }

    private static string? PublishedExe()
    {
        var exe = Path.Combine(Environment.GetEnvironmentVariable("DWA_PUBLISHED_DIR") is { Length: > 0 } d ? d : "/tmp/dwa-out", OperatingSystem.IsWindows() ? "dwa.exe" : "dwa");
        return File.Exists(exe) ? exe : null;
    }

    private const string MissingBinary = "published binary missing: run `dotnet publish src/Dwa.Client -c Release -o /tmp/dwa-out`";

    private async Task<(int Exit, string Stdout)> RunDwa(string exe, string args, string stdin)
    {
        Directory.CreateDirectory(_dir);
        var psi = new ProcessStartInfo(exe, args)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.Environment["XDG_RUNTIME_DIR"] = _dir;
        psi.Environment["LOCALAPPDATA"] = _dir;
        using var p = Process.Start(psi)!;
        await p.StandardInput.WriteAsync(stdin);
        p.StandardInput.Close();
        var stdout = await p.StandardOutput.ReadToEndAsync();
        await p.WaitForExitAsync();
        return (p.ExitCode, stdout);
    }

    [Fact]
    public async Task Relay_NoSocket_ExitsZeroSilently()
    {
        if (PublishedExe() is not { } exe) { Assert.Skip(MissingBinary); return; }
        var (exit, stdout) = await RunDwa(exe, "hook PreToolUse", """{"hook_event_name":"PreToolUse","tool_name":"Edit","cwd":"/x"}""");
        Assert.Equal(0, exit);
        Assert.Equal("", stdout);
    }

    [Fact]
    public async Task Relay_PublishedBinary_FindsAncestorSocket()
    {
        if (PublishedExe() is not { } exe) { Assert.Skip(MissingBinary); return; }
        var path = Path.Combine(_dir, "dwa", $"{Environment.ProcessId}.sock");
        using var cts = new CancellationTokenSource();
        var run = new SocketServer(path, NewDecider()).RunAsync(cts.Token);
        await WaitForSocket(path, true);
        var (exit, stdout) = await RunDwa(exe, "status", """{"model":{}}""");
        Assert.Equal(0, exit);
        Assert.Contains("hackroom", stdout);
        cts.Cancel();
        await run;
    }

    private static async Task WaitForSocket(string path, bool connectable = false)
    {
        for (var i = 0; i < 200; i++)
        {
            if (File.Exists(path))
            {
                if (!connectable) return;
                try
                {
                    using var s = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                    await s.ConnectAsync(new UnixDomainSocketEndPoint(path));
                    return;
                }
                catch (SocketException) { }
            }
            await Task.Delay(10);
        }
        throw new TimeoutException("server did not start");
    }
}
