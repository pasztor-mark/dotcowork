using System.Reflection;
using System.Text;
using System.Text.Json;
using Dwa.Client.Engine;
using Dwa.Client.Hooks;
using Dwa.Client.Net;
using static Dwa.Client.Mcp.McpJson;

namespace Dwa.Client.Mcp;

public sealed record McpRoom(IRoomSession Session, HookDecider Decider);

public sealed class McpServer(Func<McpRoom?>? room, string? cwd)
{
    private const string DefaultProtocol = "2025-06-18";
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(5);
    private static readonly JsonElement NoArgs = JsonDocument.Parse("{}").RootElement;
    private static readonly string Version =
        typeof(McpServer).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";

    public async Task RunAsync(Stream input, Stream output, TextWriter log, CancellationToken ct)
    {
        using var reader = new StreamReader(input, new UTF8Encoding(false));
        using var gate = new SemaphoreSlim(1);
        var inflight = new List<Task>();

        async Task WriteAsync(byte[] json)
        {
            await gate.WaitAsync(CancellationToken.None);
            try
            {
                await output.WriteAsync(json, CancellationToken.None);
                output.WriteByte((byte)'\n');
                await output.FlushAsync(CancellationToken.None);
            }
            finally
            {
                gate.Release();
            }
        }

        while (!ct.IsCancellationRequested)
        {
            string? line;
            try { line = await reader.ReadLineAsync(ct).AsTask().WaitAsync(ct); }
            catch (OperationCanceledException) { break; }
            if (line is null) break;
            if (string.IsNullOrWhiteSpace(line)) continue;
            if (await HandleAsync(line, WriteAsync, log, ct) is { } background)
            {
                inflight.RemoveAll(t => t.IsCompleted);
                inflight.Add(background);
            }
        }
        try { await Task.WhenAll(inflight).WaitAsync(DrainTimeout); }
        catch (Exception) { }
    }

    private async Task<Task?> HandleAsync(string line, Func<byte[], Task> write, TextWriter log, CancellationToken ct)
    {
        try
        {
            JsonDocument doc;
            try { doc = JsonDocument.Parse(line); }
            catch (JsonException e)
            {
                log.WriteLine($"dwa mcp: parse error: {e.Message}");
                await write(Error(null, -32700, "Parse error"));
                return null;
            }
            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    await write(Error(null, -32600, "Invalid Request"));
                    return null;
                }
                if (!root.TryGetProperty("id", out var id) || id.ValueKind == JsonValueKind.Null) return null;
                if (id.ValueKind is not (JsonValueKind.Number or JsonValueKind.String))
                {
                    await write(Error(null, -32600, "Invalid Request"));
                    return null;
                }
                if (!root.TryGetProperty("method", out var m) || m.ValueKind != JsonValueKind.String)
                {
                    await write(Error(id, -32600, "Invalid Request"));
                    return null;
                }
                var method = m.GetString()!;
                var args = root.TryGetProperty("params", out var p) && p.ValueKind == JsonValueKind.Object ? p : default;
                if (method == "tools/call")
                {
                    var callId = id.Clone();
                    var callArgs = args.ValueKind == JsonValueKind.Object ? args.Clone() : args;
                    return Task.Run(() => RespondAsync(callId, method, callArgs, write, log, ct), CancellationToken.None);
                }
                await RespondAsync(id, method, args, write, log, ct);
                return null;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception e)
        {
            log.WriteLine($"dwa mcp: {e.GetType().Name}: {e.Message}");
            return null;
        }
    }

    private async Task RespondAsync(JsonElement id, string method, JsonElement args, Func<byte[], Task> write, TextWriter log, CancellationToken ct)
    {
        try
        {
            await write(await DispatchAsync(id, method, args, log, ct));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception e)
        {
            log.WriteLine($"dwa mcp: {e.GetType().Name}: {e.Message}");
        }
    }

    private async Task<byte[]> DispatchAsync(JsonElement id, string method, JsonElement args, TextWriter log, CancellationToken ct)
    {
        switch (method)
        {
            case "initialize":
            {
                var version = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("protocolVersion", out var v) && v.ValueKind == JsonValueKind.String
                    ? v.GetString()! : DefaultProtocol;
                return Reply(id, w =>
                {
                    w.WriteStartObject("result");
                    w.WriteString("protocolVersion", version);
                    w.WriteStartObject("capabilities");
                    w.WriteStartObject("tools");
                    w.WriteEndObject();
                    w.WriteEndObject();
                    w.WriteStartObject("serverInfo");
                    w.WriteString("name", "dw-agents");
                    w.WriteString("version", Version);
                    w.WriteEndObject();
                    w.WriteEndObject();
                });
            }
            case "ping":
                return Reply(id, w =>
                {
                    w.WriteStartObject("result");
                    w.WriteEndObject();
                });
            case "tools/list":
                return Reply(id, w =>
                {
                    w.WriteStartObject("result");
                    w.WriteStartArray("tools");
                    foreach (var tool in room is null ? McpTools.All.Take(1) : McpTools.All) tool.RootElement.WriteTo(w);
                    w.WriteEndArray();
                    w.WriteEndObject();
                });
            case "tools/call":
                return await CallAsync(id, args, log, ct);
            default:
                return Error(id, -32601, $"Method not found: {method}");
        }
    }

    private async Task<byte[]> CallAsync(JsonElement id, JsonElement args, TextWriter log, CancellationToken ct)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty("name", out var n) || n.ValueKind != JsonValueKind.String
            || !McpTools.All.Any(t => t.RootElement.GetProperty("name").GetString() == n.GetString())
            || (room is null && n.GetString() != "room_state"))
            return Error(id, -32602, "Unknown tool");
        var name = n.GetString()!;
        if (room is null) return ToolResult(id, McpTools.NotInRoom, false);
        var arguments = args.TryGetProperty("arguments", out var a) && a.ValueKind == JsonValueKind.Object ? a : NoArgs;
        if (room() is not { } engine) return ToolResult(id, McpTools.Unreachable, true);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(CallTimeout);
        try
        {
            return ToolResult(id, await McpTools.CallAsync(name, arguments, engine, cwd, timeout.Token), false);
        }
        catch (ToolException e)
        {
            return ToolResult(id, e.Message, true);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return ToolResult(id, McpTools.Unreachable, true);
        }
        catch (Exception e) when (e is HttpRequestException or DotwireException)
        {
            log.WriteLine($"dwa mcp: {name}: {e.Message}");
            return ToolResult(id, McpTools.Unreachable, true);
        }
        catch (ArgumentException e)
        {
            return ToolResult(id, e.Message, true);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.WriteLine($"dwa mcp: {name}: {e.GetType().Name}: {e.Message}");
            return ToolResult(id, $"{name} failed", true);
        }
    }
}
