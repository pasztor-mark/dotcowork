using System.Text.Json;

namespace Dwa.Tests;

public class PluginManifestTests
{
    const string Launcher = "${CLAUDE_PLUGIN_ROOT}/bin/dwa";
    const string QuotedLauncher = "\"" + Launcher + "\"";

    static readonly string Root = FindRoot();

    static string FindRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "dw-agents.slnx")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("dw-agents.slnx not found above the test assembly");
    }

    static JsonDocument Load(string relative) =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(Root, relative)));

    static IEnumerable<JsonElement> EventEntries(JsonElement matchers) =>
        matchers.EnumerateArray().SelectMany(m => m.GetProperty("hooks").EnumerateArray());

    static IEnumerable<JsonElement> AllEntries(JsonElement hooks) =>
        hooks.EnumerateObject().SelectMany(e => EventEntries(e.Value));

    [Fact]
    public void HooksJson_HasTheSixEvents()
    {
        using var doc = Load("plugin/hooks/hooks.json");
        var events = doc.RootElement.GetProperty("hooks").EnumerateObject().Select(p => p.Name);
        string[] expected = ["PostToolUse", "PreToolUse", "SessionEnd", "SessionStart", "Stop", "UserPromptSubmit"];
        Assert.Equal(expected, events.Order());
    }

    [Fact]
    public void HooksJson_ToolHooksMatchEveryTool()
    {
        using var doc = Load("plugin/hooks/hooks.json");
        var hooks = doc.RootElement.GetProperty("hooks");
        Assert.Equal("*", hooks.GetProperty("PreToolUse")[0].GetProperty("matcher").GetString());
        Assert.Equal("*", hooks.GetProperty("PostToolUse")[0].GetProperty("matcher").GetString());
    }

    [Fact]
    public void HooksJson_StopHasAsyncRewakeWaiter()
    {
        using var doc = Load("plugin/hooks/hooks.json");
        var stop = EventEntries(doc.RootElement.GetProperty("hooks").GetProperty("Stop")).ToList();
        var waiter = Assert.Single(stop, h => h.GetProperty("command").GetString() == $"{QuotedLauncher} hook wait");
        Assert.True(waiter.GetProperty("async").GetBoolean());
        Assert.True(waiter.GetProperty("asyncRewake").GetBoolean());
        Assert.Contains(stop, h => h.GetProperty("command").GetString() == $"{QuotedLauncher} hook Stop");
    }

    [Fact]
    public void HooksJson_TimeoutsAndAsyncFlags()
    {
        using var doc = Load("plugin/hooks/hooks.json");
        var hooks = doc.RootElement.GetProperty("hooks");
        Assert.Equal(10, EventEntries(hooks.GetProperty("PreToolUse")).Single().GetProperty("timeout").GetInt32());
        var stop = EventEntries(hooks.GetProperty("Stop")).ToList();
        var stopHook = Assert.Single(stop, h => h.GetProperty("command").GetString() == $"{QuotedLauncher} hook Stop");
        Assert.Equal(15, stopHook.GetProperty("timeout").GetInt32());
        foreach (var h in AllEntries(hooks))
        {
            var isWait = h.GetProperty("command").GetString() == $"{QuotedLauncher} hook wait";
            Assert.Equal(isWait, h.TryGetProperty("async", out _));
            Assert.Equal(isWait, h.TryGetProperty("asyncRewake", out _));
        }
    }

    [Fact]
    public void RoomCommand_UiLineQuotesPluginRoot()
    {
        var text = File.ReadAllText(Path.Combine(Root, "plugin/commands/room.md"));
        Assert.Contains($"{QuotedLauncher} ui", text);
    }

    [Fact]
    public void HooksJson_EveryCommandUsesPluginLauncher()
    {
        using var doc = Load("plugin/hooks/hooks.json");
        var commands = AllEntries(doc.RootElement.GetProperty("hooks")).Select(h => h.GetProperty("command").GetString()!).ToList();
        Assert.NotEmpty(commands);
        Assert.All(commands, c => Assert.StartsWith($"{QuotedLauncher} hook ", c));
    }

    [Fact]
    public void PluginJson_RunsMcpServerThroughLauncher()
    {
        using var doc = Load("plugin/.claude-plugin/plugin.json");
        var root = doc.RootElement;
        Assert.Equal("dw-agents", root.GetProperty("name").GetString());
        Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("version").GetString()));
        var server = root.GetProperty("mcpServers").GetProperty("dw-agents");
        Assert.Equal(Launcher, server.GetProperty("command").GetString());
        Assert.Equal(["mcp"], server.GetProperty("args").EnumerateArray().Select(a => a.GetString()));
    }

    [Fact]
    public void MarketplaceJson_InstallsThePluginFromTheReleaseRef()
    {
        using var doc = Load(".claude-plugin/marketplace.json");
        var root = doc.RootElement;
        Assert.Equal("dw-agents", root.GetProperty("name").GetString());
        var plugin = Assert.Single(root.GetProperty("plugins").EnumerateArray());
        Assert.Equal("dw-agents", plugin.GetProperty("name").GetString());
        var source = plugin.GetProperty("source");
        Assert.Equal("git-subdir", source.GetProperty("source").GetString());
        Assert.Equal("https://github.com/pasztor-mark/dw-agents.git", source.GetProperty("url").GetString());
        Assert.Equal("plugin", source.GetProperty("path").GetString());
        Assert.Equal("release", source.GetProperty("ref").GetString());
    }
}
