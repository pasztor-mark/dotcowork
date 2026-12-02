namespace Dwa.Protocol.Fold;

public static class PathPattern
{
    public static string? Normalize(string repoRelativeOrAbsolute, string repoRoot) =>
        Normalize(repoRelativeOrAbsolute, repoRoot, OperatingSystem.IsWindows());

    public static string? Normalize(string path, string repoRoot, bool isWindows)
    {
        var p = isWindows ? path.Replace('\\', '/') : path;
        if (IsRooted(p, isWindows))
        {
            var root = (isWindows ? repoRoot.Replace('\\', '/') : repoRoot).TrimEnd('/');
            var cmp = isWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!p.StartsWith(root, cmp) || (p.Length > root.Length && p[root.Length] != '/')) return null;
            p = p[root.Length..];
        }
        var segments = new List<string>();
        foreach (var s in p.Split('/'))
        {
            if (s == "..") return null;
            if (s.Length > 0 && s != ".") segments.Add(s);
        }
        return segments.Count == 0 ? null : string.Join('/', segments);
    }

    private static bool IsRooted(string p, bool isWindows) =>
        p.StartsWith('/') || (isWindows && p.Length >= 2 && p[1] == ':');

    public static bool Matches(string pattern, string path)
    {
        var pat = pattern.Split('/');
        var segs = path.Split('/');
        return MatchSegments(pat, 0, segs, 0, new bool?[pat.Length + 1, segs.Length + 1]);
    }

    public static bool Overlaps(string a, string b)
    {
        var wa = HasWildcard(a);
        var wb = HasWildcard(b);
        if (!wa && !wb) return string.Equals(a, b, StringComparison.Ordinal);
        if (wa && wb)
        {
            var pa = LiteralPrefix(a);
            var pb = LiteralPrefix(b);
            var n = Math.Min(pa.Length, pb.Length);
            return pa.AsSpan(0, n).SequenceEqual(pb.AsSpan(0, n));
        }
        return wa ? Matches(a, b) : Matches(b, a);
    }

    private static bool HasWildcard(string s) => s.Contains('*');

    private static string[] LiteralPrefix(string s) =>
        s.Split('/').TakeWhile(x => !x.Contains('*')).ToArray();

    private static bool MatchSegments(string[] pat, int pi, string[] path, int si, bool?[,] memo)
    {
        if (memo[pi, si] is { } cached) return cached;
        bool result;
        if (pi == pat.Length) result = si == path.Length;
        else if (pat[pi] == "**")
        {
            result = false;
            for (var k = si; k <= path.Length && !result; k++)
                result = MatchSegments(pat, pi + 1, path, k, memo);
        }
        else
            result = si < path.Length && MatchSegment(pat[pi], path[si]) && MatchSegments(pat, pi + 1, path, si + 1, memo);
        memo[pi, si] = result;
        return result;
    }

    private static bool MatchSegment(string pat, string seg)
    {
        int p = 0, s = 0, star = -1, mark = 0;
        while (s < seg.Length)
        {
            if (p < pat.Length && pat[p] == '*') { star = p++; mark = s; }
            else if (p < pat.Length && pat[p] == seg[s]) { p++; s++; }
            else if (star >= 0) { p = star + 1; s = ++mark; }
            else return false;
        }
        while (p < pat.Length && pat[p] == '*') p++;
        return p == pat.Length;
    }
}
