using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Dwa.Join;
using Dwa.Protocol;
using Dwa.Protocol.Crypto;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Dwa.Tests;

public sealed class JoinFactory : WebApplicationFactory<Program>
{
    public string DataDir { get; }
    public string DataPath => Path.Combine(DataDir, "state.json");
    public string OperatorKey { get; }
    public FakeTimeProvider Time { get; } = new(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));

    public FakeDotwire Dotwire { get; }

    private readonly string _keyOverride;
    private readonly string? _dotwireUrl;
    private readonly string? _pem;

    public JoinFactory(string? dataDir = null, string? operatorKey = null, FakeDotwire? dotwire = null, string? dotwireUrl = null, string? pem = null)
    {
        DataDir = dataDir ?? Directory.CreateTempSubdirectory("dwa-join-").FullName;
        OperatorKey = operatorKey ?? B64Url.Encode(RandomNumberGenerator.GetBytes(32));
        _keyOverride = OperatorKey;
        Dotwire = dotwire ?? new FakeDotwire();
        _dotwireUrl = dotwireUrl;
        _pem = pem;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        var pem = _pem ?? RSA.Create(2048).ExportRSAPrivateKeyPem();
        builder.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Dwa:OperatorKey"] = _keyOverride,
            ["Dwa:DataPath"] = DataPath,
            ["Dwa:DotwireUrl"] = _dotwireUrl ?? "http://dotwire.invalid",
            ["Dwa:PrivateKeyPem"] = pem,
        }));
        builder.ConfigureTestServices(s =>
        {
            if (_dotwireUrl is null)
            {
                s.AddSingleton<TimeProvider>(Time);
                s.AddSingleton<IDotwireRooms>(Dotwire);
            }
        });
    }

    public HttpClient OperatorClient()
    {
        var c = CreateClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", OperatorKey);
        return c;
    }
}

public class JoinRoomsTests
{
    private sealed record Room(Guid Id, byte[] LinkAuth, byte[] PwAuth);

    private static Room NewRoom() => new(Guid.NewGuid(), RandomNumberGenerator.GetBytes(32), RandomNumberGenerator.GetBytes(32));

    private static async Task<HttpResponseMessage> Create(HttpClient op, Room r, string name = "hack") =>
        await op.PostAsJsonAsync("/v1/rooms", new
        {
            roomId = r.Id,
            name,
            linkVerifier = RoomCrypto.Verifier(r.LinkAuth),
            pwVerifier = RoomCrypto.Verifier(r.PwAuth),
        });

