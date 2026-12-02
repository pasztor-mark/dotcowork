using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;

namespace Dwa.Client.Net;

internal sealed record SendBody(string Content);

internal sealed record SendReply(long Seq, DateTimeOffset Time);

public sealed record HistoryMessage(long Seq, DateTimeOffset Time, string SenderId, string Content);

public sealed record HistoryPage(Guid RoomId, List<HistoryMessage> Messages, bool HasMore);

internal sealed record SseMessage(Guid RoomId, long Seq, string SenderId, DateTimeOffset Time, string Content, bool Replayed);

internal sealed record SsePresence(Guid RoomId, string[]? Joined, string[]? Left);

public sealed class DotwireException(int status) : Exception($"dotwire returned {status}")
{
    public int Status { get; } = status;
}

public sealed class DotwireClient(HttpClient http, Func<CancellationToken, ValueTask<string>> token)
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(45);

    private async Task<HttpRequestMessage> Request(HttpMethod method, string path, CancellationToken ct)
    {
        var req = new HttpRequestMessage(method, path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await token(ct));
        return req;
    }

    public async Task<(long Seq, DateTimeOffset Time)> SendAsync(Guid room, string content, string idempotencyKey, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(RequestTimeout);
        using var req = await Request(HttpMethod.Post, $"rooms/{room:D}/messages", cts.Token);
        req.Headers.Add("Idempotency-Key", idempotencyKey);
        req.Content = JsonContent.Create(new SendBody(content), ClientJson.Default.SendBody);
        using var res = await http.SendAsync(req, cts.Token);
        if (!res.IsSuccessStatusCode) throw new DotwireException((int)res.StatusCode);
        var reply = await res.Content.ReadFromJsonAsync(ClientJson.Default.SendReply, cts.Token) ?? throw new DotwireException((int)res.StatusCode);
        return (reply.Seq, reply.Time);
    }

    public async Task<HistoryPage> HistoryAsync(Guid room, long afterSeq, int limit, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(RequestTimeout);
        using var req = await Request(HttpMethod.Get, $"rooms/{room:D}/messages?afterSeq={afterSeq}&limit={limit}", cts.Token);
        using var res = await http.SendAsync(req, cts.Token);
        if (!res.IsSuccessStatusCode) throw new DotwireException((int)res.StatusCode);
        return await res.Content.ReadFromJsonAsync(ClientJson.Default.HistoryPage, cts.Token) ?? throw new DotwireException((int)res.StatusCode);
    }

    public async IAsyncEnumerable<SseEvent> StreamAsync(Guid room, long afterSeq, [EnumeratorCancellation] CancellationToken ct)
    {
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        idle.CancelAfter(RequestTimeout);
        using var req = await Request(HttpMethod.Get, $"rooms/{room:D}/events?afterSeq={afterSeq}", idle.Token);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        using var res = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, idle.Token);
        if (!res.IsSuccessStatusCode) throw new DotwireException((int)res.StatusCode);
        await using var body = await res.Content.ReadAsStreamAsync(idle.Token);
        idle.CancelAfter(IdleTimeout);
        await foreach (var e in SseReader.ReadAsync(body, () => idle.CancelAfter(IdleTimeout), idle.Token))
            yield return e;
    }
}
