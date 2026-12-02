using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Dwa.Client.Engine;
using Dwa.Client.Local;
using Dwa.Client.Ui;
using Dwa.Protocol.Crypto;
using Dwa.Protocol.Events;
using Microsoft.Extensions.Time.Testing;

namespace Dwa.Tests;

public class UiServerTests
{
    private const string ExpectedCsp =
        "default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self'; font-src 'self'; connect-src 'self'; form-action 'self'; frame-ancestors 'none'; base-uri 'none'; require-trusted-types-for 'script'";

    private sealed class Rig : IAsyncDisposable
    {
        public required FakeRoomSession Session { get; init; }
        public required UiServer Server { get; init; }
        public HttpClient Http { get; } = new();
        public string Origin => $"http://127.0.0.1:{Server.Port}";

        public HttpRequestMessage Req(HttpMethod method, string path, object? body = null, bool token = true, string? origin = "", string? host = null)
        {
            var req = new HttpRequestMessage(method, Origin + path);
            if (token) req.Headers.Add("X-Dwa-Token", Server.Token);
            if (method != HttpMethod.Get && origin is not null) req.Headers.Add("Origin", origin.Length == 0 ? Origin : origin);
            if (host is not null) req.Headers.Host = host;
            if (body is not null) req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            return req;
        }

        public async Task<HttpResponseMessage> Send(HttpRequestMessage req) => await Http.SendAsync(req);

        public async ValueTask DisposeAsync()
        {
            Http.Dispose();
            await Server.DisposeAsync();
        }
    }

