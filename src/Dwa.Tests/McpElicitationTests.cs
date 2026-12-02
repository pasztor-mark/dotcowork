using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Dwa.Client.Hooks;
using Dwa.Client.Mcp;
using Microsoft.Extensions.Time.Testing;

namespace Dwa.Tests;

public class McpElicitationTests
{
    private const string NotInRoomText =
        "Not in a dotcowork room. To join one, your human runs npx dotcowork join '<link>' in a terminal inside this repo.";

    private static readonly JsonElement Schema = JsonDocument.Parse(
        """{"type":"object","properties":{"T1":{"type":"boolean","title":"T1"}}}""").RootElement;

    private sealed class SyncStream : MemoryStream
    {
        private readonly object _lock = new();

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            lock (_lock) base.Write(buffer);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            lock (_lock) base.Write(buffer.Span);
            return ValueTask.CompletedTask;
        }

        public override void WriteByte(byte value)
        {
            lock (_lock) base.WriteByte(value);
        }

        public List<JsonElement> Lines()
        {
            byte[] bytes;
            lock (_lock) bytes = ToArray();
            return Encoding.UTF8.GetString(bytes)
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(l => JsonDocument.Parse(l).RootElement.Clone())
                .ToList();
        }
    }

    private sealed class Harness : IAsyncDisposable
    {
        private readonly AnonymousPipeServerStream _in = new(PipeDirection.Out);
        private readonly AnonymousPipeClientStream _client;
        private readonly Task _run;
        public readonly CancellationTokenSource Cts = new();
        public readonly SyncStream Output = new();
        public readonly StringWriter Log = new();
        public readonly McpServer Server;

        public Harness(TimeSpan? dialogTimeout = null, bool inRoom = true)
        {
            var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-01T10:00:00Z"));
            var room = new FakeRoomSession(time);
            var engine = new McpRoom(room, new HookDecider(room, new FakeGit(), time, "/cfg"));
            Server = new McpServer(inRoom ? () => engine : null, "/repo")
            {
                DialogTimeout = dialogTimeout ?? TimeSpan.FromMinutes(10),
            };
            _client = new AnonymousPipeClientStream(PipeDirection.In, _in.ClientSafePipeHandle);
            _run = Server.RunAsync(_client, Output, TextWriter.Synchronized(Log), Cts.Token);
        }

        public async Task SendAsync(string line)
        {
            await _in.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"));
            await _in.FlushAsync();
        }

        public async Task InitializeAsync(string capabilities)
        {
            await SendAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":""" + capabilities + ""","clientInfo":{"name":"t","version":"0"}}}""");
            await WaitForAsync(l => IsReply(l, 1));
        }

        public async Task<JsonElement> WaitForAsync(Func<JsonElement, bool> match)
        {
            for (var i = 0; i < 250; i++)
            {
                foreach (var l in Output.Lines()) if (match(l)) return l;
                await Task.Delay(20);
            }
            throw new TimeoutException("expected output line never appeared");
        }

        public async Task<JsonElement> WaitForRequestAsync(string id) =>
            await WaitForAsync(l => IsRequest(l) && l.GetProperty("id").GetString() == id);

        public void CloseInput() => _in.Dispose();

        public Task ReplyAsync(string id, string resultJson) =>
            SendAsync($$"""{"jsonrpc":"2.0","id":"{{id}}","result":{{resultJson}}}""");

        public async ValueTask DisposeAsync()
        {
            await Cts.CancelAsync();
            await _run;
            _in.Dispose();
            _client.Dispose();
            Cts.Dispose();
        }
    }

    private static bool IsReply(JsonElement l, int id) =>
        l.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.Number && i.GetInt32() == id;

    private static bool IsRequest(JsonElement l) =>
        l.TryGetProperty("method", out var m) && m.GetString() == "elicitation/create";

    [Fact]
    public async Task Initialize_ReportsInstructions_InRoomAndNotInRoom()
    {
        await using var inRoom = new Harness();
        await inRoom.InitializeAsync("{}");
        var text = (await inRoom.WaitForAsync(l => IsReply(l, 1))).GetProperty("result").GetProperty("instructions").GetString()!;
        Assert.StartsWith("You are in a dotcowork coordination room.", text);

        await using var outside = new Harness(inRoom: false);
        await outside.InitializeAsync("{}");
        var other = (await outside.WaitForAsync(l => IsReply(l, 1))).GetProperty("result").GetProperty("instructions").GetString();
        Assert.Equal(NotInRoomText, other);
    }

    [Fact]
    public async Task Elicit_Accept_ReturnsContent()
    {
        await using var h = new Harness();
        await h.InitializeAsync("""{"elicitation":{}}""");
        var pending = h.Server.ElicitAsync("m", Schema, CancellationToken.None);
        var request = await h.WaitForRequestAsync("dwa-1");
        var p = request.GetProperty("params");
        Assert.Equal("m", p.GetProperty("message").GetString());
        Assert.Equal(Schema.GetRawText(), p.GetProperty("requestedSchema").GetRawText());
        Assert.False(p.TryGetProperty("mode", out _));
        await h.ReplyAsync("dwa-1", """{"action":"accept","content":{"T1":true}}""");
        var result = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(ElicitAction.Accept, result.Action);
        Assert.True(result.Content.GetProperty("T1").GetBoolean());
        Assert.DoesNotContain(h.Output.Lines(), l => l.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.String && i.GetString() == "dwa-1" && !IsRequest(l));
    }

    [Fact]
    public async Task Elicit_AcceptWithoutContent_EmptyObject()
    {
        await using var h = new Harness();
        await h.InitializeAsync("""{"elicitation":{}}""");
        var pending = h.Server.ElicitAsync("m", Schema, CancellationToken.None);
        await h.WaitForRequestAsync("dwa-1");
        await h.ReplyAsync("dwa-1", """{"action":"accept"}""");
        var result = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(ElicitAction.Accept, result.Action);
        Assert.Equal(JsonValueKind.Object, result.Content.ValueKind);
        Assert.Empty(result.Content.EnumerateObject());
    }

    [Fact]
    public async Task Elicit_FormCapabilityShape_Accepted()
    {
        await using var h = new Harness();
        await h.InitializeAsync("""{"elicitation":{"form":{}}}""");
        _ = h.Server.ElicitAsync("m", Schema, CancellationToken.None);
        await h.WaitForRequestAsync("dwa-1");
    }

    [Fact]
    public async Task Elicit_NoCapability_Unsupported()
    {
        await using var h = new Harness();
        await h.InitializeAsync("{}");
        var result = await h.Server.ElicitAsync("m", Schema, CancellationToken.None);
        Assert.Equal(ElicitAction.Unsupported, result.Action);
        Assert.DoesNotContain(h.Output.Lines(), IsRequest);
    }

    [Fact]
    public async Task Elicit_BeforeRun_Unsupported()
    {
        var server = new McpServer(null, null);
        var result = await server.ElicitAsync("m", Schema, CancellationToken.None);
        Assert.Equal(ElicitAction.Unsupported, result.Action);
    }

    [Theory]
    [InlineData("""{"action":"decline"}""", "Decline")]
    [InlineData("""{"action":"cancel"}""", "Cancel")]
    [InlineData("""{"action":"maybe"}""", "Failed")]
    [InlineData("""{}""", "Failed")]
    public async Task Elicit_DeclineCancelOther_Mapped(string result, string expected)
    {
        await using var h = new Harness();
        await h.InitializeAsync("""{"elicitation":{}}""");
        var pending = h.Server.ElicitAsync("m", Schema, CancellationToken.None);
        await h.WaitForRequestAsync("dwa-1");
        await h.ReplyAsync("dwa-1", result);
        Assert.Equal(Enum.Parse<ElicitAction>(expected), (await pending.WaitAsync(TimeSpan.FromSeconds(5))).Action);
    }

    [Fact]
    public async Task Elicit_ErrorReply_Failed()
    {
        await using var h = new Harness();
        await h.InitializeAsync("""{"elicitation":{}}""");
        var pending = h.Server.ElicitAsync("m", Schema, CancellationToken.None);
        await h.WaitForRequestAsync("dwa-1");
        await h.SendAsync("""{"jsonrpc":"2.0","id":"dwa-1","error":{"code":-1,"message":"x"}}""");
        Assert.Equal(ElicitAction.Failed, (await pending.WaitAsync(TimeSpan.FromSeconds(5))).Action);
    }

    [Fact]
    public async Task Elicit_Timeout_ThenLateReplyIgnored()
    {
        await using var h = new Harness(TimeSpan.FromMilliseconds(200));
        await h.InitializeAsync("""{"elicitation":{}}""");
        var result = await h.Server.ElicitAsync("m", Schema, CancellationToken.None);
        Assert.Equal(ElicitAction.TimedOut, result.Action);
        var before = h.Output.Lines().Count;
        await h.ReplyAsync("dwa-1", """{"action":"accept"}""");
        for (var i = 0; i < 250 && !h.Log.ToString().Contains("unexpected response"); i++) await Task.Delay(20);
        Assert.Contains("unexpected response", h.Log.ToString());
        Assert.Equal(before, h.Output.Lines().Count);
    }

    [Fact]
    public async Task Elicit_UnknownOrLateResponse_Ignored()
    {
        await using var h = new Harness();
        await h.InitializeAsync("""{"elicitation":{}}""");
        var before = h.Output.Lines().Count;
        await h.ReplyAsync("dwa-99", """{"action":"accept"}""");
        await h.SendAsync("""{"jsonrpc":"2.0","id":5}""");
        var invalid = await h.WaitForAsync(l => IsReply(l, 5));
        Assert.Equal(-32600, invalid.GetProperty("error").GetProperty("code").GetInt32());
        Assert.Equal(before + 1, h.Output.Lines().Count);
        Assert.Contains("unexpected response", h.Log.ToString());
    }

    [Fact]
    public async Task Elicit_IsSerialized()
    {
        await using var h = new Harness();
        await h.InitializeAsync("""{"elicitation":{}}""");
        var first = h.Server.ElicitAsync("one", Schema, CancellationToken.None);
        await h.WaitForRequestAsync("dwa-1");
        var second = h.Server.ElicitAsync("two", Schema, CancellationToken.None);
        await Task.Delay(300);
        Assert.Single(h.Output.Lines(), IsRequest);
        await h.ReplyAsync("dwa-1", """{"action":"decline"}""");
        await h.WaitForRequestAsync("dwa-2");
        await h.ReplyAsync("dwa-2", """{"action":"cancel"}""");
        Assert.Equal(ElicitAction.Decline, (await first.WaitAsync(TimeSpan.FromSeconds(5))).Action);
        Assert.Equal(ElicitAction.Cancel, (await second.WaitAsync(TimeSpan.FromSeconds(5))).Action);
    }

    [Fact]
    public async Task Elicit_PendingFailsOnShutdown()
    {
        await using var h = new Harness();
        await h.InitializeAsync("""{"elicitation":{}}""");
        var pending = h.Server.ElicitAsync("m", Schema, CancellationToken.None);
        await h.WaitForRequestAsync("dwa-1");
        await h.Cts.CancelAsync();
        Assert.Equal(ElicitAction.Failed, (await pending.WaitAsync(TimeSpan.FromSeconds(2))).Action);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Elicit_QueuedCallDuringShutdown_FailsThenAfterRunUnsupported(bool eof)
    {
        await using var h = new Harness();
        await h.InitializeAsync("""{"elicitation":{}}""");
        var first = h.Server.ElicitAsync("one", Schema, CancellationToken.None);
        await h.WaitForRequestAsync("dwa-1");
        var queued = h.Server.ElicitAsync("two", Schema, CancellationToken.None);
        Assert.False(queued.IsCompleted);
        if (eof) h.CloseInput();
        else await h.Cts.CancelAsync();
        Assert.Equal(ElicitAction.Failed, (await first.WaitAsync(TimeSpan.FromSeconds(2))).Action);
        Assert.Equal(ElicitAction.Failed, (await queued.WaitAsync(TimeSpan.FromSeconds(2))).Action);
        Assert.Single(h.Output.Lines(), IsRequest);
        Assert.Equal(ElicitAction.Unsupported, (await h.Server.ElicitAsync("three", Schema, CancellationToken.None)).Action);
        Assert.Single(h.Output.Lines(), IsRequest);
    }
}
