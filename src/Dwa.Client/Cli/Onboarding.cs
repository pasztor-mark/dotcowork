using System.ComponentModel;
using System.Diagnostics;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dwa.Client.Git;
using Dwa.Client.Local;

namespace Dwa.Client.Cli;

internal enum StatusLineOutcome { Written, Unchanged, Conflict }

public static class Onboarding
{
    private const string Marketplace = "pasztor-mark/dw-agents";
    private const string PluginRef = "dw-agents@dw-agents";
    private const string IgnoreLine = ".claude/dwa.json";
    private static readonly string[][] InstallSteps =
    [
        ["plugin", "marketplace", "add", Marketplace],
        ["plugin", "install", PluginRef],
    ];

    public static Task EnsurePluginAsync(CancellationToken ct) => EnsurePluginAsync(new CliEnv(), ct);

    public static void OfferStatusLine(string dwaPath, bool replace) => OfferStatusLine(new CliEnv(), dwaPath, replace);

    public static void BindProject(string cwd, ProjectBinding b) => ProjectBinding.Write(GitRoot(cwd) ?? cwd, b);

    internal static string? GitRoot(string cwd)
    {
        try
        {
            return new GitProbe().RepoRoot(cwd);
        }
        catch (Exception e) when (e is TimeoutException or IOException or Win32Exception)
        {
            return null;
        }
    }

    internal static async Task EnsurePluginAsync(CliEnv env, CancellationToken ct)
    {
        var list = await env.RunClaude(["plugin", "list"], ct);
        if (list is { Code: 0 } && list.Value.Output.Contains("dw-agents", StringComparison.Ordinal))
        {
            env.Out.WriteLine("Plugin dw-agents is already installed.");
            return;
        }
        var commands = InstallSteps.Select(s => "claude " + string.Join(' ', s)).ToList();
        if (list is null)
        {
            env.Out.WriteLine("The claude CLI was not found. Install Claude Code, then run:");
            foreach (var c in commands) env.Out.WriteLine($"  {c}");
            return;
        }
        env.Out.WriteLine("The dw-agents plugin is not installed. Install it with:");
        foreach (var c in commands) env.Out.WriteLine($"  {c}");
        if (!env.Confirm("Run these commands now?"))
        {
            env.Out.WriteLine("Skipped plugin install.");
            return;
        }
        foreach (var step in InstallSteps)
        {
            var r = await env.RunClaude(step, ct);
            if (r is not { Code: 0 })
            {
                env.Err.WriteLine($"claude {string.Join(' ', step)} failed{(r is null ? "" : $" (exit {r.Value.Code}): {Tail(r.Value.Output)}")}");
                return;
            }
        }
        env.Out.WriteLine("Plugin installed.");
    }

    private static string Tail(string text) => text.Trim() is { Length: > 500 } t ? t[^500..] : text.Trim();

    internal static void OfferStatusLine(CliEnv env, string dwaPath, bool replace)
    {
        StatusLineOutcome outcome;
        try
        {
            outcome = MergeStatusLine(env.SettingsPath, dwaPath, replace, apply: false);
        }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            env.Err.WriteLine($"Cannot read {env.SettingsPath}: {e.Message}");
            return;
        }
        if (outcome == StatusLineOutcome.Unchanged)
        {
            env.Out.WriteLine("Status line is already configured.");
            return;
        }
        if (outcome == StatusLineOutcome.Conflict)
        {
            env.Err.WriteLine($"{env.SettingsPath} already has a different statusLine; leaving it. Use --replace-statusline to replace it.");
            return;
        }
        env.Out.WriteLine($"Status line entry for {env.SettingsPath}:");
        env.Out.WriteLine(Serialize(new JsonObject { ["statusLine"] = StatusLineNode(dwaPath) }, indented: false));
        env.Out.WriteLine($"It runs {dwaPath}; if that binary moves (for example an npx cache or a plugin update), run `dwa join <link> --replace-statusline` again.");
        if (!env.Confirm("Add it to settings.json?"))
        {
            env.Out.WriteLine("Skipped status line.");
            return;
        }
        try
        {
            MergeStatusLine(env.SettingsPath, dwaPath, replace, apply: true);
            env.Out.WriteLine("Status line added.");
        }
        catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            env.Err.WriteLine($"Could not update {env.SettingsPath}: {e.Message}");
        }
    }

    internal static StatusLineOutcome MergeStatusLine(string settingsPath, string dwaPath, bool replace, bool apply = true)
    {
        var root = ReadSettings(settingsPath);
        var wanted = StatusLineNode(dwaPath);
        if (root["statusLine"] is { } current)
        {
            if (JsonNode.DeepEquals(current, wanted)) return StatusLineOutcome.Unchanged;
            if (!replace) return StatusLineOutcome.Conflict;
        }
        if (apply)
        {
            root["statusLine"] = wanted;
            WriteSettings(settingsPath, root);
        }
        return StatusLineOutcome.Written;
    }

    internal static string StatusLineCommand(string dwaPath) => $"\"{dwaPath.Replace('\\', '/')}\" status";

    private static JsonObject StatusLineNode(string dwaPath) => new()
    {
        ["type"] = "command",
        ["command"] = StatusLineCommand(dwaPath),
        ["refreshInterval"] = 5,
    };

    private static JsonObject ReadSettings(string path)
    {
        if (!File.Exists(path)) return new JsonObject();
        var bytes = File.ReadAllBytes(path);
        if (System.Text.Encoding.UTF8.GetString(bytes).Trim().Length == 0) return new JsonObject();
        try
        {
            return JsonNode.Parse(bytes) as JsonObject ?? throw new InvalidDataException("settings.json is not a JSON object");
        }
        catch (JsonException)
        {
            throw new InvalidDataException("settings.json is not valid JSON");
        }
    }

    private static void WriteSettings(string path, JsonObject root)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(dir);
        var temp = Path.Combine(dir, $".settings.{Environment.ProcessId}.tmp");
        File.WriteAllText(temp, Serialize(root, indented: true) + "\n");
        if (!OperatingSystem.IsWindows() && File.Exists(path)) File.SetUnixFileMode(temp, File.GetUnixFileMode(path));
        File.Move(temp, path, true);
    }

    private static string Serialize(JsonNode node, bool indented)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = indented, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            node.WriteTo(w);
        return System.Text.Encoding.UTF8.GetString(ms.ToArray());
    }

    internal static void OfferGitignore(CliEnv env, string cwd)
    {
        if (GitRoot(cwd) is not { } root) return;
        var file = Path.Combine(root, ".gitignore");
        var existing = File.Exists(file) ? File.ReadAllText(file) : "";
        if (existing.Split('\n').Select(l => l.Trim().TrimStart('/')).Contains(IgnoreLine)) return;
        if (!env.Confirm($"Add {IgnoreLine} to .gitignore?")) return;
        File.AppendAllText(file, (existing.Length == 0 || existing.EndsWith('\n') ? "" : "\n") + IgnoreLine + "\n");
        env.Out.WriteLine("Added to .gitignore.");
    }
}
