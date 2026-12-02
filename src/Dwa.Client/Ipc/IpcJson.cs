using System.Text.Json;
using System.Text.Json.Serialization;

namespace Dwa.Client.Ipc;

internal sealed record IpcRequest(string Op, JsonElement? Input = null);

internal sealed record IpcResponse(int Exit, string? Stdout = null, string? Stderr = null);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(IpcRequest))]
[JsonSerializable(typeof(IpcResponse))]
internal sealed partial class IpcJson : JsonSerializerContext;
