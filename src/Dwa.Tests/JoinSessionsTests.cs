using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Dwa.Join;
using Dwa.Protocol;
using Dwa.Protocol.Crypto;

namespace Dwa.Tests;

public sealed class FakeDotwire : IDotwireRooms
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, List<string>> _members = [];

    public bool Down { get; set; }
    public List<(Guid Room, string User)> Added { get; } = [];
    public List<(Guid Room, string User)> Removed { get; } = [];

    public IReadOnlyList<string> Current(Guid room)
    {
        lock (_gate) return _members.TryGetValue(room, out var m) ? m.ToList() : [];
    }

    public Task AddMemberAsync(Guid room, string userId, CancellationToken ct)
    {
        if (Down) throw new HttpRequestException("down");
        lock (_gate)
        {
            Added.Add((room, userId));
            if (!_members.TryGetValue(room, out var m)) _members[room] = m = [];
            if (!m.Contains(userId)) m.Add(userId);
        }
        return Task.CompletedTask;
    }

    public Task RemoveMemberAsync(Guid room, string userId, CancellationToken ct)
    {
        if (Down) throw new HttpRequestException("down");
        lock (_gate)
        {
            Removed.Add((room, userId));
            if (_members.TryGetValue(room, out var m)) m.Remove(userId);
        }
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<string>> MembersAsync(Guid room, CancellationToken ct)
    {
        if (Down) throw new HttpRequestException("down");
        return Task.FromResult(Current(room));
    }

    public (string Token, DateTimeOffset ExpiresAt) MintMemberToken(string userId) =>
        ("tok-" + userId + "-" + Guid.NewGuid().ToString("N"), DateTimeOffset.UnixEpoch);
}

public class JoinSessionsTests
{
    private sealed record Member(Guid Room, string Name, string Secret);

    private static readonly Dictionary<Guid, (byte[] Link, byte[] Pw)> Creds = [];

