using Dwa.Client.Engine;
using Dwa.Client.Git;
using Dwa.Protocol.Events;
using Dwa.Protocol.Fold;
using Microsoft.Extensions.Time.Testing;
using TaskStatus = Dwa.Protocol.Fold.TaskStatus;

namespace Dwa.Tests;

internal sealed class FakeGit : IGitProbe
{
    public string? Root { get; set; } = "/repo";
    public bool Linked { get; set; } = true;
    public Dictionary<string, bool?> Ancestors { get; } = [];
    public Action<FakeGit>? OnFetch { get; set; }
    public int Fetches { get; private set; }

    public string? ResolvedRootValue { get; set; }
    public bool RootThrows { get; set; }
    public string? MainRootValue { get; set; }
    public bool MainRootThrows { get; set; }
    public bool LinkedThrows { get; set; }

    public string? RepoRoot(string cwd) => RootThrows ? throw new TimeoutException("git") : Root;

    public string? ResolvedRoot(string cwd) => ResolvedRootValue;

    public string? MainRoot(string cwd) => MainRootThrows ? throw new TimeoutException("git") : MainRootValue;

    public bool IsLinkedWorktree(string cwd) => LinkedThrows ? throw new TimeoutException("git") : Linked;

    public bool? IsAncestor(string cwd, string sha) => Ancestors.TryGetValue(sha, out var v) ? v : true;

    public void Fetch(string cwd)
    {
        Fetches++;
        OnFetch?.Invoke(this);
    }
}

internal sealed class FakeRoomSession(FakeTimeProvider time) : IRoomSession
{
    private long _seq = 1000;

    public static readonly SessionRef Mark = new("mark/2", "sidM");
    public static readonly SessionRef Bob = new("bob/1", "sidB");
    public static readonly SessionRef Ui = new("ui/1", "sidU");

    public RoomState State { get; } = new();
    public SessionRef Self { get; set; } = Mark;
    public string Name => "alice";
    public string RoomName => "hackroom";
    public Guid RoomId => Guid.Empty;
    public bool IsHuman { get; set; }
    public bool Revoked { get; set; }
    public Dictionary<string, DateTimeOffset?> Absent { get; } = [];
    public IReadOnlyDictionary<string, DateTimeOffset?> AbsentSince => Absent;
    public event Action? Changed;
    public object SyncRoot { get; } = new();
    public List<RoomEvent> Posted { get; } = [];
    public bool HangClaims { get; set; }
    public ClaimOutcome? ClaimOverride { get; set; }
    public Func<RoomEvent, bool>? WaitResult { get; set; }

    public long Send(SessionRef who, RoomEvent e)
    {
        long seq;
        lock (SyncRoot)
        {
            seq = ++_seq;
            Fold.Apply(State, seq, who.Sender, time.GetUtcNow(), e with { Id = Guid.NewGuid().ToString(), Sid = who.Sid });
        }
        Changed?.Invoke();
        return seq;
    }

    public Task<long> PostAsync(RoomEvent e, CancellationToken ct)
    {
        Posted.Add(e);
        return Task.FromResult(Send(Self, e));
    }

    public async Task<bool> PostAndWaitAsync(RoomEvent e, TimeSpan wait, CancellationToken ct)
    {
        await PostAsync(e, ct);
        return WaitResult?.Invoke(e) ?? true;
    }

    public async Task<ClaimOutcome> ClaimPathsAsync(string[] paths, string? taskId, long? takeover, CancellationToken ct)
    {
        if (HangClaims) await new TaskCompletionSource().Task.WaitAsync(ct);
        if (ClaimOverride is { } o) return o;
        await PostAsync(new RoomEvent { T = EventTypes.Claim, Paths = paths, TaskId = taskId, Takeover = takeover }, ct);
        lock (SyncRoot)
        {
            var other = Scheduler.Conflict(State, Self, paths[0]);
            return other is null ? new ClaimOutcome(ClaimResult.Granted, null, taskId) : new ClaimOutcome(ClaimResult.Lost, other.Holder.Sender, other.TaskId);
        }
    }

    public async Task<ClaimOutcome> ClaimTaskAsync(string taskId, CancellationToken ct)
    {
        await PostAsync(new RoomEvent { T = EventTypes.TaskClaim, TaskId = taskId }, ct);
        lock (SyncRoot)
        {
            var t = State.Tasks[taskId];
            return t.Holder == Self ? new ClaimOutcome(ClaimResult.Granted, null, taskId) : new ClaimOutcome(ClaimResult.Lost, t.Holder?.Sender, taskId);
        }
    }

    public void OpenTask(string id, string title = "", string lane = "be", int prio = 2, string detail = "", SessionRef? by = null)
    {
        var who = by ?? Bob;
        Send(who, new RoomEvent { T = EventTypes.TaskAdd, TaskId = id, Title = title.Length > 0 ? title : "title " + id, Lane = lane, Prio = prio, Detail = detail });
        Send(Ui, new RoomEvent { T = EventTypes.TaskApprove, TaskIds = [id], Human = true });
    }

    public void ClaimFor(SessionRef who, string path, string? taskId = null) =>
        Send(who, new RoomEvent { T = EventTypes.Claim, Paths = [path], TaskId = taskId });

    public void HoldTask(SessionRef who, string id) => Send(who, new RoomEvent { T = EventTypes.TaskClaim, TaskId = id });

    public long Pause(string target, SessionRef? by = null) =>
        Send(by ?? Ui, new RoomEvent { T = EventTypes.Pause, Target = target, Human = true });

    public long Resume(string target, SessionRef? by = null) =>
        Send(by ?? Ui, new RoomEvent { T = EventTypes.Resume, Target = target, Human = true });

    public long Note(SessionRef who, string text, string? to = null, bool human = false) =>
        Send(who, new RoomEvent { T = EventTypes.Note, Text = text, To = to, Human = human ? true : null });

    public bool IsClaimed(string id) => State.Tasks[id].Status == TaskStatus.Claimed;
}
