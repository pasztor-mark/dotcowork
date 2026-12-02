namespace Dwa.Client.Git;

public interface IGitProbe
{
    string? RepoRoot(string cwd);
    string? ResolvedRoot(string cwd) => null;
    string? MainRoot(string cwd) => null;
    bool IsLinkedWorktree(string cwd);
    bool? IsAncestor(string cwd, string sha);
    void Fetch(string cwd);
}