    private static async Task<Member> NewMember(JoinFactory f, string name = "mark", Guid? roomId = null)
    {
        var id = roomId ?? Guid.NewGuid();
        byte[] link, pw;
        lock (Creds)
        {
            if (!Creds.TryGetValue(id, out var c)) Creds[id] = c = (RandomNumberGenerator.GetBytes(32), RandomNumberGenerator.GetBytes(32));
            (link, pw) = c;
        }
        if (roomId is null)
        {
            var created = await f.OperatorClient().PostAsJsonAsync("/v1/rooms", new
            {
                roomId = id,
                name = "hack",
                linkVerifier = RoomCrypto.Verifier(link),
                pwVerifier = RoomCrypto.Verifier(pw),
            });
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        }
        var res = await f.CreateClient().PostAsJsonAsync($"/v1/rooms/{id}/join", new { linkAuth = B64Url.Encode(link), pwAuth = B64Url.Encode(pw), name });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var secret = (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("memberSecret").GetString()!;
        return new Member(id, name, secret);
    }

    private static Task<HttpResponseMessage> Session(JoinFactory f, Member m, string? secret = null) =>
        f.CreateClient().PostAsJsonAsync($"/v1/rooms/{m.Room}/sessions", new { name = m.Name, memberSecret = secret ?? m.Secret });

    private static async Task<JsonElement> SessionOk(JoinFactory f, Member m)
    {
        var res = await Session(f, m);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return await res.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static Task<HttpResponseMessage> Refresh(JoinFactory f, Member m, int slot, string? leaseId = "any") =>
        f.CreateClient().PostAsJsonAsync($"/v1/rooms/{m.Room}/sessions/{slot}/refresh", new { name = m.Name, memberSecret = m.Secret, leaseId });

    private static Task<HttpResponseMessage> Release(JoinFactory f, Member m, int slot, string? leaseId) =>
        f.CreateClient().SendAsync(new HttpRequestMessage(HttpMethod.Delete, $"/v1/rooms/{m.Room}/sessions/{slot}")
        {
            Content = JsonContent.Create(new { name = m.Name, memberSecret = m.Secret, leaseId }),
        });

    private static async Task<string?> ErrorOf(HttpResponseMessage r) =>
        (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString();

    [Fact]
    public async Task Session_BadSecret_401()
    {
        using var f = new JoinFactory();
        var m = await NewMember(f);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Session(f, m, B64Url.Encode(RandomNumberGenerator.GetBytes(32)))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Session(f, m, "not base64 !")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Session(f, m with { Name = "nobody" })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Refresh(f, m with { Secret = B64Url.Encode(new byte[32]) }, 1)).StatusCode);
        Assert.Empty(f.Dotwire.Added);
    }

    [Fact]
    public async Task Session_UnknownOrClosedRoom_404()
    {
        using var f = new JoinFactory();
        var m = await NewMember(f);
        Assert.Equal(HttpStatusCode.NotFound, (await Session(f, m with { Room = Guid.NewGuid() })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await f.OperatorClient().DeleteAsync($"/v1/rooms/{m.Room}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Session(f, m)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Refresh(f, m, 1)).StatusCode);
    }

    [Fact]
    public async Task Session_FirstIsSlot1_ThenSlot2()
    {
        using var f = new JoinFactory();
        var m = await NewMember(f);
        var first = await SessionOk(f, m);
        Assert.Equal(1, first.GetProperty("slot").GetInt32());
        Assert.False(string.IsNullOrEmpty(first.GetProperty("token").GetString()));
        Assert.Equal(JsonValueKind.String, first.GetProperty("expiresAt").ValueKind);
        Assert.Equal(2, (await SessionOk(f, m)).GetProperty("slot").GetInt32());
    }

    [Fact]
    public async Task Session_AddsDotwireMember_NameSlash1()
    {
        using var f = new JoinFactory();
        var m = await NewMember(f);
        var s = await SessionOk(f, m);
        Assert.Equal("mark/1", s.GetProperty("senderId").GetString());
        Assert.Equal([(m.Room, "mark/1")], f.Dotwire.Added);
    }

    [Fact]
    public async Task Release_ThenNewSessionReusesSlot1()
    {
        using var f = new JoinFactory();
        var m = await NewMember(f);
        var first = (await SessionOk(f, m)).GetProperty("leaseId").GetString();
        await SessionOk(f, m);
        Assert.Equal(HttpStatusCode.NoContent, (await Release(f, m, 1, first)).StatusCode);
        Assert.Equal(1, (await SessionOk(f, m)).GetProperty("slot").GetInt32());
        Assert.Equal(3, (await SessionOk(f, m)).GetProperty("slot").GetInt32());
    }

    [Fact]
    public async Task LeaseExpiry_FreesSlot()
    {
        using var f = new JoinFactory();
        var m = await NewMember(f);
        await SessionOk(f, m);
        f.Time.Advance(TimeSpan.FromMinutes(19));
        Assert.Equal(2, (await SessionOk(f, m)).GetProperty("slot").GetInt32());
        f.Time.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(1, (await SessionOk(f, m)).GetProperty("slot").GetInt32());
    }

    [Fact]
    public async Task Refresh_RenewsLease()
    {
        using var f = new JoinFactory();
        var m = await NewMember(f);
        var s = await SessionOk(f, m);
        f.Time.Advance(TimeSpan.FromMinutes(15));
        var res = await Refresh(f, m, 1, s.GetProperty("leaseId").GetString());
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var body = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(string.IsNullOrEmpty(body.GetProperty("token").GetString()));
        f.Time.Advance(TimeSpan.FromMinutes(15));
        Assert.Equal(2, (await SessionOk(f, m)).GetProperty("slot").GetInt32());
    }

    [Fact]
    public async Task Refresh_UnknownLeaseAfterRestart_RegrantsSameSlot()
    {
        var dir = Directory.CreateTempSubdirectory("dwa-join-").FullName;
        var key = B64Url.Encode(RandomNumberGenerator.GetBytes(32));
        Member m;
        string lease;
        using (var f1 = new JoinFactory(dir, key))
        {
            m = await NewMember(f1);
            await SessionOk(f1, m);
            lease = (await SessionOk(f1, m)).GetProperty("leaseId").GetString()!;
        }
        using var f2 = new JoinFactory(dir, key);
        Assert.Equal(HttpStatusCode.OK, (await Refresh(f2, m, 2, lease)).StatusCode);
        Assert.Equal(1, (await SessionOk(f2, m)).GetProperty("slot").GetInt32());
        Assert.Equal(3, (await SessionOk(f2, m)).GetProperty("slot").GetInt32());
    }

    [Fact]
    public async Task Refresh_SlotTakenByOther_409()
    {
        using var f = new JoinFactory();
        var m = await NewMember(f);
        var a = (await SessionOk(f, m)).GetProperty("leaseId").GetString();
        f.Time.Advance(TimeSpan.FromMinutes(21));
        var b = await SessionOk(f, m);
        Assert.Equal(1, b.GetProperty("slot").GetInt32());
        var res = await Refresh(f, m, 1, a);
        Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
        Assert.Equal("slot_taken", await ErrorOf(res));
        Assert.Equal(HttpStatusCode.OK, (await Refresh(f, m, 1, b.GetProperty("leaseId").GetString())).StatusCode);
    }

    [Fact]
    public async Task Refresh_And_Release_RequireLeaseId_400()
    {
        using var f = new JoinFactory();
        var m = await NewMember(f);
        await SessionOk(f, m);
        var refresh = await Refresh(f, m, 1, null);
        Assert.Equal(HttpStatusCode.BadRequest, refresh.StatusCode);
        Assert.Equal("invalid", await ErrorOf(refresh));
        Assert.Equal(HttpStatusCode.BadRequest, (await Release(f, m, 1, null)).StatusCode);
        Assert.Equal(2, (await SessionOk(f, m)).GetProperty("slot").GetInt32());
    }

    [Fact]
    public async Task StaleRelease_KeepsOtherSessionsLease()
    {
        using var f = new JoinFactory();
        var m = await NewMember(f);
        var a = (await SessionOk(f, m)).GetProperty("leaseId").GetString();
        f.Time.Advance(TimeSpan.FromMinutes(21));
        var b = (await SessionOk(f, m)).GetProperty("leaseId").GetString();
        Assert.Equal(HttpStatusCode.NoContent, (await Release(f, m, 1, a)).StatusCode);
        Assert.Equal(2, (await SessionOk(f, m)).GetProperty("slot").GetInt32());
        Assert.Equal(HttpStatusCode.OK, (await Refresh(f, m, 1, b)).StatusCode);
    }

    [Fact]
    public async Task Refresh_ReEnsuresDotwireMember()
    {
        using var f = new JoinFactory();
        var m = await NewMember(f);
        var lease = (await SessionOk(f, m)).GetProperty("leaseId").GetString();
        Assert.Equal(HttpStatusCode.OK, (await Refresh(f, m, 1, lease)).StatusCode);
        Assert.Equal([(m.Room, "mark/1"), (m.Room, "mark/1")], f.Dotwire.Added);
    }

    [Fact]
    public async Task Refresh_DotwireDown_503_KeepsLease()
    {
        using var f = new JoinFactory();
        var m = await NewMember(f);
        var lease = (await SessionOk(f, m)).GetProperty("leaseId").GetString();
        f.Dotwire.Down = true;
        var res = await Refresh(f, m, 1, lease);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, res.StatusCode);
        Assert.Equal("dotwire_unavailable", await ErrorOf(res));
        f.Dotwire.Down = false;
        Assert.Equal(2, (await SessionOk(f, m)).GetProperty("slot").GetInt32());
        Assert.Equal(HttpStatusCode.OK, (await Refresh(f, m, 1, lease)).StatusCode);
    }

    [Fact]
    public async Task DotwireDown_503_AndLeaseReleased()
    {
        using var f = new JoinFactory();
        var m = await NewMember(f);
        f.Dotwire.Down = true;
        var res = await Session(f, m);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, res.StatusCode);
        Assert.Equal("dotwire_unavailable", await ErrorOf(res));
        f.Dotwire.Down = false;
        Assert.Equal(1, (await SessionOk(f, m)).GetProperty("slot").GetInt32());
    }

    [Fact]
    public async Task DeleteRoom_RemovesAllDotwireMembers()
    {
        using var f = new JoinFactory();
        var mark = await NewMember(f);
        var ann = await NewMember(f, "ann", mark.Room);
        await SessionOk(f, mark);
        await SessionOk(f, mark);
        await SessionOk(f, ann);
        Assert.Equal(3, f.Dotwire.Current(mark.Room).Count);
        Assert.Equal(HttpStatusCode.NoContent, (await f.OperatorClient().DeleteAsync($"/v1/rooms/{mark.Room}")).StatusCode);
        Assert.Empty(f.Dotwire.Current(mark.Room));
        Assert.Equal(["ann/1", "mark/1", "mark/2"], f.Dotwire.Removed.Select(r => r.User).Order());
    }

    [Fact]
    public async Task DeleteRoom_DotwireDown_Still204()
    {
        using var f = new JoinFactory();
        var m = await NewMember(f);
        await SessionOk(f, m);
        f.Dotwire.Down = true;
        Assert.Equal(HttpStatusCode.NoContent, (await f.OperatorClient().DeleteAsync($"/v1/rooms/{m.Room}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Session(f, m)).StatusCode);
    }

    [Fact]
    public async Task DeleteMember_RemovesAllSlots()
    {
        using var f = new JoinFactory();
        var mark = await NewMember(f);
        var marker = await NewMember(f, "marker", mark.Room);
        await SessionOk(f, mark);
        await SessionOk(f, mark);
        await SessionOk(f, marker);
        Assert.Equal(HttpStatusCode.NoContent, (await f.OperatorClient().DeleteAsync($"/v1/rooms/{mark.Room}/members/mark")).StatusCode);
        Assert.Equal(["marker/1"], f.Dotwire.Current(mark.Room));
        Assert.Equal(HttpStatusCode.Unauthorized, (await Session(f, mark)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Refresh(f, mark, 1)).StatusCode);
    }
}
