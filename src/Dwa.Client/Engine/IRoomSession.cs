using Dwa.Protocol.Events;
using Dwa.Protocol.Fold;

namespace Dwa.Client.Engine;

public enum ClaimResult { Granted, Lost, Timeout }

public sealed record ClaimOutcome(ClaimResult Result, string? Holder, string? TaskId);

public interface IRoomSession
{
    RoomState State { get; }
    SessionRef Self { get; }
    string Name { get; }
    string RoomName { get; }
    Guid RoomId { get; }
    bool IsHuman { get; }
    bool Revoked { get; }
    IReadOnlyDictionary<string, DateTimeOffset?> AbsentSince { get; }
    event Action? Changed;
    Task<long> PostAsync(RoomEvent e, CancellationToken ct);
    Task<bool> PostAndWaitAsync(RoomEvent e, TimeSpan wait, CancellationToken ct);
    Task<ClaimOutcome> ClaimPathsAsync(string[] paths, string? taskId, long? takeover, CancellationToken ct);
    Task<ClaimOutcome> ClaimTaskAsync(string taskId, CancellationToken ct);
    object SyncRoot { get; }
}