    private static async Task<Rig> StartAsync(bool bound = true, UiServer.JoinAndStart? join = null)
    {
        var session = new FakeRoomSession(new FakeTimeProvider(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero))) { IsHuman = true, Self = FakeRoomSession.Ui };
        var server = await UiServer.StartAsync(bound ? session : null, join, null, CancellationToken.None);
        return new Rig { Session = session, Server = server };
    }

    [Fact]
    public async Task Api_NoToken_403()
    {
        await using var rig = await StartAsync();
        using var res = await rig.Send(rig.Req(HttpMethod.Get, "/api/state", token: false));
        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
        using var wrong = rig.Req(HttpMethod.Get, "/api/state", token: false);
        wrong.Headers.Add("X-Dwa-Token", "not-the-token");
        using var res2 = await rig.Send(wrong);
        Assert.Equal(HttpStatusCode.Forbidden, res2.StatusCode);
    }

    [Fact]
    public async Task Api_WrongHost_403()
    {
        await using var rig = await StartAsync();
        using var res = await rig.Send(rig.Req(HttpMethod.Get, "/api/state", host: $"localhost:{rig.Server.Port}"));
        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
        using var rebind = await rig.Send(rig.Req(HttpMethod.Get, "/api/state", host: "evil.example"));
        Assert.Equal(HttpStatusCode.Forbidden, rebind.StatusCode);
    }

    [Fact]
    public async Task Post_WrongOrigin_403()
    {
        await using var rig = await StartAsync();
        var body = new { taskIds = new[] { "t1" } };
        using var evil = await rig.Send(rig.Req(HttpMethod.Post, "/api/approve", body, origin: "http://evil.example"));
        Assert.Equal(HttpStatusCode.Forbidden, evil.StatusCode);
        using var none = await rig.Send(rig.Req(HttpMethod.Post, "/api/approve", body, origin: null));
        Assert.Equal(HttpStatusCode.Forbidden, none.StatusCode);
        Assert.Empty(rig.Session.Posted);
    }

    [Fact]
    public async Task Static_HasCspHeaderExact()
    {
        await using var rig = await StartAsync();
        foreach (var path in new[] { "/", "/app.js", "/md.js", "/app.css", "/fonts/InterVariable.woff2", "/nope", "/api/state" })
        {
            using var res = await rig.Send(rig.Req(HttpMethod.Get, path, token: false));
            Assert.Equal(ExpectedCsp, Assert.Single(res.Headers.GetValues("Content-Security-Policy")));
            Assert.Equal("nosniff", Assert.Single(res.Headers.GetValues("X-Content-Type-Options")));
            Assert.Equal("no-referrer", Assert.Single(res.Headers.GetValues("Referrer-Policy")));
            Assert.Equal("no-store", Assert.Single(res.Headers.GetValues("Cache-Control")));
        }
        using var index = await rig.Send(rig.Req(HttpMethod.Get, "/", token: false));
        Assert.Equal(HttpStatusCode.OK, index.StatusCode);
        Assert.StartsWith("text/html", index.Content.Headers.ContentType!.ToString());
        using var js = await rig.Send(rig.Req(HttpMethod.Get, "/app.js", token: false));
        Assert.StartsWith("text/javascript", js.Content.Headers.ContentType!.ToString());
        using var font = await rig.Send(rig.Req(HttpMethod.Get, "/fonts/InterVariable.woff2", token: false));
        Assert.Equal("font/woff2", font.Content.Headers.ContentType!.ToString());
    }

    [Fact]
    public async Task Approve_PostsHumanEvent()
    {
        await using var rig = await StartAsync();
        using var res = await rig.Send(rig.Req(HttpMethod.Post, "/api/approve", new { taskIds = new[] { "t1", "t2" } }));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var e = Assert.Single(rig.Session.Posted);
        Assert.Equal(EventTypes.TaskApprove, e.T);
        Assert.True(e.Human);
        Assert.Equal(["t1", "t2"], e.TaskIds!);
    }

    [Fact]
    public async Task Pause_All_PostsHumanEvent()
    {
        await using var rig = await StartAsync();
        using var res = await rig.Send(rig.Req(HttpMethod.Post, "/api/pause", new { target = "*" }));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var e = Assert.Single(rig.Session.Posted);
        Assert.Equal(EventTypes.Pause, e.T);
        Assert.Equal("*", e.Target);
        Assert.True(e.Human);
        using var resume = await rig.Send(rig.Req(HttpMethod.Post, "/api/resume", new { target = "*" }));
        Assert.Equal(EventTypes.Resume, rig.Session.Posted[^1].T);
        Assert.True(rig.Session.Posted[^1].Human);
    }

    [Fact]
    public async Task Drop_Edit_Note_Brief_PostHumanEvents()
    {
        await using var rig = await StartAsync();
        await rig.Send(rig.Req(HttpMethod.Post, "/api/drop", new { taskId = "t1", reason = "dup" }));
        await rig.Send(rig.Req(HttpMethod.Post, "/api/edit", new { taskId = "t1", title = "new", prio = 1 }));
        await rig.Send(rig.Req(HttpMethod.Post, "/api/note", new { text = "hello", to = "bob" }));
        await rig.Send(rig.Req(HttpMethod.Post, "/api/brief", new { text = "the brief" }));
        Assert.Equal([EventTypes.TaskDrop, EventTypes.TaskEdit, EventTypes.Note, EventTypes.Brief], rig.Session.Posted.Select(p => p.T));
        Assert.All(rig.Session.Posted, p => Assert.True(p.Human));
        Assert.Equal("dup", rig.Session.Posted[0].Reason);
        Assert.Equal(("new", 1), (rig.Session.Posted[1].Title, rig.Session.Posted[1].Prio));
        Assert.Equal(("hello", "bob"), (rig.Session.Posted[2].Text, rig.Session.Posted[2].To));
    }

    [Fact]
    public async Task Post_InvalidBody_400()
    {
        await using var rig = await StartAsync();
        using var empty = await rig.Send(rig.Req(HttpMethod.Post, "/api/approve", new { taskIds = Array.Empty<string>() }));
        Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
        using var bad = rig.Req(HttpMethod.Post, "/api/pause");
        bad.Content = new StringContent("{nope", Encoding.UTF8, "application/json");
        using var res = await rig.Send(bad);
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        Assert.Empty(rig.Session.Posted);
    }

    [Fact]
    public async Task Join_WhenBound_409()
    {
        var called = false;
        await using var rig = await StartAsync(join: (_, _, _, _) =>
        {
            called = true;
            throw new InvalidOperationException();
        });
        using var res = await rig.Send(rig.Req(HttpMethod.Post, "/api/join", new { link = "https://x.example/join/00000000-0000-0000-0000-000000000001#AAAA", password = "pw", name = "mark" }));
        Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
        Assert.False(called);
    }

    [Fact]
    public async Task Join_WhenUnbound_StartsSessionAndLaterJoin409()
    {
        var session = new FakeRoomSession(new FakeTimeProvider()) { IsHuman = true };
        string? seenPassword = null;
        await using var rig = await StartAsync(bound: false, join: (link, password, name, _) =>
        {
            seenPassword = password;
            return Task.FromResult<IRoomSession>(session);
        });
        using var before = await rig.Send(rig.Req(HttpMethod.Get, "/api/state"));
        Assert.False(JsonDocument.Parse(await before.Content.ReadAsStringAsync()).RootElement.GetProperty("bound").GetBoolean());
        var link = new InviteLink(new Uri("https://dwa.example/"), Guid.NewGuid(), new byte[32]).ToString();
        using var bad = await rig.Send(rig.Req(HttpMethod.Post, "/api/join", new { link = "nonsense", password = "pw", name = "mark" }));
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        using var ok = await rig.Send(rig.Req(HttpMethod.Post, "/api/join", new { link, password = "correct horse", name = "mark" }));
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal("correct horse", seenPassword);
        using var after = await rig.Send(rig.Req(HttpMethod.Get, "/api/state"));
        Assert.True(JsonDocument.Parse(await after.Content.ReadAsStringAsync()).RootElement.GetProperty("bound").GetBoolean());
        using var again = await rig.Send(rig.Req(HttpMethod.Post, "/api/join", new { link, password = "correct horse", name = "mark" }));
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
    }

    [Fact]
    public async Task Post_OriginNull_403()
    {
        await using var rig = await StartAsync();
        using var res = await rig.Send(rig.Req(HttpMethod.Post, "/api/approve", new { taskIds = new[] { "t1" } }, origin: "null"));
        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
        Assert.Empty(rig.Session.Posted);
    }

    [Fact]
    public async Task Stop_WithOpenEventStream_ReturnsPromptly()
    {
        var rig = await StartAsync();
        using var req = rig.Req(HttpMethod.Get, "/api/events");
        using var res = await rig.Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
        await using var stream = await res.Content.ReadAsStreamAsync();
        using var reader = new StreamReader(stream);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Assert.Equal("event: state", await reader.ReadLineAsync(timeout.Token));
        var stop = rig.DisposeAsync().AsTask();
        Assert.Same(stop, await Task.WhenAny(stop, Task.Delay(TimeSpan.FromSeconds(5))));
        await stop;
    }

    [Fact]
    public async Task JoinRetry_AfterStartFailure_DoesNotRejoin()
    {
        var session = new FakeRoomSession(new FakeTimeProvider());
        var saved = new Dictionary<Guid, RoomSecrets>();
        int joins = 0, starts = 0, binds = 0;
        var steps = new UiCommand.JoinSteps(
            id => saved.GetValueOrDefault(id),
            (link, _, name, _) =>
            {
                joins++;
                var secrets = new RoomSecrets(link.Server, link.RoomId, "r", new byte[32], new byte[32], name, "ms");
                saved[link.RoomId] = secrets;
                return Task.FromResult(secrets);
            },
            _ => binds++,
            (_, _) => ++starts == 1 ? throw new HttpRequestException() : Task.FromResult<IRoomSession>(session));
        var link = new InviteLink(new Uri("https://dwa.example/"), Guid.NewGuid(), new byte[32]);
        await Assert.ThrowsAsync<HttpRequestException>(() => UiCommand.JoinAsync(link, "pw", "mark", steps, CancellationToken.None));
        var got = await UiCommand.JoinAsync(link, "pw", "mark", steps, CancellationToken.None);
        Assert.Same(session, got);
        Assert.Equal(1, joins);
        Assert.Equal(2, starts);
        Assert.Equal(2, binds);
    }

    [Fact]
    public async Task State_DoesNotContainSecrets()
    {
        await using var rig = await StartAsync();
        rig.Session.OpenTask("t1", "first", detail: "do it");
        rig.Session.ClaimFor(FakeRoomSession.Bob, "src/a.cs", "t1");
        rig.Session.Note(FakeRoomSession.Bob, "<img src=x onerror=alert(1)>");
        rig.Session.Pause("*");
        using var res = await rig.Send(rig.Req(HttpMethod.Get, "/api/state"));
        var json = await res.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        foreach (var banned in new[] { "roomSecret", "passwordKey", "memberSecret", "pwKey", "pwAuth", "token" })
            Assert.DoesNotContain(banned, json, StringComparison.OrdinalIgnoreCase);
        var root = JsonDocument.Parse(json).RootElement;
        Assert.True(root.GetProperty("bound").GetBoolean());
        Assert.Equal("hackroom", root.GetProperty("roomName").GetString());
        Assert.False(root.TryGetProperty("name", out _));
        Assert.Equal("t1", root.GetProperty("tasks")[0].GetProperty("id").GetString());
        Assert.Equal("open", root.GetProperty("tasks")[0].GetProperty("status").GetString());
        Assert.Equal("src/a.cs", root.GetProperty("claims")[0].GetProperty("pattern").GetString());
        Assert.Contains("<img src=x onerror=alert(1)>", json.Replace("\\u003C", "<").Replace("\\u003E", ">"));
        Assert.Equal("*", root.GetProperty("pauses")[0].GetProperty("target").GetString());
    }

    [Fact]
    public async Task State_MarksStaleClaims_AndPeopleAreSorted()
    {
        await using var rig = await StartAsync();
        rig.Session.ClaimFor(FakeRoomSession.Bob, "src/a.cs");
        rig.Session.ClaimFor(FakeRoomSession.Mark, "src/b.cs");
        rig.Session.Absent[FakeRoomSession.Bob.Sender] = DateTimeOffset.UtcNow - TimeSpan.FromMinutes(30);
        rig.Session.Absent[FakeRoomSession.Mark.Sender] = null;
        using var res = await rig.Send(rig.Req(HttpMethod.Get, "/api/state"));
        var root = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;
        var claims = root.GetProperty("claims").EnumerateArray().ToDictionary(c => c.GetProperty("pattern").GetString()!, c => c.GetProperty("stale").GetBoolean());
        Assert.True(claims["src/a.cs"]);
        Assert.False(claims["src/b.cs"]);
        var people = root.GetProperty("people").EnumerateArray().Select(p => p.GetProperty("person").GetString()).ToList();
        Assert.Equal(people.Order(StringComparer.Ordinal).ToList(), people);
    }

    [Fact]
    public async Task Events_StreamsStateOnChange()
    {
        await using var rig = await StartAsync();
        using var req = rig.Req(HttpMethod.Get, "/api/events");
        using var res = await rig.Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead);
        Assert.StartsWith("text/event-stream", res.Content.Headers.ContentType!.ToString());
        await using var stream = await res.Content.ReadAsStreamAsync();
        using var reader = new StreamReader(stream);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Assert.Equal("event: state", await reader.ReadLineAsync(timeout.Token));
        Assert.StartsWith("data: ", await reader.ReadLineAsync(timeout.Token));
        await reader.ReadLineAsync(timeout.Token);
        rig.Session.Note(FakeRoomSession.Bob, "ping");
        Assert.Equal("event: state", await reader.ReadLineAsync(timeout.Token));
        var data = await reader.ReadLineAsync(timeout.Token);
        Assert.Contains("ping", data);
    }
}
