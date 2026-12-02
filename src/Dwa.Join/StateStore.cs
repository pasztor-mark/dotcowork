using System.Text.Json;

namespace Dwa.Join;

public sealed class MemberRecord
{
    public string Name { get; set; } = "";
    public string SecretVerifier { get; set; } = "";
    public DateTimeOffset JoinedAt { get; set; }
}

public sealed class RoomRecord
{
    public Guid RoomId { get; set; }
    public string Name { get; set; } = "";
    public string LinkVerifier { get; set; } = "";
    public string PwVerifier { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public bool Closed { get; set; }
    public List<MemberRecord> Members { get; set; } = [];
}

public sealed class JoinState
{
    public List<RoomRecord> Rooms { get; set; } = [];
}

public sealed class StateStore
{
    private readonly string _path;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile JoinState _state;

    public StateStore(string path)
    {
        _path = path;
        var dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(dir);
        _state = File.Exists(path)
            ? JsonSerializer.Deserialize(File.ReadAllBytes(path), JoinJson.Default.JoinState)
                ?? throw new InvalidDataException("State file is empty or corrupt.")
            : new JoinState();
    }

    public JoinState Read() => _state;

    public async Task<T> WriteAsync<T>(Func<JoinState, T> mutate)
    {
        await _gate.WaitAsync();
        try
        {
            var next = JsonSerializer.Deserialize(JsonSerializer.SerializeToUtf8Bytes(_state, JoinJson.Default.JoinState), JoinJson.Default.JoinState)!;
            var result = mutate(next);
            var tmp = _path + ".tmp";
            var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using (var fs = new FileStream(tmp, options))
            {
                await fs.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(next, JoinJson.Default.JoinState));
                fs.Flush(true);
            }
            File.Move(tmp, _path, overwrite: true);
            _state = next;
            return result;
        }
        finally
        {
            _gate.Release();
        }
    }
}
