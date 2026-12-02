using Dotwire.Host;

namespace Dwa.Join;

public interface IDotwireRooms
{
    Task AddMemberAsync(Guid room, string userId, CancellationToken ct);
    Task RemoveMemberAsync(Guid room, string userId, CancellationToken ct);
    Task<IReadOnlyList<string>> MembersAsync(Guid room, CancellationToken ct);
    (string Token, DateTimeOffset ExpiresAt) MintMemberToken(string userId);
}

public sealed class DotwireRooms(IDotwireHostClient client, TimeProvider time, TimeSpan ttl) : IDotwireRooms
{
    public Task AddMemberAsync(Guid room, string userId, CancellationToken ct) =>
        client.AddRoomMembersAsync(room, [userId], true, ct);

    public Task RemoveMemberAsync(Guid room, string userId, CancellationToken ct) =>
        client.RemoveRoomMemberAsync(room, userId, ct);

    public Task<IReadOnlyList<string>> MembersAsync(Guid room, CancellationToken ct) =>
        client.GetRoomMembersAsync(room, ct);

    public (string Token, DateTimeOffset ExpiresAt) MintMemberToken(string userId)
    {
        var expires = time.GetUtcNow() + ttl;
        return (client.MintToken(userId, "member", ttl: ttl), expires);
    }
}
