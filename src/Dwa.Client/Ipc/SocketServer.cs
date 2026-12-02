using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Dwa.Client.Hooks;
using Dwa.Client.Local;

namespace Dwa.Client.Ipc;

public interface IHookHandler
{
    Task<HookResult> DecideAsync(HookInput input, CancellationToken ct);
    Task<HookResult> WaitForWorkAsync(CancellationToken ct);
    Task<string> OnStatusAsync(JsonElement statusInput, CancellationToken ct);
}

public sealed class SocketServer(string path, IHookHandler decider)
{
    private const int MaxRequestBytes = 4 * 1024 * 1024;
    private const UnixFileMode File0600 = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    public async Task RunAsync(CancellationToken ct)
    {
        DwaPaths.EnsurePrivateDir(Path.GetDirectoryName(Path.GetFullPath(path))!);
        await RemoveStaleAsync();
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(path));
        try
        {
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, File0600);
            listener.Listen(64);
            while (!ct.IsCancellationRequested)
            {
                Socket conn;
                try { conn = await listener.AcceptAsync(ct); }
                catch (OperationCanceledException) { break; }
                catch (SocketException) { continue; }
                _ = Task.Run(() => HandleAsync(conn, ct), CancellationToken.None);
            }
        }
        finally
        {
            try { File.Delete(path); } catch (IOException) { }
        }
    }

    private async Task RemoveStaleAsync()
    {
        if (!File.Exists(path)) return;
        using var probe = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        try
        {
            await probe.ConnectAsync(new UnixDomainSocketEndPoint(path), cts.Token);
        }
        catch (Exception e) when (e is SocketException or OperationCanceledException)
        {
            File.Delete(path);
            return;
        }
        throw new IOException($"Socket '{path}' is already served by another process.");
    }

    private async Task HandleAsync(Socket conn, CancellationToken serverCt)
    {
        using (conn)
        {
            try
            {
                var line = await ReadLineAsync(conn, serverCt);
                if (line is null) return;
                using var disconnect = CancellationTokenSource.CreateLinkedTokenSource(serverCt);
                _ = WatchDisconnectAsync(conn, disconnect);
                var response = await ProcessAsync(line, disconnect.Token);
                var bytes = JsonSerializer.SerializeToUtf8Bytes(response, IpcJson.Default.IpcResponse);
                Array.Resize(ref bytes, bytes.Length + 1);
                bytes[^1] = (byte)'\n';
                await conn.SendAsync(bytes, SocketFlags.None, serverCt);
            }
            catch (Exception)
            {
            }
        }
    }

    private static async Task WatchDisconnectAsync(Socket conn, CancellationTokenSource cts)
    {
        try
        {
            if (await conn.ReceiveAsync(new byte[1], SocketFlags.None) == 0) await cts.CancelAsync();
        }
        catch (Exception)
        {
        }
    }

    private static async Task<byte[]?> ReadLineAsync(Socket conn, CancellationToken ct)
    {
        var buf = new byte[8192];
        var len = 0;
        while (true)
        {
            if (len == buf.Length)
            {
                if (len >= MaxRequestBytes) return null;
                Array.Resize(ref buf, len * 2);
            }
            var n = await conn.ReceiveAsync(buf.AsMemory(len), SocketFlags.None, ct);
            if (n == 0) return null;
            var nl = Array.IndexOf(buf, (byte)'\n', len, n);
            len += n;
            if (nl >= 0) return buf[..nl];
        }
    }

    private async Task<IpcResponse> ProcessAsync(byte[] line, CancellationToken ct)
    {
        var none = new IpcResponse(0);
        IpcRequest? req;
        try { req = JsonSerializer.Deserialize(line, IpcJson.Default.IpcRequest); }
        catch (JsonException) { return none; }
        if (req is null) return none;
        try
        {
            switch (req.Op)
            {
                case "wait":
                    return ToResponse(await decider.WaitForWorkAsync(ct));
                case "status" when req.Input is { } status:
                    return new IpcResponse(0, await decider.OnStatusAsync(status, ct));
                case "hook" when req.Input is { ValueKind: JsonValueKind.Object } raw:
                    return await HookAsync(raw, ct);
                default:
                    return none;
            }
        }
        catch (Exception)
        {
            return none;
        }
    }

    private async Task<IpcResponse> HookAsync(JsonElement raw, CancellationToken ct)
    {
        HookInput input;
        try { input = HookInput.Parse(Encoding.UTF8.GetBytes(raw.GetRawText())); }
        catch (JsonException) { return new IpcResponse(0); }
        try
        {
            return ToResponse(await decider.DecideAsync(input, ct));
        }
        catch (Exception)
        {
            return input.Event == "PreToolUse" && HookDecider.IsEdit(input.ToolName)
                ? ToResponse(HookResult.Deny(HookDecider.Unreachable))
                : new IpcResponse(0);
        }
    }

    private static IpcResponse ToResponse(HookResult r) => new(r.ExitCode, r.Stdout, r.Stderr);
}
