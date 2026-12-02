using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Dwa.Client.Hooks;

public sealed record HookResult(int ExitCode, string? Stdout, string? Stderr)
{
    public const int MaxContextChars = 10_000;

    public static HookResult None { get; } = new(0, null, null);

    public static HookResult Deny(string reason) => Json(w =>
    {
        w.WriteStartObject("hookSpecificOutput");
        w.WriteString("hookEventName", "PreToolUse");
        w.WriteString("permissionDecision", "deny");
        w.WriteString("permissionDecisionReason", reason);
        w.WriteEndObject();
    });

    public static HookResult Block(string reason) => Json(w =>
    {
        w.WriteString("decision", "block");
        w.WriteString("reason", reason);
    });

    public static HookResult Context(string eventName, string text) => Json(w =>
    {
        w.WriteStartObject("hookSpecificOutput");
        w.WriteString("hookEventName", eventName);
        w.WriteString("additionalContext", RoomText.Truncate(text, MaxContextChars));
        w.WriteEndObject();
    });

    private static HookResult Json(Action<Utf8JsonWriter> body)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            body(w);
            w.WriteEndObject();
        }
        return new HookResult(0, Encoding.UTF8.GetString(ms.ToArray()), null);
    }
}
