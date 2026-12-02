using System.Security.Cryptography;
using System.Text.Json;
using Dwa.Client.Local;
using Dwa.Client.Net;
using Dwa.Protocol;
using Dwa.Protocol.Crypto;
using Dwa.Protocol.Events;
using Dwa.Protocol.Fold;
using FoldOps = Dwa.Protocol.Fold.Fold;

namespace Dwa.Client.Engine;

internal sealed class ErrorThrottle(TimeProvider time)
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);
    private readonly Dictionary<string, DateTimeOffset> _last = [];

    public bool ShouldReport(string kind)
    {
        var now = time.GetUtcNow();
        lock (_last)
        {
            if (_last.TryGetValue(kind, out var at) && now - at < Interval) return false;
            _last[kind] = now;
            return true;
        }
    }
}

internal sealed class RoomSessionOptions
{
    public TimeProvider Time { get; init; } = TimeProvider.System;
    public HttpMessageHandler? JoinHandler { get; init; }
    public HttpMessageHandler? DotwireHandler { get; init; }
    public Uri? DotwireBase { get; init; }
    public string? CacheDir { get; init; }
}

public sealed class RoomSession : IRoomSession, IAsyncDisposable
{
    private sealed record Lease(SessionLease Server, string Sid, string Token, DateTimeOffset LocalExpiry);

    private const int HistoryLimit = 100;
    private const int SendRetries = 3;
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan ClaimWait = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ReorderWindow = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MinRefreshDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RefreshSlice = TimeSpan.FromSeconds(30);

    private readonly RoomSecrets _secrets;
    private readonly TimeProvider _time;
    private readonly byte[] _key;
    private readonly HttpClient _joinHttp;
    private readonly HttpClient _dotwireHttp;
    private readonly JoinClient _join;
    private readonly DotwireClient _dotwire;
    private readonly EventCache _cache;
    private readonly Presence _presence;
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource _caughtUp = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile Lease _lease = null!;
    private CancellationTokenSource? _stream;
    private readonly Lock _ingestGate = new();
    private readonly SortedDictionary<long, CacheLine> _log = [];
    private readonly HashSet<long> _received = [];
    private readonly List<(long Seq, DateTimeOffset At)> _recent = [];
    private long _settled;
    private Task _follow = Task.CompletedTask;
    private Task _refresh = Task.CompletedTask;
    private volatile bool _revoked;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly ErrorThrottle _errors;

    public RoomState State { get; private set; } = new();
    public SessionRef Self
    {
        get
        {
            var lease = _lease;
            return new SessionRef(lease.Server.SenderId, lease.Sid);
        }
    }
    public string Name => _secrets.Name;
    public string RoomName => string.IsNullOrWhiteSpace(_secrets.RoomName) ? _secrets.RoomId.ToString("D") : _secrets.RoomName;
    public Guid RoomId => _secrets.RoomId;
    public bool IsHuman { get; }
    public bool Revoked => _revoked;
    public IReadOnlyDictionary<string, DateTimeOffset?> AbsentSince => _presence;
    public object SyncRoot { get; } = new();
    public event Action? Changed;

    internal Task CaughtUp => _caughtUp.Task;
    internal string Token => _lease.Token;

    private RoomSession(RoomSecrets secrets, bool isHuman, RoomSessionOptions options)
    {
        _secrets = secrets;
        IsHuman = isHuman;
        _time = options.Time;
        _key = RoomCrypto.RoomKey(secrets.RoomSecret, secrets.PasswordKey);
        _presence = new Presence(_time.GetUtcNow());
        _errors = new ErrorThrottle(_time);
        _joinHttp = new HttpClient(options.JoinHandler ?? new SocketsHttpHandler(), options.JoinHandler is null)
        {
            BaseAddress = secrets.Server,
            Timeout = TimeSpan.FromSeconds(30),
        };
        _dotwireHttp = new HttpClient(options.DotwireHandler ?? new SocketsHttpHandler(), options.DotwireHandler is null)
        {
            BaseAddress = options.DotwireBase ?? secrets.Server,
            Timeout = Timeout.InfiniteTimeSpan,
        };
        _join = new JoinClient(_joinHttp);
        _dotwire = new DotwireClient(_dotwireHttp, _ => ValueTask.FromResult(_lease.Token));
        _cache = new EventCache(options.CacheDir ?? DwaPaths.CacheDir(secrets.RoomId));
    }

    public static Task<RoomSession> StartAsync(RoomSecrets secrets, bool isHuman, CancellationToken ct) =>
        StartAsync(secrets, isHuman, new RoomSessionOptions(), ct);

