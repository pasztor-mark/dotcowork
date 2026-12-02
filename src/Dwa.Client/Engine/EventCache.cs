using System.Text.Json;
using Dwa.Client.Local;
using Dwa.Protocol.Events;

namespace Dwa.Client.Engine;

internal sealed record CacheLine(long Seq, string Sender, DateTimeOffset Time, RoomEvent Event);

internal sealed class EventCache(string dir)
{
    private const int LockAttempts = 200;
    private readonly string _path = Path.Combine(DwaPaths.EnsurePrivateDir(dir), "events.jsonl");

    public IReadOnlyList<CacheLine> Load()
    {
        if (!File.Exists(_path)) return [];
        using var fs = Exclusive();
        using var reader = new StreamReader(fs);
        var lines = new List<CacheLine>();
        while (reader.ReadLine() is { } line)
        {
            try
            {
                if (JsonSerializer.Deserialize(line, ClientJson.Default.CacheLine) is { Event: not null } parsed) lines.Add(parsed);
            }
            catch (JsonException)
            {
            }
        }
        return lines;
    }

    public void Append(IReadOnlyList<CacheLine> lines)
    {
        if (lines.Count == 0) return;
        using var buffer = new MemoryStream();
        foreach (var l in lines)
        {
            JsonSerializer.Serialize(buffer, l, ClientJson.Default.CacheLine);
            buffer.WriteByte((byte)'\n');
        }
        using var fs = Exclusive();
        if (fs.Length > 0)
        {
            fs.Seek(-1, SeekOrigin.End);
            if (fs.ReadByte() != '\n') fs.WriteByte((byte)'\n');
        }
        fs.Seek(0, SeekOrigin.End);
        fs.Write(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    private FileStream Exclusive()
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return DwaPaths.OpenPrivate(_path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (attempt < LockAttempts)
            {
                Thread.Sleep(10);
            }
        }
    }
}
