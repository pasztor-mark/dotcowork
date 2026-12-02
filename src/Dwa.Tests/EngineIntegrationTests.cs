using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Dwa.Client.Engine;
using Dwa.Client.Local;
using Dwa.Client.Net;
using Dwa.Protocol.Crypto;
using Dwa.Protocol.Events;
using Microsoft.Extensions.Time.Testing;

namespace Dwa.Tests;

public class EngineIntegrationTests
{
    private sealed class CountingHandler(HttpMessageHandler inner, string suffix) : DelegatingHandler(inner)
    {
        public int Count;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith(suffix, StringComparison.Ordinal)) Interlocked.Increment(ref Count);
            return base.SendAsync(request, ct);
        }
    }

    private sealed class GatedHistoryHandler() : DelegatingHandler(new SocketsHttpHandler())
    {
        public readonly TaskCompletionSource Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Uri? FirstHistory;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Get && request.RequestUri!.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal))
            {
                Interlocked.CompareExchange(ref FirstHistory, request.RequestUri, null);
                await Gate.Task.WaitAsync(ct);
            }
            return await base.SendAsync(request, ct);
        }
    }

    private sealed class SleepyTime(DateTimeOffset start) : FakeTimeProvider(start)
    {
        public TimeSpan Skew { get; set; }

        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + Skew;
    }

    private sealed class FirstPostUnauthorized() : DelegatingHandler(new SocketsHttpHandler())
    {
        public int Rejected;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal)
                && Interlocked.CompareExchange(ref Rejected, 1, 0) == 0)
                return new HttpResponseMessage(System.Net.HttpStatusCode.Unauthorized);
            return await base.SendAsync(request, ct);
        }
    }

    private sealed class Rig : IAsyncDisposable
    {
        public required JoinFactory Factory { get; init; }
        public required Uri Dotwire { get; init; }
        public required RoomSecrets Secrets { get; init; }
        public List<RoomSession> Sessions { get; } = [];

        public async Task<RoomSession> Start(string? cacheDir = null, TimeProvider? time = null, HttpMessageHandler? join = null,
            HttpMessageHandler? dotwire = null, bool waitCaughtUp = true)
        {
            var s = await RoomSession.StartAsync(Secrets, false, new RoomSessionOptions
            {
                Time = time ?? TimeProvider.System,
                JoinHandler = join ?? Factory.Server.CreateHandler(),
                DotwireHandler = dotwire,
                DotwireBase = Dotwire,
                CacheDir = cacheDir ?? Directory.CreateTempSubdirectory("dwa-cache-").FullName,
            }, CancellationToken.None);
            Sessions.Add(s);
            if (waitCaughtUp) await s.CaughtUp.WaitAsync(TimeSpan.FromSeconds(10));
            return s;
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var s in Sessions) await s.DisposeAsync();
            Factory.Dispose();
        }
    }

    private static async Task<Rig> NewRig()
    {
        var url = Environment.GetEnvironmentVariable("DWA_DEV_DOTWIRE");
        if (string.IsNullOrEmpty(url)) Assert.Skip("DWA_DEV_DOTWIRE not set");
        var pem = File.ReadAllText(Environment.GetEnvironmentVariable("DWA_DEV_KEY") ?? throw new InvalidOperationException("DWA_DEV_KEY not set"));
        var f = new JoinFactory(dotwireUrl: url, pem: pem);
        var server = f.Server.BaseAddress;
        var roomId = Guid.NewGuid();
        var secret = RoomCrypto.NewSecret();
        const string password = "correct horse battery";
        var join = new JoinClient(new HttpClient(f.Server.CreateHandler()) { BaseAddress = server });
        await join.CreateRoomAsync(f.OperatorKey, roomId, "it-room", RoomCrypto.Verifier(RoomCrypto.LinkAuth(secret)),
            RoomCrypto.Verifier(RoomCrypto.PasswordAuth(password, roomId)), CancellationToken.None);
        var configDir = Directory.CreateTempSubdirectory("dwa-cfg-").FullName;
        var secrets = await JoinFlow.JoinAsync(new InviteLink(server, roomId, secret), password, "mark", f.Server.CreateHandler(), configDir, CancellationToken.None);
        Assert.NotNull(SecretStore.Load(roomId, configDir));
        Assert.Equal("it-room", secrets.RoomName);
        return new Rig { Factory = f, Dotwire = new Uri(url), Secrets = secrets };
    }

    private static RoomEvent Note(string text) => new() { T = EventTypes.Note, Text = text };

    private static async Task Eventually(Func<bool> condition, TimeSpan within, string what)
    {
        var deadline = DateTime.UtcNow + within;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail($"timed out: {what}");
            await Task.Delay(25);
        }
    }

    private static T Locked<T>(IRoomSession s, Func<T> read)
    {
        lock (s.SyncRoot) return read();
    }

    [Fact]
    public async Task TwoSessions_SeeSameState()
    {
        await using var rig = await NewRig();
        var a = await rig.Start();
        var b = await rig.Start();
        Assert.NotEqual(a.Self.Sender, b.Self.Sender);
        await a.PostAsync(new RoomEvent { T = EventTypes.Brief, Text = "build the thing" }, CancellationToken.None);
        await Eventually(() => Locked(b, () => b.State.Brief) == "build the thing", TimeSpan.FromSeconds(3), "B sees brief");
        Assert.NotNull(Locked(a, () => a.AbsentSince["nobody/1"]));
        await Eventually(() => Locked(a, () => a.AbsentSince[b.Self.Sender]) is null, TimeSpan.FromSeconds(3), "A sees B present");
    }

    [Fact]
    public async Task ClaimPaths_RaceOneWinner()
    {
        await using var rig = await NewRig();
        var a = await rig.Start();
        var b = await rig.Start();
        var results = await Task.WhenAll(
            a.ClaimPathsAsync(["src/a.ts"], null, null, CancellationToken.None),
            b.ClaimPathsAsync(["src/a.ts"], null, null, CancellationToken.None));
        Assert.Single(results, r => r.Result == ClaimResult.Granted);
        var winner = results[0].Result == ClaimResult.Granted ? a : b;
        var lost = Assert.Single(results, r => r.Result == ClaimResult.Lost);
        Assert.Equal(winner.Self.Sender, lost.Holder);
        await Eventually(() => Locked(a, () => a.State.Claims.Count) == 1 && Locked(b, () => b.State.Claims.Count) == 1,
            TimeSpan.FromSeconds(3), "both fold both claims");
        Assert.Equal(Locked(a, () => a.State.Claims.Single()), Locked(b, () => b.State.Claims.Single()));
        Assert.Equal(winner.Self, Locked(a, () => a.State.Claims.Single().Holder));
    }

    [Fact]
    public async Task Engine_ResumesAfterSseDrop_NoGapsNoDupes()
    {
        await using var rig = await NewRig();
        var cache = Directory.CreateTempSubdirectory("dwa-cache-").FullName;
        var a = await rig.Start(cache);
        var b = await rig.Start();
        var ids = new List<string>();
        for (var i = 0; i < 20; i++)
        {
            if (i == 10) a.ForceReconnect();
            var e = Note($"n{i}") with { Id = Guid.NewGuid().ToString("D") };
            ids.Add(e.Id);
            await b.PostAsync(e, CancellationToken.None);
        }
        await Eventually(() => Locked(a, () => ids.All(a.State.SeenIds.Contains)), TimeSpan.FromSeconds(10), "A folds all 20");
        Assert.Equal(20, Locked(a, () => a.State.Feed.Count(f => f.Type == EventTypes.Note)));
        var cached = File.ReadAllLines(Path.Combine(cache, "events.jsonl"))
            .Select(l => JsonDocument.Parse(l).RootElement.GetProperty("event").GetProperty("id").GetString()!)
            .Where(ids.Contains).ToList();
        Assert.Equal(20, cached.Count);
        Assert.Equal(20, cached.Distinct().Count());
    }

    [Fact]
    public async Task Token_RefreshedBeforeExpiry()
    {
        await using var rig = await NewRig();
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var counting = new CountingHandler(rig.Factory.Server.CreateHandler(), "/refresh");
        var a = await rig.Start(time: time, join: counting);
        Assert.Equal(0, counting.Count);
        time.Advance(TimeSpan.FromMinutes(14));
        await Eventually(() => Volatile.Read(ref counting.Count) >= 1, TimeSpan.FromSeconds(5), "refresh called");
        Assert.True(await a.PostAndWaitAsync(Note("after refresh"), TimeSpan.FromSeconds(3), CancellationToken.None));
        await Task.Delay(300);
        Assert.Equal(1, counting.Count);
    }

    [Fact]
    public async Task Token_RefreshedWithinOneSliceAfterWallClockJump()
    {
        await using var rig = await NewRig();
        var time = new SleepyTime(DateTimeOffset.UtcNow);
        var counting = new CountingHandler(rig.Factory.Server.CreateHandler(), "/refresh");
        await rig.Start(time: time, join: counting);
        time.Skew = TimeSpan.FromMinutes(20);
        time.Advance(TimeSpan.FromSeconds(30));
        await Eventually(() =>
        {
            time.Advance(TimeSpan.FromSeconds(1));
            return Volatile.Read(ref counting.Count) >= 1;
        }, TimeSpan.FromSeconds(5), "refresh after wake");
    }

    [Fact]
    public async Task Send401_RefreshesAndRetries()
    {
        await using var rig = await NewRig();
        var counting = new CountingHandler(rig.Factory.Server.CreateHandler(), "/refresh");
        var dotwire = new FirstPostUnauthorized();
        var a = await rig.Start(join: counting, dotwire: dotwire);
        Assert.True(await a.PostAndWaitAsync(Note("after 401"), TimeSpan.FromSeconds(5), CancellationToken.None));
        Assert.Equal(1, dotwire.Rejected);
        Assert.Equal(1, Volatile.Read(ref counting.Count));
    }

    [Fact]
    public void ErrorThrottle_OncePerMinutePerKind()
    {
        var time = new FakeTimeProvider();
        var throttle = new ErrorThrottle(time);
        Assert.True(throttle.ShouldReport("dotwire 503"));
        Assert.False(throttle.ShouldReport("dotwire 503"));
        Assert.True(throttle.ShouldReport("IOException"));
        time.Advance(TimeSpan.FromSeconds(59));
        Assert.False(throttle.ShouldReport("dotwire 503"));
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(throttle.ShouldReport("dotwire 503"));
    }

    [Fact]
    public async Task Restart_UsesCache()
    {
        await using var rig = await NewRig();
        var cache = Directory.CreateTempSubdirectory("dwa-cache-").FullName;
        var a = await rig.Start(cache);
        var b = await rig.Start();
        Assert.True(await b.PostAndWaitAsync(Note("one"), TimeSpan.FromSeconds(3), CancellationToken.None));
        await Eventually(() => Locked(a, () => a.State.Feed.Count) == 1, TimeSpan.FromSeconds(3), "A folds note");
        var lastSeq = Locked(a, () => a.State.LastSeq);
        await a.DisposeAsync();
        rig.Sessions.Remove(a);

        var gated = new GatedHistoryHandler();
        var restarted = await rig.Start(cache, dotwire: gated, waitCaughtUp: false);
        Assert.Equal(lastSeq, Locked(restarted, () => restarted.State.LastSeq));
        Assert.False(restarted.CaughtUp.IsCompleted);
        gated.Gate.SetResult();
        await restarted.CaughtUp.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains("afterSeq=0&", gated.FirstHistory!.Query);
        Assert.Equal(1, Locked(restarted, () => restarted.State.Feed.Count));
    }

    [Fact]
    public async Task OutOfOrderDelivery_FoldsInSeqOrder()
    {
        await using var rig = await NewRig();
        var a = await rig.Start();
        var key = RoomCrypto.RoomKey(rig.Secrets.RoomSecret, rig.Secrets.PasswordKey);
        string Seal(RoomEvent e) => Envelope.Seal(key, rig.Secrets.RoomId, "anna/1",
            EventCodec.Encode(e with { Id = Guid.NewGuid().ToString("D"), Sid = "AAAAAAAAAAAAAAAAAAAAAA" }));
        const long high = 1L << 50;
        var now = DateTimeOffset.UtcNow;
        a.Ingest([(high, "anna/1", now, Seal(Note("later")))]);
        a.Ingest([(high - 1, "anna/1", now, Seal(new RoomEvent { T = EventTypes.Brief, Text = "earlier" }))]);
        Assert.Equal("earlier", Locked(a, () => a.State.Brief));
        Assert.Equal([high - 1, high], Locked(a, () => a.State.Feed.Select(f => f.Seq).ToArray()));
    }

    [Fact]
    public async Task ReconnectLongAfterDrop_StillRefetchesBelowLastLiveSeq()
    {
        await using var rig = await NewRig();
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var a = await rig.Start(time: time);
        var key = RoomCrypto.RoomKey(rig.Secrets.RoomSecret, rig.Secrets.PasswordKey);
        string Seal(RoomEvent e) => Envelope.Seal(key, rig.Secrets.RoomId, "anna/1",
            EventCodec.Encode(e with { Id = Guid.NewGuid().ToString("D"), Sid = "AAAAAAAAAAAAAAAAAAAAAA" }));
        const long high = 1L << 50;
        a.Ingest([(high - 10, "anna/1", DateTimeOffset.UtcNow, Seal(Note("old")))], live: true);
        time.Advance(TimeSpan.FromSeconds(6));
        a.Ingest([(high, "anna/1", DateTimeOffset.UtcNow, Seal(Note("last before drop")))], live: true);
        time.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(high - 10, a.ResumePoint());
        time.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(high - 10, a.ResumePoint());
    }

    [Fact]
    public async Task ServerSeesOnlyCiphertext()
    {
        await using var rig = await NewRig();
        var a = await rig.Start();
        const string brief = "top secret brief text";
        Assert.True(await a.PostAndWaitAsync(new RoomEvent { T = EventTypes.Brief, Text = brief }, TimeSpan.FromSeconds(3), CancellationToken.None));

        using var http = new HttpClient { BaseAddress = rig.Dotwire };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", a.Token);
        var page = await http.GetFromJsonAsync<JsonElement>($"/rooms/{rig.Secrets.RoomId}/messages?afterSeq=0&limit=100");
        var contents = page.GetProperty("messages").EnumerateArray().Select(m => m.GetProperty("content").GetString()!).ToList();
        Assert.NotEmpty(contents);
        Assert.All(contents, c =>
        {
            Assert.StartsWith("dwa1.", c);
            Assert.DoesNotContain(brief, c);
        });
    }
}
