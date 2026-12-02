using System.Text.Json;

namespace Dwa.Client.Hooks;

public sealed record HookInput(string Event, string Cwd, string? SessionId, string? ToolName, JsonElement? ToolInput, bool StopHookActive)
{
    public static HookInput Parse(ReadOnlySpan<byte> json)
    {
        using var doc = JsonDocument.Parse(json.ToArray());
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new JsonException("hook input must be an object");
        return new HookInput(
            Str(root, "hook_event_name") ?? "",
            Str(root, "cwd") ?? "",
            Str(root, "session_id"),
            Str(root, "tool_name"),
            root.TryGetProperty("tool_input", out var ti) && ti.ValueKind != JsonValueKind.Null ? ti.Clone() : null,
            root.TryGetProperty("stop_hook_active", out var sha) && sha.ValueKind == JsonValueKind.True);
    }

    private static string? Str(JsonElement o, string name) =>
        o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
