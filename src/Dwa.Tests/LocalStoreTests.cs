using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Dwa.Client.Engine;
using Dwa.Client.Local;
using Dwa.Protocol.Events;

namespace Dwa.Tests;

public class LocalStoreTests
{
    private const UnixFileMode Dir0700 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode File0600 = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private static RoomSecrets Secrets(Guid id) => new(new Uri("https://dwa.example/"), id, "hack", RandomNumberGenerator.GetBytes(32),
        RandomNumberGenerator.GetBytes(32), "mark", "c2VjcmV0");

    [Fact]
    public void SecretStore_FileIs0600_DirIs0700()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("Unix permissions only");
            return;
        }
        var dir = Path.Combine(Directory.CreateTempSubdirectory("dwa-cfg-").FullName, "dwa");
        var s = Secrets(Guid.NewGuid());
        SecretStore.Save(s, dir);

        var file = Path.Combine(dir, "rooms", $"{s.RoomId:D}.json");
        Assert.Equal(File0600, File.GetUnixFileMode(file));
        Assert.Equal(Dir0700, File.GetUnixFileMode(Path.Combine(dir, "rooms")));
        Assert.Equal(Dir0700, File.GetUnixFileMode(dir));

        var loaded = SecretStore.Load(s.RoomId, dir)!;
        Assert.Equal(s.RoomSecret, loaded.RoomSecret);
        Assert.Equal(s.PasswordKey, loaded.PasswordKey);
        Assert.Equal(s with { RoomSecret = loaded.RoomSecret, PasswordKey = loaded.PasswordKey }, loaded);
        Assert.Single(SecretStore.All(dir));
        SecretStore.Delete(s.RoomId, dir);
        Assert.Null(SecretStore.Load(s.RoomId, dir));
    }

    private static void Git(string cwd, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in new[] { "-c", "user.name=t", "-c", "user.email=t@t", "-c", "commit.gpgsign=false" }.Concat(args)) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var err = p.StandardError.ReadToEndAsync();
        p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, err.Result);
    }

    [Fact]
    public void ProjectBinding_FoundFromWorktree()
    {
        var root = Directory.CreateTempSubdirectory("dwa-git-").FullName;
        var main = Path.Combine(root, "main");
        Directory.CreateDirectory(main);
        Git(main, "init", "-q", "-b", "main");
        File.WriteAllText(Path.Combine(main, ".gitignore"), ".claude/dwa.json\n.claude/worktrees/\n");
        Git(main, "add", ".gitignore");
        Git(main, "commit", "-q", "-m", "init");
        var binding = new ProjectBinding(new Uri("https://dwa.example/"), Guid.NewGuid());
        ProjectBinding.Write(main, binding);

        Git(main, "worktree", "add", "-q", ".claude/worktrees/w1");
        Assert.Equal(binding, ProjectBinding.Find(Path.Combine(main, ".claude", "worktrees", "w1"), null));

        var outside = Path.Combine(root, "elsewhere");
        Git(main, "worktree", "add", "-q", outside);
        Assert.Equal(binding, ProjectBinding.Find(Path.Combine(outside), null));

        var other = Directory.CreateTempSubdirectory("dwa-nobind-").FullName;
        Assert.Null(ProjectBinding.Find(other, null));
        Assert.Equal(binding, ProjectBinding.Find(other, main));
    }

    [Fact]
    public void ProjectBinding_Remove_DeletesTheFileFindWouldReturn()
    {
        var root = Directory.CreateTempSubdirectory("dwa-git-").FullName;
        var main = Path.Combine(root, "main");
        Directory.CreateDirectory(main);
        Git(main, "init", "-q", "-b", "main");
        File.WriteAllText(Path.Combine(main, ".gitignore"), ".claude/dwa.json\n");
        Git(main, "add", ".gitignore");
        Git(main, "commit", "-q", "-m", "init");
        var roomId = Guid.NewGuid();
        var binding = new ProjectBinding(new Uri("https://dwa.example/"), roomId);
        ProjectBinding.Write(main, binding);
        var wt = Path.Combine(root, "wt");
        Git(main, "worktree", "add", "-q", wt);

        ProjectBinding.Remove(wt, null, Guid.NewGuid());
        Assert.Equal(binding, ProjectBinding.Find(wt, null));
        ProjectBinding.Remove(wt, null, roomId);
        Assert.Null(ProjectBinding.Find(wt, null));
        Assert.False(File.Exists(Path.Combine(main, ".claude", "dwa.json")));

        ProjectBinding.Write(main, binding);
        var other = Directory.CreateTempSubdirectory("dwa-nobind-").FullName;
        ProjectBinding.Remove(other, main, roomId);
        Assert.Null(ProjectBinding.Find(wt, null));
    }

    [Fact]
    public async Task EventCache_TwoWritersOnOnePath_NoLinesLost()
    {
        var dir = Directory.CreateTempSubdirectory("dwa-cache-").FullName;
        var writers = new[] { new EventCache(dir), new EventCache(dir) };
        var now = DateTimeOffset.UtcNow;
        await Task.WhenAll(writers.Select((w, n) => Task.Run(() =>
        {
            for (var i = 0; i < 200; i++)
            {
                var seq = n * 1000 + i + 1;
                w.Append([new CacheLine(seq, "mark/1", now, new RoomEvent { Id = Guid.NewGuid().ToString("D"), T = EventTypes.Note, Text = new string('x', 300) })]);
            }
        })));
        var loaded = new EventCache(dir).Load().Select(l => l.Seq).ToList();
        Assert.Equal(400, loaded.Count);
        Assert.Equal(400, loaded.Distinct().Count());
    }

    private static CacheLine Line(long seq, DateTimeOffset time) =>
        new(seq, "mark/1", time, new RoomEvent { Id = Guid.NewGuid().ToString("D"), T = EventTypes.Note, Text = "x" });

    [Fact]
    public void ReorderFloor_IsHighestSeqBeforeWindow()
    {
        var t0 = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
        Assert.Equal(10, RoomSession.ReorderFloor([Line(10, t0), Line(12, t0.AddSeconds(6))]));
        Assert.Equal(10, RoomSession.ReorderFloor([Line(12, t0.AddSeconds(6)), Line(10, t0), Line(9, t0.AddSeconds(-1))]));
        Assert.Equal(0, RoomSession.ReorderFloor([Line(10, t0), Line(12, t0.AddSeconds(4))]));
    }

    [Fact]
    public void DwaPaths_SocketPathUnder104Bytes()
    {
        var path = DwaPaths.SocketPath(int.MaxValue);
        Assert.True(Encoding.UTF8.GetByteCount(path) < 104, path);
        Assert.EndsWith($"{int.MaxValue}.sock", path);
        Assert.StartsWith(DwaPaths.RuntimeDir, path);
    }
}