    internal static async Task<RoomSession> StartAsync(RoomSecrets secrets, bool isHuman, RoomSessionOptions options, CancellationToken ct)
    {
        var session = new RoomSession(secrets, isHuman, options);
        try
        {
            await session.NewLeaseAsync(ct);
            session.LoadCache();
            session._follow = Task.Run(() => session.FollowAsync(session._stop.Token));
            session._refresh = Task.Run(() => session.RefreshLoopAsync(session._stop.Token));
            return session;
        }
        catch
        {
            await session.DisposeAsync();
            throw;
        }
    }

    internal void ForceReconnect()
    {
        try
        {
            Volatile.Read(ref _stream)?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task NewLeaseAsync(CancellationToken ct)
    {
        var lease = await _join.CreateSessionAsync(_secrets.RoomId, _secrets.Name, _secrets.MemberSecret, ct);
        _lease = new Lease(lease, B64Url.Encode(RandomNumberGenerator.GetBytes(16)), lease.Token, LocalExpiry(lease.ExpiresAt));
    }

    private DateTimeOffset LocalExpiry(DateTimeOffset serverExpiry) => _time.GetUtcNow() + (serverExpiry - DateTimeOffset.UtcNow);

    private void LoadCache()
    {
        lock (SyncRoot)
        {
            var lines = _cache.Load();
            foreach (var line in lines)
                if (_received.Add(line.Seq)) _log[line.Seq] = line;
            Rebuild();
            _settled = ReorderFloor(lines);
        }
    }

    private async Task RefreshLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && !_revoked)
        {
            try
            {
                var lease = _lease;
                var earliest = _time.GetUtcNow() + MinRefreshDelay;
                while (ReferenceEquals(lease, _lease))
                {
                    var now = _time.GetUtcNow();
                    var due = lease.LocalExpiry - RefreshMargin - now;
                    var floor = earliest - now;
                    var wait = due > floor ? due : floor;
                    if (wait <= TimeSpan.Zero) break;
                    await Task.Delay(wait < RefreshSlice ? wait : RefreshSlice, _time, ct);
                }
                await RefreshAsync(lease, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (JoinException ex) when (ex.Status is 401 or 404)
            {
                return;
            }
            catch (Exception)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(10), ct);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    private async Task RefreshAsync(Lease seen, CancellationToken ct)
    {
        await _refreshGate.WaitAsync(ct);
        try
        {
            if (!ReferenceEquals(seen, _lease) || _revoked) return;
            try
            {
                var r = await _join.RefreshAsync(_secrets.RoomId, seen.Server.Slot, _secrets.Name, _secrets.MemberSecret, seen.Server.LeaseId, ct);
                _lease = seen with { Token = r.Token, LocalExpiry = LocalExpiry(r.ExpiresAt) };
            }
            catch (JoinException ex) when (ex.Kind == "slot_taken")
            {
                await NewLeaseAsync(ct);
                Console.Error.WriteLine($"dcw: identity changed to {_lease.Server.SenderId}");
                ForceReconnect();
                RaiseChanged();
            }
            catch (JoinException ex) when (ex.Status is 401 or 404)
            {
                MarkRevoked();
                throw;
            }
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    private void ReportStreamError(Exception e)
    {
        var kind = e is DotwireException d ? $"dotwire {d.Status}" : e.GetType().Name;
        if (_errors.ShouldReport(kind)) Console.Error.WriteLine($"dcw: room stream error ({kind}); reconnecting");
    }

    private void MarkRevoked()
    {
        if (_revoked) return;
        _revoked = true;
        Console.Error.WriteLine("dcw: removed from room");
        RaiseChanged();
    }

    private async Task FollowAsync(CancellationToken ct)
    {
        var backoff = TimeSpan.FromSeconds(1);
        while (!ct.IsCancellationRequested && !_revoked)
        {
            using var stream = CancellationTokenSource.CreateLinkedTokenSource(ct);
            Volatile.Write(ref _stream, stream);
            var lease = _lease;
            try
            {
                await CatchUpAsync(stream.Token);
                _caughtUp.TrySetResult();
                long resume;
                lock (_ingestGate) resume = ResumeFrom();
                await foreach (var e in _dotwire.StreamAsync(_secrets.RoomId, resume, stream.Token))
                {
                    if (Handle(e)) backoff = TimeSpan.FromSeconds(1);
                    if (_revoked) break;
                }
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                if (!stream.IsCancellationRequested) ReportStreamError(e);
                if (e is DotwireException { Status: 401 })
                {
                    try
                    {
                        await RefreshAsync(lease, ct);
                    }
                    catch (Exception) when (!ct.IsCancellationRequested)
                    {
                    }
                }
            }
            catch (Exception)
            {
                return;
            }
            Volatile.Write(ref _stream, null);
            if (_revoked) return;
            try
            {
                await Task.Delay(backoff, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, MaxBackoff.Ticks));
        }
    }

    private bool Handle(SseEvent e)
    {
        try
        {
            switch (e.Event)
            {
                case "message":
                    var m = JsonSerializer.Deserialize(e.Data, ClientJson.Default.SseMessage);
                    if (m is null) return false;
                    Ingest([(m.Seq, m.SenderId, m.Time, m.Content)], live: true);
                    return true;
                case "presence":
                    var p = JsonSerializer.Deserialize(e.Data, ClientJson.Default.SsePresence);
                    if (p is null) return false;
                    lock (SyncRoot) _presence.Apply(p.Joined ?? [], p.Left ?? [], _time.GetUtcNow());
                    RaiseChanged();
                    return true;
                case "revoked":
                    MarkRevoked();
                    return true;
                default:
                    return true;
            }
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private async Task CatchUpAsync(CancellationToken ct)
    {
        long after;
        lock (_ingestGate) after = ResumeFrom();
        HistoryPage page;
        do
        {
            page = await _dotwire.HistoryAsync(_secrets.RoomId, after, HistoryLimit, ct);
            Ingest(page.Messages.Select(m => (m.Seq, m.SenderId, m.Time, m.Content)));
            if (page.Messages.Count == 0) continue;
            after = page.Messages.Max(m => m.Seq);
            lock (_ingestGate) _settled = Math.Max(_settled, after);
        } while (page.HasMore && page.Messages.Count > 0);
    }

    private async Task SettleAsync(CancellationToken ct)
    {
        try
        {
            await CatchUpAsync(ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
        }
    }

    internal static long ReorderFloor(IReadOnlyList<CacheLine> lines)
    {
        if (lines.Count == 0) return 0;
        var windowStart = lines.Max(l => l.Time) - ReorderWindow;
        return lines.Where(l => l.Time < windowStart).Select(l => l.Seq).DefaultIfEmpty(0).Max();
    }

    internal long ResumePoint()
    {
        lock (_ingestGate) return ResumeFrom();
    }

    private long ResumeFrom()
    {
        if (_recent.Count == 0) return _settled;
        var windowStart = _recent.Max(r => r.At) - ReorderWindow;
        foreach (var r in _recent)
            if (r.At < windowStart) _settled = Math.Max(_settled, r.Seq);
        _recent.RemoveAll(r => r.At < windowStart);
        return _settled;
    }

    private void Rebuild()
    {
        var state = new RoomState { Unreadable = State.Unreadable, Unknown = State.Unknown };
        foreach (var l in _log.Values) FoldOps.Apply(state, l.Seq, l.Sender, l.Time, l.Event);
        State = state;
    }

    internal void Ingest(IEnumerable<(long Seq, string Sender, DateTimeOffset Time, string Content)> messages, bool live = false)
    {
        bool changed;
        lock (_ingestGate) changed = IngestLocked(messages, live);
        if (changed) RaiseChanged();
    }

    private bool IngestLocked(IEnumerable<(long Seq, string Sender, DateTimeOffset Time, string Content)> messages, bool live)
    {
        var appended = new List<CacheLine>();
        var changed = false;
        var rebuild = false;
        foreach (var (seq, sender, time, content) in messages)
        {
            if (!_received.Add(seq)) continue;
            if (live) _recent.Add((seq, _time.GetUtcNow()));
            else _settled = Math.Max(_settled, seq);
            changed = true;
            var decoded = Envelope.TryOpen(_key, _secrets.RoomId, sender, content, out var plaintext)
                ? EventCodec.Decode(plaintext)
                : new DecodeResult(null, DecodeError.Malformed);
            lock (SyncRoot)
            {
                if (decoded.Event is not { } e)
                {
                    FoldOps.CountUnreadable(State, decoded.Error);
                    continue;
                }
                var line = new CacheLine(seq, sender, time, e);
                _log[seq] = line;
                if (!State.SeenIds.Contains(e.Id)) appended.Add(line);
                if (seq > State.LastSeq) FoldOps.Apply(State, seq, sender, time, e);
                else rebuild = true;
            }
        }
        if (rebuild)
            lock (SyncRoot) Rebuild();
        _cache.Append(appended);
        return changed;
    }

    private void RaiseChanged()
    {
        try
        {
            Changed?.Invoke();
        }
        catch (Exception)
        {
        }
    }

    private RoomEvent Prepare(RoomEvent e) => e with
    {
        Id = string.IsNullOrEmpty(e.Id) ? Guid.NewGuid().ToString("D") : e.Id,
        Sid = _lease.Sid,
        Human = HumanFlag(IsHuman, e),
    };

    internal static bool? HumanFlag(bool isHuman, RoomEvent e) => isHuman || e.Human == true ? true : null;

    public async Task<long> PostAsync(RoomEvent e, CancellationToken ct) => (await SendAsync(Prepare(e), ct)).Seq;

    private async Task<(long Seq, SessionRef As)> SendAsync(RoomEvent e, CancellationToken ct, bool afterRefresh = false)
    {
        var lease = _lease;
        if (e.Sid != lease.Sid) e = e with { Sid = lease.Sid };
        var plaintext = EventCodec.Encode(e);
        if (plaintext.Length > Envelope.MaxPlaintextBytes)
            throw new ArgumentException($"Event is {plaintext.Length} bytes; the limit is {Envelope.MaxPlaintextBytes}.", nameof(e));
        var content = Envelope.Seal(_key, _secrets.RoomId, lease.Server.SenderId, plaintext);
        var self = new SessionRef(lease.Server.SenderId, lease.Sid);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return ((await _dotwire.SendAsync(_secrets.RoomId, content, e.Id, ct)).Seq, self);
            }
            catch (DotwireException dx) when (dx.Status == 401 && !afterRefresh)
            {
                await RefreshAsync(lease, ct);
                return await SendAsync(e, ct, true);
            }
            catch (Exception ex) when (attempt < SendRetries && !ct.IsCancellationRequested
                                       && ex is HttpRequestException or OperationCanceledException or DotwireException { Status: >= 500 })
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250 * (attempt + 1)), ct);
            }
        }
    }

    public async Task<bool> PostAndWaitAsync(RoomEvent e, TimeSpan wait, CancellationToken ct) =>
        (await PostPreparedAndWaitAsync(Prepare(e), wait, ct)).Seen;

    private async Task<(bool Seen, SessionRef As)> PostPreparedAndWaitAsync(RoomEvent e, TimeSpan wait, CancellationToken ct)
    {
        var seen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Check()
        {
            lock (SyncRoot)
                if (State.SeenIds.Contains(e.Id)) seen.TrySetResult();
        }
        Changed += Check;
        SessionRef self = default;
        try
        {
            (_, self) = await SendAsync(e, ct);
            Check();
            await seen.Task.WaitAsync(wait, ct);
            return (true, self);
        }
        catch (TimeoutException)
        {
            return (false, self);
        }
        finally
        {
            Changed -= Check;
        }
    }

    public async Task<ClaimOutcome> ClaimPathsAsync(string[] paths, string? taskId, long? takeover, CancellationToken ct)
    {
        var e = Prepare(new RoomEvent { T = EventTypes.Claim, Paths = paths, TaskId = taskId, Takeover = takeover });
        var (seen, self) = await PostPreparedAndWaitAsync(e, ClaimWait, ct);
        if (!seen) return new ClaimOutcome(ClaimResult.Timeout, null, null);
        await SettleAsync(ct);
        lock (SyncRoot)
        {
            foreach (var path in paths)
            {
                if (State.Claims.Exists(c => c.Holder == self && c.Pattern == path)) continue;
                var conflict = Scheduler.Conflict(State, self, path);
                return new ClaimOutcome(ClaimResult.Lost, conflict?.Holder.Sender, conflict?.TaskId);
            }
            return new ClaimOutcome(ClaimResult.Granted, self.Sender, taskId);
        }
    }

    public async Task<ClaimOutcome> ClaimTaskAsync(string taskId, CancellationToken ct)
    {
        var e = Prepare(new RoomEvent { T = EventTypes.TaskClaim, TaskId = taskId });
        var (seen, self) = await PostPreparedAndWaitAsync(e, ClaimWait, ct);
        if (!seen) return new ClaimOutcome(ClaimResult.Timeout, null, taskId);
        await SettleAsync(ct);
        lock (SyncRoot)
        {
            var holder = State.Tasks.TryGetValue(taskId, out var t) ? t.Holder : null;
            return holder == self
                ? new ClaimOutcome(ClaimResult.Granted, self.Sender, taskId)
                : new ClaimOutcome(ClaimResult.Lost, holder?.Sender, taskId);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_stop.IsCancellationRequested) return;
        _stop.Cancel();
        try
        {
            await Task.WhenAll(_follow, _refresh);
        }
        catch (Exception)
        {
        }
        if (_lease is { } lease && !_revoked)
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try
            {
                await _join.ReleaseAsync(_secrets.RoomId, lease.Server.Slot, _secrets.Name, _secrets.MemberSecret, lease.Server.LeaseId, cts.Token);
            }
            catch (Exception)
            {
            }
        }
        _joinHttp.Dispose();
        _dotwireHttp.Dispose();
        _stop.Dispose();
        _refreshGate.Dispose();
    }
}
