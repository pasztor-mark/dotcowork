namespace Dwa.Join;

public sealed class Leases(TimeProvider time, TimeSpan ttl)
{
    private sealed record Lease(DateTimeOffset ExpiresAt, string? Holder);

    private readonly object _gate = new();
    private readonly Dictionary<(Guid, string, int), Lease> _leases = [];

    public int Acquire(Guid room, string name) => Acquire(room, name, null);

    public int Acquire(Guid room, string name, string? holder)
    {
        lock (_gate)
        {
            var now = time.GetUtcNow();
            var slot = 1;
            while (Live(room, name, slot, now) is not null) slot++;
            _leases[(room, name, slot)] = new Lease(now + ttl, holder);
            return slot;
        }
    }

    public bool Renew(Guid room, string name, int slot) => Renew(room, name, slot, null);

    public bool Renew(Guid room, string name, int slot, string? holder)
    {
        lock (_gate)
        {
            var now = time.GetUtcNow();
            var live = Live(room, name, slot, now);
            if (live is not null && holder is not null && live.Holder is not null && live.Holder != holder) return false;
            _leases[(room, name, slot)] = new Lease(now + ttl, holder ?? live?.Holder);
            return true;
        }
    }

    public void Release(Guid room, string name, int slot) => Release(room, name, slot, null);

    public void Release(Guid room, string name, int slot, string? holder)
    {
        lock (_gate)
        {
            var live = Live(room, name, slot, time.GetUtcNow());
            if (live is not null && (holder is null || live.Holder is null || live.Holder == holder))
                _leases.Remove((room, name, slot));
        }
    }

    private Lease? Live(Guid room, string name, int slot, DateTimeOffset now)
    {
        if (!_leases.TryGetValue((room, name, slot), out var lease)) return null;
        if (lease.ExpiresAt > now) return lease;
        _leases.Remove((room, name, slot));
        return null;
    }
}
