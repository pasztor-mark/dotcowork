using System.Diagnostics;

namespace Dwa.Client.Git;

public sealed class GitProbe : IGitProbe
{
    private const int NotARepo = 128;
    private static readonly TimeSpan Short = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(3);

    public string? RepoRoot(string cwd)
    {
        var r = Run(cwd, Short, "rev-parse", "--show-cdup");
        if (r is null) throw new TimeoutException("git rev-parse failed");
        if (r.Code == NotARepo) return null;
        if (r.Code != 0) throw new IOException($"git rev-parse exited {r.Code}");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(cwd, r.Out)));
    }

    public string? ResolvedRoot(string cwd)
    {
        var r = Run(cwd, Short, "rev-parse", "--show-toplevel");
        return r is { Code: 0 } && r.Out.Length > 0 ? r.Out : null;
    }

    public bool IsLinkedWorktree(string cwd)
    {
        var dir = Run(cwd, Short, "rev-parse", "--path-format=absolute", "--git-dir");
        var common = Run(cwd, Short, "rev-parse", "--path-format=absolute", "--git-common-dir");
        return dir is { Code: 0 } && common is { Code: 0 } && dir.Out.Length > 0
            && !string.Equals(Path.GetFullPath(dir.Out), Path.GetFullPath(common.Out), StringComparison.Ordinal);
    }

    public bool? IsAncestor(string cwd, string sha)
    {
        if (sha.Length == 0 || sha[0] == '-') return null;
        var r = Run(cwd, Short, "merge-base", "--is-ancestor", sha, "HEAD");
        return r?.Code switch { 0 => true, 1 => false, _ => null };
    }

    public void Fetch(string cwd) => Run(cwd, FetchTimeout, "fetch", "--quiet");

    private sealed record Result(int Code, string Out);

    private static Result? Run(string cwd, TimeSpan timeout, params string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo("git")
            {
                WorkingDirectory = cwd,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
            };
            foreach (var a in args) psi.ArgumentList.Add(a);
            psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
            using var p = Process.Start(psi);
            if (p is null) return null;
            p.StandardInput.Close();
            var stdout = p.StandardOutput.ReadToEndAsync();
            _ = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(timeout))
            {
                try { p.Kill(true); } catch (InvalidOperationException) { }
                return null;
            }
            return new Result(p.ExitCode, stdout.GetAwaiter().GetResult().Trim());
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            return null;
        }
    }
}
