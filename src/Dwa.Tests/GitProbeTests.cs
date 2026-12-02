using System.Diagnostics;
using Dwa.Client.Git;

namespace Dwa.Tests;

public class GitProbeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dwa-git-" + Guid.NewGuid().ToString("N")[..8]);

    public GitProbeTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, true);

    private static void Git(string cwd, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        p.WaitForExit();
        Assert.Equal(0, p.ExitCode);
    }

    [Fact]
    public void RepoRoot_KeepsTheLogicalPathOfTheCwd()
    {
        var real = Path.Combine(_dir, "real");
        Directory.CreateDirectory(Path.Combine(real, "sub"));
        Git(real, "init", "-q");
        var link = Path.Combine(_dir, "link");
        Directory.CreateSymbolicLink(link, real);
        var probe = new GitProbe();
        Assert.Equal(link, probe.RepoRoot(link));
        Assert.Equal(link, probe.RepoRoot(Path.Combine(link, "sub")));
        Assert.EndsWith(Path.DirectorySeparatorChar + "real", probe.ResolvedRoot(link));
    }

    [Fact]
    public void RepoRoot_NotARepo_IsNull_ButFailureThrows()
    {
        var probe = new GitProbe();
        Assert.Null(probe.RepoRoot(_dir));
        Assert.ThrowsAny<Exception>(() => probe.RepoRoot(Path.Combine(_dir, "missing")));
    }

    [Fact]
    public void MainRoot_FromLinkedWorktree_ReturnsMainCheckout()
    {
        var main = Path.Combine(_dir, "main");
        Directory.CreateDirectory(main);
        Git(main, "init", "-q");
        File.WriteAllText(Path.Combine(main, "a.txt"), "a");
        Git(main, "add", "a.txt");
        Git(main, "-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "-m", "init");
        var wt = Path.Combine(_dir, "wt");
        Git(main, "worktree", "add", "-q", wt);
        var probe = new GitProbe();
        var expected = probe.ResolvedRoot(main);
        Assert.Equal(expected, probe.MainRoot(wt));
        Assert.Equal(expected, probe.MainRoot(main));
        Assert.Null(probe.MainRoot(_dir));
    }

    [Fact]
    public void IsLinkedWorktree_LinkedMainAndNotARepo()
    {
        var main = Path.Combine(_dir, "main");
        Directory.CreateDirectory(main);
        Git(main, "init", "-q");
        File.WriteAllText(Path.Combine(main, "a.txt"), "a");
        Git(main, "add", "a.txt");
        Git(main, "-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "-m", "init");
        var wt = Path.Combine(_dir, "wt");
        Git(main, "worktree", "add", "-q", wt);
        var probe = new GitProbe();
        Assert.True(probe.IsLinkedWorktree(wt));
        Assert.False(probe.IsLinkedWorktree(main));
        Assert.False(probe.IsLinkedWorktree(_dir));
    }
}
