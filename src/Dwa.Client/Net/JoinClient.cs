using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Dwa.Client.Net;

internal sealed record CreateRoomBody(Guid RoomId, string Name, string LinkVerifier, string PwVerifier);

internal sealed record JoinBody(string LinkAuth, string PwAuth, string Name);

internal sealed record JoinReply(string MemberSecret, string? RoomName);

internal sealed record SessionBody(string Name, string MemberSecret, string? LeaseId);

public sealed record SessionLease(int Slot, string SenderId, string Token, DateTimeOffset ExpiresAt, string LeaseId);

public sealed record TokenReply(string Token, DateTimeOffset ExpiresAt);

internal sealed record ErrorReply(string? Error);

public sealed class JoinException(string kind, int status, TimeSpan? retryAfter = null) : Exception($"join service: {kind}")
{
    public string Kind { get; } = kind;
    public int Status { get; } = status;
    public TimeSpan? RetryAfter { get; } = retryAfter;
}

public sealed class JoinClient(HttpClient http)
{
    public async Task CreateRoomAsync(string operatorKey, Guid roomId, string name, string linkVerifier, string pwVerifier, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "v1/rooms")
        {
            Content = JsonContent.Create(new CreateRoomBody(roomId, name, linkVerifier, pwVerifier), ClientJson.Default.CreateRoomBody),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", operatorKey);
        using var res = await http.SendAsync(req, ct);
        await EnsureOk(res, ct);
    }

    public async Task<(string MemberSecret, string RoomName)> JoinAsync(Guid roomId, string linkAuth, string pwAuth, string name, CancellationToken ct)
    {
        var reply = await Send(HttpMethod.Post, $"v1/rooms/{roomId:D}/join", new JoinBody(linkAuth, pwAuth, name), ClientJson.Default.JoinBody,
            ClientJson.Default.JoinReply, ct);
        return (reply.MemberSecret, reply.RoomName ?? "");
    }

    public Task<SessionLease> CreateSessionAsync(Guid roomId, string name, string memberSecret, CancellationToken ct) =>
        Send(HttpMethod.Post, $"v1/rooms/{roomId:D}/sessions", new SessionBody(name, memberSecret, null), ClientJson.Default.SessionBody,
            ClientJson.Default.SessionLease, ct);

    public Task<TokenReply> RefreshAsync(Guid roomId, int slot, string name, string memberSecret, string leaseId, CancellationToken ct) =>
        Send(HttpMethod.Post, $"v1/rooms/{roomId:D}/sessions/{slot}/refresh", new SessionBody(name, memberSecret, leaseId),
            ClientJson.Default.SessionBody, ClientJson.Default.TokenReply, ct);

    public async Task ReleaseAsync(Guid roomId, int slot, string name, string memberSecret, string leaseId, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Delete, $"v1/rooms/{roomId:D}/sessions/{slot}")
        {
            Content = JsonContent.Create(new SessionBody(name, memberSecret, leaseId), ClientJson.Default.SessionBody),
        };
        using var res = await http.SendAsync(req, ct);
        await EnsureOk(res, ct);
    }

    private async Task<TRes> Send<TReq, TRes>(HttpMethod method, string path, TReq body, JsonTypeInfo<TReq> reqInfo, JsonTypeInfo<TRes> resInfo,
        CancellationToken ct)
    {
        using var req = new HttpRequestMessage(method, path) { Content = JsonContent.Create(body, reqInfo) };
        using var res = await http.SendAsync(req, ct);
        await EnsureOk(res, ct);
        return await res.Content.ReadFromJsonAsync(resInfo, ct) ?? throw new JoinException("empty_response", (int)res.StatusCode);
    }

    private static async Task EnsureOk(HttpResponseMessage res, CancellationToken ct)
    {
        if (res.IsSuccessStatusCode) return;
        string? kind = null;
        try
        {
            kind = (await res.Content.ReadFromJsonAsync(ClientJson.Default.ErrorReply, ct))?.Error;
        }
        catch (JsonException)
        {
        }
        var retry = res.Headers.RetryAfter?.Delta;
        throw new JoinException(kind ?? $"http_{(int)res.StatusCode}", (int)res.StatusCode, retry);
    }
}
