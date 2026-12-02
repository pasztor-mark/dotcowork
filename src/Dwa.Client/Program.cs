using System.Reflection;
using System.Text;
using System.Text.Json;
using Dwa.Client.Cli;
using Dwa.Client.Hooks;
using Dwa.Client.Ipc;
using Dwa.Client.Local;
using Dwa.Client.Mcp;
using Dwa.Client.Ui;

namespace Dwa.Client;

internal static class Program
{
    private static readonly TimeSpan HookTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(14);
    internal const string NoEngine = HookDecider.Unreachable + " (is the dotcowork MCP server running? /mcp)";
    private static readonly TimeSpan StatusTimeout = TimeSpan.FromMilliseconds(400);

    private static async Task<int> Main(string[] args)
    {
        switch (args.Length > 0 ? args[0] : null)
        {
            case "--version":
                Console.WriteLine(typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0");
                return 0;
            case "hook" when args.Length > 1 && args[1] == "wait":
                return await RelayAsync("""{"op":"wait"}"""u8.ToArray(), Timeout.InfiniteTimeSpan, null);
            case "hook" when args.Length > 1:
                return await HookAsync();
            case "status":
                return await StatusAsync();
            case "mcp":
                return await McpHost.RunAsync();
            case "ui":
                return await UiCommand.RunAsync(args[1..]);
            case "create" or "join" or "approve" or "drop" or "edit" or "pause" or "resume" or "rooms" or "leave" or "invite":
                return await Commands.MainAsync(args);
            default:
                Console.Error.WriteLine(Commands.Usage);
                return 2;
        }
    }

    private static async Task<int> HookAsync()
    {
        var stdin = await ReadStdinAsync();
        if (Request("hook", stdin) is not { } line) return 0;
        HookInput? edit = null;
        string? hookEvent = null;
        try
        {
            var input = HookInput.Parse(stdin);
            hookEvent = input.Event;
            if (input.Event == "PreToolUse" && HookDecider.IsEdit(input.ToolName)) edit = input;
        }
        catch (JsonException)
        {
        }
        return await RelayAsync(line, RelayTimeout(hookEvent), edit);
    }

    private static async Task<int> StatusAsync()
    {
        var stdin = await ReadStdinAsync();
        return Request("status", stdin) is { } line ? await RelayAsync(line, StatusTimeout, null) : 0;
    }

    private static byte[]? Request(string op, byte[] stdin)
    {
        try
        {
            using var doc = JsonDocument.Parse(stdin);
            return JsonSerializer.SerializeToUtf8Bytes(new IpcRequest(op, doc.RootElement), IpcJson.Default.IpcRequest);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static TimeSpan RelayTimeout(string? hookEvent) => hookEvent == "Stop" ? StopTimeout : HookTimeout;

    private static ProjectBinding? Binding(string cwd, string? projectDir) =>
        ProjectBinding.Find(cwd.Length > 0 ? cwd : Environment.CurrentDirectory, projectDir);

    internal static HookResult? NoSocketFallback(string cwd, string? projectDir, string configDir) =>
        Binding(cwd, projectDir) is { } b && SecretStore.Load(b.RoomId, configDir) is not null ? HookResult.Deny(NoEngine) : null;

    internal static HookResult? EditFallback(bool connectFailed, string cwd, string? projectDir) =>
        connectFailed && Binding(cwd, projectDir) is null ? null : HookResult.Deny(HookDecider.Unreachable);

    private static async Task<int> RelayAsync(byte[] line, TimeSpan timeout, HookInput? editGate)
    {
        var projectDir = Environment.GetEnvironmentVariable("CLAUDE_PROJECT_DIR");
        HookResult? result;
        if (SocketClient.FindSocket() is not { } socket)
        {
            result = editGate is null ? null : NoSocketFallback(editGate.Cwd, projectDir, DwaPaths.ConfigDir);
        }
        else
        {
            var reply = await SocketClient.SendDetailedAsync(socket, line, timeout);
            result = reply.Result;
            if (result is null && editGate is not null)
                result = EditFallback(reply.ConnectFailed, editGate.Cwd, projectDir);
        }
        if (result is null) return 0;
        if (result.Stdout is { Length: > 0 } o) await WriteAsync(Console.OpenStandardOutput(), o);
        if (result.Stderr is { Length: > 0 } e) await WriteAsync(Console.OpenStandardError(), e);
        return result.ExitCode;
    }

    private static async Task<byte[]> ReadStdinAsync()
    {
        using var ms = new MemoryStream();
        await Console.OpenStandardInput().CopyToAsync(ms);
        return ms.ToArray();
    }

    private static async Task WriteAsync(Stream stream, string text)
    {
        await stream.WriteAsync(Encoding.UTF8.GetBytes(text));
        await stream.FlushAsync();
    }
}
