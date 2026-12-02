using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Dwa.Client.Ipc;

namespace Dwa.Client.Mcp;

public sealed partial class KeepAwake : IDisposable
{
    private const uint EsContinuous = 0x80000000;
    private const uint EsSystemRequired = 0x00000001;

    private readonly bool _enabled;
    private readonly int? _watchPid;
    private readonly Lock _gate = new();
    private Process? _child;
    private ManualResetEventSlim? _release;
    private Thread? _thread;

    public KeepAwake() : this(Environment.GetEnvironmentVariable, ProcessTree.ParentOf(Environment.ProcessId))
    {
    }

    internal KeepAwake(Func<string, string?> env, int? watchPid)
    {
        _enabled = env("DWA_KEEP_AWAKE") == "1";
        _watchPid = watchPid;
    }

    internal int? ChildPid
    {
        get
        {
            lock (_gate) return _child?.Id;
        }
    }

    public void Set(bool needed)
    {
        if (!_enabled) return;
        lock (_gate)
        {
            if (needed) Start();
            else Stop();
        }
    }

    private void Start()
    {
        if (_child is not null || _thread is not null) return;
        if (OperatingSystem.IsWindows())
        {
            var release = new ManualResetEventSlim();
            _release = release;
            _thread = new Thread(() =>
            {
                SetThreadExecutionState(EsContinuous | EsSystemRequired);
                release.Wait();
                SetThreadExecutionState(EsContinuous);
            }) { IsBackground = true, Name = "dwa-keep-awake" };
            _thread.Start();
            return;
        }
        var psi = OperatingSystem.IsMacOS() ? Command("caffeinate", "-i") : Command("systemd-inhibit", "--what=idle:sleep", "--mode=block", "--who=dw-agents", "--why=working");
        if (OperatingSystem.IsMacOS())
        {
            if (_watchPid is { } pid)
            {
                psi.ArgumentList.Add("-w");
                psi.ArgumentList.Add(pid.ToString());
            }
        }
        else
        {
            psi.ArgumentList.Add("sleep");
            psi.ArgumentList.Add("infinity");
        }
        try
        {
            _child = Process.Start(psi);
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or IOException)
        {
            _child = null;
        }
    }

    private static ProcessStartInfo Command(string file, params string[] args)
    {
        var psi = new ProcessStartInfo(file)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        return psi;
    }

    private void Stop()
    {
        if (_release is not null)
        {
            _release.Set();
            _thread?.Join(2000);
            _release.Dispose();
            _release = null;
            _thread = null;
        }
        if (_child is not null)
        {
            try
            {
                _child.Kill(true);
                _child.WaitForExit(2000);
            }
            catch (Exception e) when (e is InvalidOperationException or Win32Exception)
            {
            }
            _child.Dispose();
            _child = null;
        }
    }

    public void Dispose()
    {
        lock (_gate) Stop();
    }

    [LibraryImport("kernel32")]
    private static partial uint SetThreadExecutionState(uint flags);
}
