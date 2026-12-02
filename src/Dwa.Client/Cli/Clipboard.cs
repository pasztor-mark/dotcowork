using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace Dwa.Client.Cli;

internal static class Clipboard
{
    private static readonly TimeSpan ToolTimeout = TimeSpan.FromSeconds(5);

    public static bool TryCopy(string text)
    {
        foreach (var (file, args) in Tools())
            if (Run(file, args, text)) return true;
        return false;
    }

    private static IEnumerable<(string File, string[] Args)> Tools()
    {
        if (OperatingSystem.IsMacOS()) yield return ("pbcopy", []);
        else if (OperatingSystem.IsWindows()) yield return ("clip.exe", []);
        else
        {
            yield return ("wl-copy", []);
            yield return ("xclip", ["-selection", "clipboard"]);
        }
    }

    private static bool Run(string file, string[] args, string text)
    {
        var psi = new ProcessStartInfo(file)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        try
        {
            using var p = Process.Start(psi);
            if (p is null) return false;
            _ = Task.Run(() =>
            {
                p.StandardInput.Write(text);
                p.StandardInput.Close();
            });
            if (!p.WaitForExit(ToolTimeout))
            {
                p.Kill(true);
                return false;
            }
            return p.ExitCode == 0;
        }
        catch (Win32Exception)
        {
            return false;
        }
        catch (IOException)
        {
            return false;
        }
    }
}
