using System.Net.Sockets;
using System.Text.Json;
using Dwa.Client.Hooks;
using Dwa.Client.Local;

namespace Dwa.Client.Ipc;

public readonly record struct SocketReply(HookResult? Result, bool ConnectFailed);

public static class SocketClient
{
    public static async Task<HookResult?> SendAsync(string socketPath, ReadOnlyMemory<byte> requestLine, TimeSpan timeout) =>
        (await SendDetailedAsync(socketPath, requestLine, timeout)).Result;

    public static async Task<SocketReply> SendDetailedAsync(string socketPath, ReadOnlyMemory<byte> requestLine, TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), cts.Token);
            }
            catch (SocketException)
            {
                return new SocketReply(null, true);
            }
            var request = new byte[requestLine.Length + 1];
            requestLine.CopyTo(request);
            request[^1] = (byte)'\n';
            await socket.SendAsync(request, SocketFlags.None, cts.Token);
            var buf = new byte[4096];
            var len = 0;
            while (true)
            {
                if (len == buf.Length) Array.Resize(ref buf, len * 2);
                var n = await socket.ReceiveAsync(buf.AsMemory(len), SocketFlags.None, cts.Token);
                if (n == 0) return new SocketReply(null, false);
                var nl = Array.IndexOf(buf, (byte)'\n', len, n);
                len += n;
                if (nl < 0) continue;
                var r = JsonSerializer.Deserialize(buf.AsSpan(0, nl), IpcJson.Default.IpcResponse);
                return new SocketReply(r is null ? null : new HookResult(r.Exit, r.Stdout, r.Stderr), false);
            }
        }
        catch (Exception e) when (e is SocketException or OperationCanceledException or JsonException or IOException or ObjectDisposedException)
        {
            return new SocketReply(null, false);
        }
    }

    public static string? FindSocket()
    {
        try
        {
            foreach (var pid in ProcessTree.Ancestors(Environment.ProcessId))
            {
                var path = DwaPaths.SocketPath(pid);
                if (File.Exists(path)) return path;
            }
        }
        catch (InvalidOperationException)
        {
        }
        return null;
    }
}
