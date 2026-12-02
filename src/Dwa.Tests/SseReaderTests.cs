using System.Text;
using Dwa.Client.Net;

namespace Dwa.Tests;

public class SseReaderTests
{
    private sealed class OneByteStream(byte[] data) : Stream
    {
        private readonly MemoryStream _inner = new(data);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, Math.Min(count, 1));
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) =>
            ValueTask.FromResult(_inner.Read(buffer.Span[..Math.Min(buffer.Length, 1)]));
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static async Task<List<SseEvent>> Read(string text, bool oneByte = false)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        Stream s = oneByte ? new OneByteStream(bytes) : new MemoryStream(bytes);
        var list = new List<SseEvent>();
        await foreach (var e in SseReader.ReadAsync(s, CancellationToken.None)) list.Add(e);
        return list;
    }

    [Fact]
    public async Task MultiLineData_JoinedWithNewline()
    {
        var events = await Read("data: one\ndata: two\n\n");
        Assert.Equal("one\ntwo", Assert.Single(events).Data);
    }

    [Fact]
    public async Task Comments_Ignored()
    {
        var events = await Read(": ping\n\n: ping\ndata: x\n\n");
        Assert.Equal("x", Assert.Single(events).Data);
    }

    [Fact]
    public async Task IdAndEvent_Captured()
    {
        var e = Assert.Single(await Read("id: 42\nevent: presence\ndata: {}\n\n"));
        Assert.Equal(new SseEvent("42", "presence", "{}"), e);
    }

    [Fact]
    public async Task MissingEvent_DefaultsToMessage()
    {
        var e = Assert.Single(await Read("data: y\n\n"));
        Assert.Equal("message", e.Event);
        Assert.Null(e.Id);
    }

    [Fact]
    public async Task Crlf_Handled()
    {
        var events = await Read("id: 1\r\nevent: message\r\ndata: a\r\ndata: b\r\n\r\nid: 2\r\ndata: c\r\n\r\n");
        Assert.Equal([new SseEvent("1", "message", "a\nb"), new SseEvent("2", "message", "c")], events);
    }

    [Fact]
    public async Task PartialChunks_OneByteAtATime()
    {
        var text = "id: 7\r\nevent: message\r\ndata: {\"content\":\"héllo ✓\"}\r\n\r\n: ping\n\nevent: revoked\ndata: {}\n\n";
        var events = await Read(text, oneByte: true);
        Assert.Equal([new SseEvent("7", "message", "{\"content\":\"héllo ✓\"}"), new SseEvent(null, "revoked", "{}")], events);
    }
}
