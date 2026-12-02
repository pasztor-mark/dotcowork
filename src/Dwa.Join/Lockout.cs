namespace Dwa.Join;

public sealed class Lockout(TimeProvider time)
{
    private const int RoomLimit = 5;
    private const int IpLimit = 20;
    private static readonly TimeSpan RoomWindow = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan IpWindow = TimeSpan.FromMinutes(60);

    private readonly object _gate = new();
    private readonly Dictionary<Guid, Queue<DateTimeOffset>> _rooms = [];
    private readonly Dictionary<string, Queue<DateTimeOffset>> _ips = [];

    public bool IsLocked(Guid room, string ip, out TimeSpan retryAfter)
    {
        lock (_gate)
        {
            var now = time.GetUtcNow();
            var a = Remaining(_rooms, room, RoomLimit, RoomWindow, now);
            var b = Remaining(_ips, ip, IpLimit, IpWindow, now);
            retryAfter = a > b ? a : b;
            return retryAfter > TimeSpan.Zero;
        }
    }

    public void Fail(Guid? room, string ip)
    {
        lock (_gate)
        {
            var now = time.GetUtcNow();
            Add(_ips, ip, now);
            if (room is { } r) Add(_rooms, r, now);
        }
    }

    private static void Add<K>(Dictionary<K, Queue<DateTimeOffset>> map, K key, DateTimeOffset now) where K : notnull
    {
        if (!map.TryGetValue(key, out var q)) map[key] = q = new Queue<DateTimeOffset>();
        q.Enqueue(now);
    }

    private static TimeSpan Remaining<K>(Dictionary<K, Queue<DateTimeOffset>> map, K key, int limit, TimeSpan window, DateTimeOffset now) where K : notnull
    {
        if (!map.TryGetValue(key, out var q)) return TimeSpan.Zero;
        while (q.Count > 0 && q.Peek() + window <= now) q.Dequeue();
        if (q.Count == 0)
        {
            map.Remove(key);
            return TimeSpan.Zero;
        }
        if (q.Count < limit) return TimeSpan.Zero;
        return q.ElementAt(q.Count - limit) + window - now;
    }
}
