using System.Diagnostics.CodeAnalysis;

namespace Dwa.Client.Engine;

public sealed class Presence(DateTimeOffset engineStart) : IReadOnlyDictionary<string, DateTimeOffset?>
{
    private readonly Dictionary<string, DateTimeOffset?> _known = [];

    public void Apply(IEnumerable<string> joined, IEnumerable<string> left, DateTimeOffset now)
    {
        foreach (var s in joined) _known[s] = null;
        foreach (var s in left) _known[s] = now;
    }

    public DateTimeOffset? this[string key] => _known.TryGetValue(key, out var v) ? v : engineStart;

    public bool TryGetValue(string key, [MaybeNullWhen(false)] out DateTimeOffset? value)
    {
        value = this[key];
        return true;
    }

    public bool ContainsKey(string key) => true;

    public IEnumerable<string> Keys => _known.Keys;

    public IEnumerable<DateTimeOffset?> Values => _known.Values;

    public int Count => _known.Count;

    public IEnumerator<KeyValuePair<string, DateTimeOffset?>> GetEnumerator() => _known.GetEnumerator();

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}
