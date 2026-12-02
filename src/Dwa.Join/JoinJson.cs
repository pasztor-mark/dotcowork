using System.Text.Json.Serialization;

namespace Dwa.Join;

public sealed class CreateRoomRequest
{
    public Guid RoomId { get; set; }
    public string? Name { get; set; }
    public string? LinkVerifier { get; set; }
    public string? PwVerifier { get; set; }
}

public sealed class JoinRequest
{
    public string? LinkAuth { get; set; }
    public string? PwAuth { get; set; }
    public string? Name { get; set; }
}

public sealed class SessionRequest
{
    public string? Name { get; set; }
    public string? MemberSecret { get; set; }
    public string? LeaseId { get; set; }
}

public sealed record SessionCreated(int Slot, string SenderId, string Token, DateTimeOffset ExpiresAt, string LeaseId);

public sealed record TokenResult(string Token, DateTimeOffset ExpiresAt);

public sealed record RoomCreated(Guid RoomId);

public sealed record JoinResult(string MemberSecret, string RoomName);

public sealed record ErrorBody(string Error);

public sealed record RoomSummary(Guid RoomId, string Name, DateTimeOffset CreatedAt, bool Closed, List<string> Members);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(CreateRoomRequest))]
[JsonSerializable(typeof(JoinRequest))]
[JsonSerializable(typeof(SessionRequest))]
[JsonSerializable(typeof(SessionCreated))]
[JsonSerializable(typeof(TokenResult))]
[JsonSerializable(typeof(RoomCreated))]
[JsonSerializable(typeof(JoinResult))]
[JsonSerializable(typeof(ErrorBody))]
[JsonSerializable(typeof(List<RoomSummary>))]
[JsonSerializable(typeof(JoinState))]
public sealed partial class JoinJson : JsonSerializerContext;