    private static async Task<HttpResponseMessage> Join(HttpClient c, Room r, string name = "mark", byte[]? link = null, byte[]? pw = null, string? ip = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, $"/v1/rooms/{r.Id}/join")
        {
            Content = JsonContent.Create(new
            {
                linkAuth = B64Url.Encode(link ?? r.LinkAuth),
                pwAuth = B64Url.Encode(pw ?? r.PwAuth),
                name,
            }),
        };
        if (ip is not null) req.Headers.Add("X-Forwarded-For", ip);
        return await c.SendAsync(req);
    }

    private static async Task<string?> ErrorOf(HttpResponseMessage r) =>
        (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString();

    private static byte[] Wrong() => RandomNumberGenerator.GetBytes(32);

    [Fact]
    public async Task CreateRoom_WithoutOperatorKey_401()
    {
        using var f = new JoinFactory();
        var anon = f.CreateClient();
        var r = NewRoom();
        var body = new { roomId = r.Id, name = "x", linkVerifier = "a", pwVerifier = "b" };
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.PostAsJsonAsync("/v1/rooms", body)).StatusCode);
        anon.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "wrong");
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.PostAsJsonAsync("/v1/rooms", body)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/v1/rooms")).StatusCode);
    }

    [Fact]
    public async Task CreateRoom_Then_Exists_409()
    {
        using var f = new JoinFactory();
        var op = f.OperatorClient();
        var r = NewRoom();
        var first = await Create(op, r);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(r.Id, (await first.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("roomId").GetGuid());
        var second = await Create(op, r);
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.Equal("room_exists", await ErrorOf(second));
    }

    [Fact]
    public async Task CreateRoom_InvalidBody_400()
    {
        using var f = new JoinFactory();
        var op = f.OperatorClient();
        var res = await op.PostAsJsonAsync("/v1/rooms", new { roomId = Guid.NewGuid(), name = "", linkVerifier = "", pwVerifier = "" });
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        Assert.Equal("invalid", await ErrorOf(res));
    }

    [Fact]
    public async Task ListRooms_ReturnsMembers_WithoutVerifiers()
    {
        using var f = new JoinFactory();
        var op = f.OperatorClient();
        var r = NewRoom();
        await Create(op, r);
        await Join(f.CreateClient(), r, "mark");
        var text = await (await op.GetAsync("/v1/rooms")).Content.ReadAsStringAsync();
        var row = JsonDocument.Parse(text).RootElement[0];
        Assert.Equal(r.Id, row.GetProperty("roomId").GetGuid());
        Assert.False(row.GetProperty("closed").GetBoolean());
        Assert.Equal("mark", row.GetProperty("members")[0].GetString());
        Assert.DoesNotContain(RoomCrypto.Verifier(r.LinkAuth), text);
        Assert.DoesNotContain(RoomCrypto.Verifier(r.PwAuth), text);
    }

    [Fact]
    public async Task DeleteMember_204_Then_404()
    {
        using var f = new JoinFactory();
        var op = f.OperatorClient();
        var r = NewRoom();
        await Create(op, r);
        await Join(f.CreateClient(), r, "mark");
        Assert.Equal(HttpStatusCode.NoContent, (await op.DeleteAsync($"/v1/rooms/{r.Id}/members/mark")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await op.DeleteAsync($"/v1/rooms/{r.Id}/members/mark")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await f.CreateClient().DeleteAsync($"/v1/rooms/{r.Id}/members/mark")).StatusCode);
    }

    [Fact]
    public async Task Join_WrongLink_404()
    {
        using var f = new JoinFactory();
        var r = NewRoom();
        await Create(f.OperatorClient(), r);
        var res = await Join(f.CreateClient(), r, link: Wrong());
        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        Assert.Equal("not_found", await ErrorOf(res));
    }

    [Fact]
    public async Task Join_UnknownRoom_404()
    {
        using var f = new JoinFactory();
        var res = await Join(f.CreateClient(), NewRoom());
        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
    }

    [Fact]
    public async Task Join_ClosedRoom_404()
    {
        using var f = new JoinFactory();
        var op = f.OperatorClient();
        var r = NewRoom();
        await Create(op, r);
        Assert.Equal(HttpStatusCode.NoContent, (await op.DeleteAsync($"/v1/rooms/{r.Id}")).StatusCode);
        var res = await Join(f.CreateClient(), r);
        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        Assert.Equal("not_found", await ErrorOf(res));
    }

    [Fact]
    public async Task Join_WrongPassword_401()
    {
        using var f = new JoinFactory();
        var r = NewRoom();
        await Create(f.OperatorClient(), r);
        var res = await Join(f.CreateClient(), r, pw: Wrong());
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
        Assert.Equal("bad_password", await ErrorOf(res));
    }

    [Fact]
    public async Task Join_FiveWrongPasswords_ThenLocked_429_WithRetryAfter()
    {
        using var f = new JoinFactory();
        var c = f.CreateClient();
        var r = NewRoom();
        await Create(f.OperatorClient(), r);
        for (var i = 0; i < 5; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await Join(c, r, pw: Wrong(), ip: $"10.0.0.{i}")).StatusCode);

        var locked = await Join(c, r, ip: "10.9.9.9");
        Assert.Equal(HttpStatusCode.TooManyRequests, locked.StatusCode);
        Assert.Equal("locked", await ErrorOf(locked));
        var retry = int.Parse(locked.Headers.GetValues("Retry-After").Single());
        Assert.InRange(retry, 1, 15 * 60);

        f.Time.Advance(TimeSpan.FromMinutes(15) + TimeSpan.FromSeconds(1));
        Assert.Equal(HttpStatusCode.OK, (await Join(c, r, ip: "10.9.9.9")).StatusCode);
    }

    [Fact]
    public async Task Join_IpLockout_After20Failures()
    {
        using var f = new JoinFactory();
        var op = f.OperatorClient();
        var c = f.CreateClient();
        var rooms = Enumerable.Range(0, 5).Select(_ => NewRoom()).ToList();
        foreach (var room in rooms) await Create(op, room);
        foreach (var room in rooms.Take(4))
            for (var i = 0; i < 5; i++)
                Assert.Equal(HttpStatusCode.Unauthorized, (await Join(c, room, pw: Wrong(), ip: "203.0.113.7")).StatusCode);

        var locked = await Join(c, rooms[4], ip: "203.0.113.7");
        Assert.Equal(HttpStatusCode.TooManyRequests, locked.StatusCode);
        Assert.True(locked.Headers.Contains("Retry-After"));

        Assert.Equal(HttpStatusCode.OK, (await Join(c, rooms[4], ip: "203.0.113.8")).StatusCode);

        f.Time.Advance(TimeSpan.FromMinutes(60) + TimeSpan.FromSeconds(1));
        Assert.Equal(HttpStatusCode.OK, (await Join(c, rooms[4], name: "other", ip: "203.0.113.7")).StatusCode);
    }

    [Fact]
    public async Task Join_UsesRightmostForwardedFor()
    {
        using var f = new JoinFactory();
        var c = f.CreateClient();
        var r = NewRoom();
        await Create(f.OperatorClient(), r);
        for (var i = 0; i < 20; i++) await Join(c, r, link: Wrong(), ip: $"1.1.1.{i}, 198.51.100.1");
        var res = await Join(c, r, ip: "9.9.9.9, 198.51.100.1");
        Assert.Equal(HttpStatusCode.TooManyRequests, res.StatusCode);
    }

    [Theory]
    [InlineData("system")]
    [InlineData("bot")]
    [InlineData("host-admin")]
    [InlineData("host-auditor")]
    [InlineData("dotwire")]
    [InlineData("Mark")]
    [InlineData("")]
    [InlineData("has space")]
    [InlineData("name\n")]
    [InlineData("abcdefghijklmnopqrstuvwxy")]
    public async Task Join_InvalidOrReservedName_400(string name)
    {
        using var f = new JoinFactory();
        var r = NewRoom();
        await Create(f.OperatorClient(), r);
        var res = await Join(f.CreateClient(), r, name);
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        Assert.Equal("invalid_name", await ErrorOf(res));
    }

    [Fact]
    public async Task Join_ReservedName_400()
    {
        using var f = new JoinFactory();
        var r = NewRoom();
        await Create(f.OperatorClient(), r);
        Assert.Equal(HttpStatusCode.BadRequest, (await Join(f.CreateClient(), r, "system")).StatusCode);
    }

    [Fact]
    public async Task Join_NameTaken_409()
    {
        using var f = new JoinFactory();
        var c = f.CreateClient();
        var r = NewRoom();
        await Create(f.OperatorClient(), r);
        Assert.Equal(HttpStatusCode.OK, (await Join(c, r, "mark")).StatusCode);
        var again = await Join(c, r, "mark");
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Equal("name_taken", await ErrorOf(again));
    }

    [Fact]
    public async Task Join_Success_ReturnsSecret_StoredOnlyAsVerifier()
    {
        using var f = new JoinFactory();
        var r = NewRoom();
        await Create(f.OperatorClient(), r);
        var res = await Join(f.CreateClient(), r, "mark");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var body = await res.Content.ReadFromJsonAsync<JsonElement>();
        var secret = body.GetProperty("memberSecret").GetString()!;
        Assert.Equal(32, B64Url.Decode(secret).Length);
        Assert.Equal("hack", body.GetProperty("roomName").GetString());

        var file = File.ReadAllText(f.DataPath);
        Assert.DoesNotContain(secret, file);
        Assert.Contains(RoomCrypto.Verifier(B64Url.Decode(secret)), file);
        Assert.DoesNotContain(B64Url.Encode(r.LinkAuth), file);
        Assert.DoesNotContain(B64Url.Encode(r.PwAuth), file);
        Assert.False(File.Exists(f.DataPath + ".tmp"));
    }

    [Fact]
    public async Task State_SurvivesRestart()
    {
        var dir = Directory.CreateTempSubdirectory("dwa-join-").FullName;
        var key = B64Url.Encode(RandomNumberGenerator.GetBytes(32));
        var r = NewRoom();
        using (var f1 = new JoinFactory(dir, key))
        {
            Assert.Equal(HttpStatusCode.Created, (await Create(f1.OperatorClient(), r)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await Join(f1.CreateClient(), r, "mark")).StatusCode);
        }
        using var f2 = new JoinFactory(dir, key);
        var rows = await f2.OperatorClient().GetFromJsonAsync<JsonElement>("/v1/rooms");
        Assert.Equal(r.Id, rows[0].GetProperty("roomId").GetGuid());
        Assert.Equal("mark", rows[0].GetProperty("members")[0].GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await Create(f2.OperatorClient(), r)).StatusCode);
    }

    [Fact]
    public async Task CorruptState_FailsStartup()
    {
        var dir = Directory.CreateTempSubdirectory("dwa-join-").FullName;
        File.WriteAllText(Path.Combine(dir, "state.json"), "{not json");
        using var f = new JoinFactory(dir);
        Assert.ThrowsAny<Exception>(() => f.CreateClient());
        Assert.Equal("{not json", File.ReadAllText(Path.Combine(dir, "state.json")));
    }

    [Theory]
    [InlineData("short")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public void ShortOperatorKey_FailsStartup_WithoutLeakingKey(string key)
    {
        using var f = new JoinFactory(operatorKey: key);
        var ex = Assert.ThrowsAny<Exception>(() => f.CreateClient());
        Assert.DoesNotContain(key, ex.ToString());
    }

    [Fact]
    public async Task UnknownRoute_404()
    {
        using var f = new JoinFactory();
        var c = f.CreateClient();
        Assert.Equal(HttpStatusCode.NotFound, (await c.GetAsync("/nope")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await c.GetAsync("/healthz")).StatusCode);
    }

    [Fact]
    public async Task WrongMethodOnKnownPath_404()
    {
        using var f = new JoinFactory();
        var c = f.CreateClient();
        var id = Guid.NewGuid();
        Assert.Equal(HttpStatusCode.NotFound, (await c.PostAsync($"/v1/rooms/{id}", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await c.GetAsync($"/v1/rooms/{id}/join")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await c.PutAsync("/v1/rooms", null)).StatusCode);
    }

    [Fact]
    public async Task BodyOver16KB_413()
    {
        using var f = new JoinFactory();
        var r = NewRoom();
        var res = await f.CreateClient().PostAsync($"/v1/rooms/{r.Id}/join", new StringContent(new string('a', 16385), System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, res.StatusCode);
    }
}
