using System.Text.Encodings.Web;
using System.Text.Json;

namespace Dwa.Client.Mcp;

internal sealed class ToolException(string message) : Exception(message);

internal static class McpJson
{
    private static readonly JsonWriterOptions Options = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static byte[] Reply(JsonElement? id, Action<Utf8JsonWriter> body)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, Options))
        {
            w.WriteStartObject();
            w.WriteString("jsonrpc", "2.0");
            w.WritePropertyName("id");
            if (id is { } i) i.WriteTo(w);
            else w.WriteNullValue();
            body(w);
            w.WriteEndObject();
        }
        return ms.ToArray();
    }

    public static byte[] Error(JsonElement? id, int code, string message) => Reply(id, w =>
    {
        w.WriteStartObject("error");
        w.WriteNumber("code", code);
        w.WriteString("message", message);
        w.WriteEndObject();
    });

    public static byte[] ToolResult(JsonElement id, string text, bool isError) => Reply(id, w =>
    {
        w.WriteStartObject("result");
        w.WriteStartArray("content");
        w.WriteStartObject();
        w.WriteString("type", "text");
        w.WriteString("text", text);
        w.WriteEndObject();
        w.WriteEndArray();
        if (isError) w.WriteBoolean("isError", true);
        w.WriteEndObject();
    });

    public static string? OptString(JsonElement args, string name)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null) return null;
        if (v.ValueKind != JsonValueKind.String) throw new ToolException($"{name} must be a string");
        return v.GetString();
    }

    public static string String(JsonElement args, string name) =>
        OptString(args, name) is { Length: > 0 } s ? s : throw new ToolException($"{name} is required");

    public static int? OptInt(JsonElement args, string name)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null) return null;
        return v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : throw new ToolException($"{name} must be an integer");
    }

    public static long? OptLong(JsonElement args, string name)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null) return null;
        return v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var i) ? i : throw new ToolException($"{name} must be an integer");
    }

    public static bool? OptBool(JsonElement args, string name)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null) return null;
        return v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : throw new ToolException($"{name} must be a boolean");
    }

    public static string[]? OptStrings(JsonElement args, string name)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null) return null;
        if (v.ValueKind != JsonValueKind.Array) throw new ToolException($"{name} must be an array of strings");
        return v.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString()! : throw new ToolException($"{name} must be an array of strings")).ToArray();
    }

    public static string[] Strings(JsonElement args, string name) =>
        OptStrings(args, name) is { Length: > 0 } a ? a : throw new ToolException($"{name} is required");
}
