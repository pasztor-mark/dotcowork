using System.Text.Json.Serialization;
using Dwa.Client.Engine;
using Dwa.Client.Local;
using Dwa.Client.Net;

namespace Dwa.Client;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(CreateRoomBody))]
[JsonSerializable(typeof(JoinBody))]
[JsonSerializable(typeof(JoinReply))]
[JsonSerializable(typeof(SessionBody))]
[JsonSerializable(typeof(SessionLease))]
[JsonSerializable(typeof(TokenReply))]
[JsonSerializable(typeof(ErrorReply))]
[JsonSerializable(typeof(SendBody))]
[JsonSerializable(typeof(SendReply))]
[JsonSerializable(typeof(HistoryPage))]
[JsonSerializable(typeof(SseMessage))]
[JsonSerializable(typeof(SsePresence))]
[JsonSerializable(typeof(CacheLine))]
[JsonSerializable(typeof(RoomSecrets))]
[JsonSerializable(typeof(ProjectBinding))]
internal sealed partial class ClientJson : JsonSerializerContext;
