using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace Dwa.Client.Local;

public sealed record ProjectBinding(Uri Server, Guid RoomId)
{
    private static string FileIn(string dir) => Path.Combine(dir, ".claude", "dwa.json");

    public static ProjectBinding? Find(string cwd, string? claudeProjectDir) => Locate(cwd, claudeProjectDir)?.Binding;

    private static (string Path, ProjectBinding Binding)? Locate(string cwd, string? claudeProjectDir)
    {
        if (!string.IsNullOrEmpty(claudeProjectDir) && Read(FileIn(claudeProjectDir)) is { } fromEnv) return (FileIn(claudeProjectDir), fromEnv);
        for (var dir = new DirectoryInfo(Path.GetFullPath(cwd)); dir is not null; dir = dir.Parent)
            if (Read(FileIn(dir.FullName)) is { } found) return (FileIn(dir.FullName), found);
        return GitCommonDir(cwd) is { } common && Path.GetDirectoryName(common) is { } main && Read(FileIn(main)) is { } fromMain
            ? (FileIn(main), fromMain)
            : null;
    }

    public static void Write(string repoRoot, ProjectBinding b)
    {
        Directory.CreateDirectory(Path.Combine(repoRoot, ".claude"));
        File.WriteAllBytes(FileIn(repoRoot), JsonSerializer.SerializeToUtf8Bytes(b, ClientJson.Default.ProjectBinding));
    }

    public static void Remove(string cwd, string? claudeProjectDir, Guid roomId)
    {
        if (Locate(cwd, claudeProjectDir) is { } found && found.Binding.RoomId == roomId) File.Delete(found.Path);
    }

    private static ProjectBinding? Read(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize(File.ReadAllBytes(path), ClientJson.Default.ProjectBinding) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static string? GitCommonDir(string cwd)
    {
        try
        {
            var psi = new ProcessStartInfo("git") { WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true };
            psi.ArgumentList.Add("rev-parse");
            psi.ArgumentList.Add("--git-common-dir");
            using var p = Process.Start(psi)!;
            var err = p.StandardError.ReadToEndAsync();
            var output = p.StandardOutput.ReadToEnd().Trim();
            p.WaitForExit();
            _ = err.Result;
            return p.ExitCode == 0 && output.Length > 0 ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(cwd, output))) : null;
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException)
        {
            return null;
        }
    }
}
