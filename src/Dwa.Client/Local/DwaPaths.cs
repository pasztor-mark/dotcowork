using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace Dwa.Client.Local;

public static class DwaPaths
{
    private const int MaxSocketPathBytes = 104;
    private const UnixFileMode Dir0700 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode File0600 = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    private static string LocalAppData => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

    private static string? Env(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : null;

    public static string ConfigDir => OperatingSystem.IsWindows()
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "dwa")
        : Path.Combine(Env("XDG_CONFIG_HOME") ?? Path.Combine(Home, ".config"), "dwa");

    public static string RuntimeDir => OperatingSystem.IsWindows()
        ? Path.Combine(LocalAppData, "dwa", "run")
        : Env("XDG_RUNTIME_DIR") is { } run ? Path.Combine(run, "dwa") : Path.Combine(Home, ".cache", "dwa", "run");

    public static string CacheDir(Guid roomId) => OperatingSystem.IsWindows()
        ? Path.Combine(LocalAppData, "dwa", "rooms", roomId.ToString("D"))
        : Path.Combine(Home, ".cache", "dwa", "rooms", roomId.ToString("D"));

    public static string SocketPath(int claudePid)
    {
        var path = Path.Combine(RuntimeDir, $"{claudePid}.sock");
        if (Encoding.UTF8.GetByteCount(path) >= MaxSocketPathBytes)
            throw new InvalidOperationException(
                $"Socket path '{path}' is {Encoding.UTF8.GetByteCount(path)} bytes; unix sockets allow fewer than {MaxSocketPathBytes}. Set XDG_RUNTIME_DIR to a shorter directory.");
        return path;
    }

    internal static string EnsurePrivateDir(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var info = Directory.CreateDirectory(path);
            var acl = new DirectorySecurity();
            acl.SetAccessRuleProtection(true, false);
            acl.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            info.SetAccessControl(acl);
        }
        else
        {
            Directory.CreateDirectory(path, Dir0700);
            File.SetUnixFileMode(path, Dir0700);
        }
        return path;
    }

    internal static FileStream OpenPrivate(string path, FileMode mode, FileAccess access = FileAccess.Write, FileShare share = FileShare.ReadWrite)
    {
        var options = new FileStreamOptions { Mode = mode, Access = access, Share = share };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = File0600;
        return new FileStream(path, options);
    }

    internal static void WritePrivate(string path, byte[] content)
    {
        var temp = $"{path}.{Environment.ProcessId}.tmp";
        using (var fs = OpenPrivate(temp, FileMode.Create)) fs.Write(content);
        File.Move(temp, path, true);
    }
}
