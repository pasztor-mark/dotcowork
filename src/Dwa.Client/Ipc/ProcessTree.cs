using System.Globalization;
using System.Runtime.InteropServices;

namespace Dwa.Client.Ipc;

public static partial class ProcessTree
{
    private const int ProcPidTBsdInfo = 3;
    private const int BsdInfoSize = 136;
    private const int BsdInfoPpidOffset = 16;
    private const uint Th32CsSnapProcess = 2;

    public static int? ParentOf(int pid)
    {
        try
        {
            if (OperatingSystem.IsLinux()) return LinuxParent(pid);
            if (OperatingSystem.IsMacOS()) return MacParent(pid);
            if (OperatingSystem.IsWindows()) return WindowsEntry(pid)?.Parent;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException or FormatException)
        {
        }
        return null;
    }

    private const int MacNameBytes = 256;
    private static readonly string[] Shells = ["sh", "bash", "dash", "zsh", "cmd", "pwsh", "powershell"];

    public static string? NameOf(int pid)
    {
        try
        {
            if (OperatingSystem.IsLinux()) return File.ReadAllText($"/proc/{pid}/comm").Trim();
            if (OperatingSystem.IsMacOS()) return MacName(pid);
            if (OperatingSystem.IsWindows()) return WindowsEntry(pid)?.Name;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException)
        {
        }
        return null;
    }

    public static bool IsShell(string? name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        var stem = name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
        return Shells.Contains(stem, StringComparer.OrdinalIgnoreCase);
    }

    public static int? FirstNonShell(IReadOnlyList<int> pids, Func<int, string?> nameOf)
    {
        foreach (var pid in pids)
            if (!IsShell(nameOf(pid))) return pid;
        return pids.Count > 0 ? pids[0] : null;
    }

    public static int? ClaudePid(int self) => FirstNonShell(Ancestors(self), NameOf);

    public static IReadOnlyList<int> Ancestors(int pid, int max = 32)
    {
        var result = new List<int>();
        var seen = new HashSet<int> { pid };
        var current = pid;
        while (result.Count < max && ParentOf(current) is { } parent && parent > 1 && seen.Add(parent))
        {
            result.Add(parent);
            current = parent;
        }
        return result;
    }

    private static int? LinuxParent(int pid)
    {
        var stat = File.ReadAllText($"/proc/{pid}/stat");
        var close = stat.LastIndexOf(')');
        if (close < 0) return null;
        var fields = stat[(close + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return fields.Length > 1 ? int.Parse(fields[1], CultureInfo.InvariantCulture) : null;
    }

    private static int? MacParent(int pid)
    {
        Span<byte> buf = stackalloc byte[BsdInfoSize];
        return proc_pidinfo(pid, ProcPidTBsdInfo, 0, buf, buf.Length) == BsdInfoSize
            ? (int)BitConverter.ToUInt32(buf[BsdInfoPpidOffset..])
            : null;
    }

    private static string? MacName(int pid)
    {
        Span<byte> buf = stackalloc byte[MacNameBytes];
        var n = proc_name(pid, buf, (uint)buf.Length);
        return n > 0 ? System.Text.Encoding.UTF8.GetString(buf[..n]) : null;
    }

    [LibraryImport("libproc")]
    private static partial int proc_name(int pid, Span<byte> buffer, uint bufferSize);

    [LibraryImport("libproc")]
    private static partial int proc_pidinfo(int pid, int flavor, ulong arg, Span<byte> buffer, int bufferSize);

    private static (int Parent, string Name)? WindowsEntry(int pid)
    {
        var snapshot = CreateToolhelp32Snapshot(Th32CsSnapProcess, 0);
        if (snapshot == new IntPtr(-1)) return null;
        try
        {
            var x64 = IntPtr.Size == 8;
            var ppidOffset = x64 ? 32 : 24;
            var nameOffset = x64 ? 44 : 36;
            Span<byte> entry = stackalloc byte[x64 ? 568 : 556];
            BitConverter.TryWriteBytes(entry, entry.Length);
            for (var ok = Process32FirstW(snapshot, entry); ok; ok = Process32NextW(snapshot, entry))
                if (BitConverter.ToUInt32(entry[8..]) == pid)
                {
                    var chars = MemoryMarshal.Cast<byte, char>(entry.Slice(nameOffset, 520));
                    var end = chars.IndexOf('\0');
                    return ((int)BitConverter.ToUInt32(entry[ppidOffset..]), new string(end < 0 ? chars : chars[..end]));
                }
            return null;
        }
        finally
        {
            CloseHandle(snapshot);
        }
    }

    [LibraryImport("kernel32")]
    private static partial IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

    [LibraryImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool Process32FirstW(IntPtr snapshot, Span<byte> entry);

    [LibraryImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool Process32NextW(IntPtr snapshot, Span<byte> entry);

    [LibraryImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(IntPtr handle);
}
