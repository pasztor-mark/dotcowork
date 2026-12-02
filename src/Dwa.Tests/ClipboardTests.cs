using Dwa.Client.Cli;

namespace Dwa.Tests;

public class ClipboardTests
{
    private static readonly string[] ToolNames = ["pbcopy", "wl-copy", "xclip"];

    private static bool WithFakeTools(string script, string text, out string dir)
    {
        dir = Directory.CreateTempSubdirectory("dwa-clip-").FullName;
        foreach (var name in ToolNames)
        {
            var path = Path.Combine(dir, name);
            File.WriteAllText(path, script.Replace("@DIR@", dir));
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        var original = Environment.GetEnvironmentVariable("PATH");
        Environment.SetEnvironmentVariable("PATH", dir + Path.PathSeparator + original);
        try
        {
            return Clipboard.TryCopy(text);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", original);
        }
    }

    [Fact]
    public void TryCopy_WritesTextToStdin_NotArgs()
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("unix only");
        var text = "Join 'https://dwa.example/join/x#s3cr3t'\nI'll send ü\n";
        Assert.True(WithFakeTools("#!/bin/sh\nprintf '%s' \"$*\" > @DIR@/args\ncat > @DIR@/stdin\n", text, out var dir));
        Assert.Equal(text, File.ReadAllText(Path.Combine(dir, "stdin")));
        Assert.DoesNotContain("s3cr3t", File.ReadAllText(Path.Combine(dir, "args")));
    }

    [Fact]
    public void TryCopy_AllToolsFail_ReturnsFalse()
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("unix only");
        Assert.False(WithFakeTools("#!/bin/sh\ncat > /dev/null\nexit 1\n", "x", out _));
    }
}
