using System.Runtime.CompilerServices;
using System.Text;

namespace Dwa.Client.Net;

public readonly record struct SseEvent(string? Id, string Event, string Data);

public static class SseReader
{
    public static IAsyncEnumerable<SseEvent> ReadAsync(Stream s, CancellationToken ct) => ReadAsync(s, null, ct);

    internal static async IAsyncEnumerable<SseEvent> ReadAsync(Stream s, Action? onLine, [EnumeratorCancellation] CancellationToken ct)
    {
        using var reader = new StreamReader(s, Encoding.UTF8, false, 4096, leaveOpen: true);
        string? id = null, type = null;
        var data = new StringBuilder();
        var hasData = false;
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            onLine?.Invoke();
            if (line.Length == 0)
            {
                if (hasData) yield return new SseEvent(id, type ?? "message", data.ToString());
                id = type = null;
                data.Clear();
                hasData = false;
                continue;
            }
            if (line[0] == ':') continue;
            var colon = line.IndexOf(':');
            var field = colon < 0 ? line : line[..colon];
            var value = colon < 0 ? "" : line[(colon + 1)..];
            if (value.StartsWith(' ')) value = value[1..];
            switch (field)
            {
                case "id": id = value; break;
                case "event": type = value; break;
                case "data":
                    if (hasData) data.Append('\n');
                    data.Append(value);
                    hasData = true;
                    break;
            }
        }
    }
}
