using System.Text.Json;
using System.Text.Json.Serialization;

namespace Dwa.Protocol.Events;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(RoomEvent))]
internal partial class ProtocolJson : JsonSerializerContext;
