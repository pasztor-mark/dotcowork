using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Dwa.Protocol;
using Dwa.Protocol.Crypto;

namespace Dwa.Tests;

public class JoinDotwireIntegrationTests
{
    private sealed record Live(JoinFactory Factory, HttpClient Operator, HttpClient Dotwire, Guid Room, string? Secret, string? LeaseId) : IDisposable
    {
        public void Dispose()
        {
            Dotwire.Dispose();
            Factory.Dispose();
        }
    }

    private static async Task<Live> Start()
    {
        var url = Environment.GetEnvironmentVariable("DWA_DEV_DOTWIRE");
        if (string.IsNullOrEmpty(url)) Assert.Skip("DWA_DEV_DOTWIRE not set");
        var pem = File.ReadAllText(Environment.GetEnvironmentVariable("DWA_DEV_KEY") ?? throw new InvalidOperationException("DWA_DEV_KEY not set"));

        var f = new JoinFactory(dotwireUrl: url, pem: pem);
        var id = Guid.NewGuid();
        var link = RandomNumberGenerator.GetBytes(32);
        var pw = RandomNumberGenerator.GetBytes(32);
        var op = f.OperatorClient();
        Assert.Equal(HttpStatusCode.Created, (await op.PostAsJsonAsync("/v1/rooms", new
        {
            roomId = id,
            name = "it",
            linkVerifier = RoomCrypto.Verifier(link),
            pwVerifier = RoomCrypto.Verifier(pw),
        })).StatusCode);
        var joined = await f.CreateClient().PostAsJsonAsync($"/v1/rooms/{id}/join", new { linkAuth = B64Url.Encode(link), pwAuth = B64Url.Encode(pw), name = "mark" });
        var secret = (await joined.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("memberSecret").GetString();
        var session = await f.CreateClient().PostAsJsonAsync($"/v1/rooms/{id}/sessions", new { name = "mark", memberSecret = secret });
        Assert.Equal(HttpStatusCode.OK, session.StatusCode);
        var created = await session.Content.ReadFromJsonAsync<JsonElement>();
        var token = created.GetProperty("token").GetString();

        var dw = new HttpClient { BaseAddress = new Uri(url) };
        dw.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        Assert.Equal(HttpStatusCode.Accepted, (await dw.PostAsJsonAsync($"/rooms/{id}/messages", new { content = "x" })).StatusCode);
        return new Live(f, op, dw, id, secret, created.GetProperty("leaseId").GetString());
    }

    [Fact]
    public async Task Session_Token_PostsAsNameSlot()
    {
        using var live = await Start();
        JsonElement history = default;
        for (var i = 0; i < 50; i++)
        {
            history = await live.Dotwire.GetFromJsonAsync<JsonElement>($"/rooms/{live.Room}/messages?afterSeq=0&limit=50");
            if (history.GetProperty("messages").GetArrayLength() > 0) break;
            await Task.Delay(100);
        }
        var msg = history.GetProperty("messages")[0];
        Assert.Equal("mark/1", msg.GetProperty("senderId").GetString());
        Assert.Equal("x", msg.GetProperty("content").GetString());
    }

    [Fact]
    public async Task CloseRoom_StopsTokenRenewal()
    {
        using var live = await Start();
        Assert.Equal(HttpStatusCode.NoContent, (await live.Operator.DeleteAsync($"/v1/rooms/{live.Room}")).StatusCode);
        var c = live.Factory.CreateClient();
        Assert.Equal(HttpStatusCode.NotFound, (await c.PostAsJsonAsync($"/v1/rooms/{live.Room}/sessions", new { name = "mark", memberSecret = live.Secret })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await c.PostAsJsonAsync($"/v1/rooms/{live.Room}/sessions/1/refresh", new { name = "mark", memberSecret = live.Secret, leaseId = live.LeaseId })).StatusCode);
    }
}
