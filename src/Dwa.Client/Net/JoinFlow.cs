using Dwa.Client.Local;
using Dwa.Protocol;
using Dwa.Protocol.Crypto;

namespace Dwa.Client.Net;

public static class JoinFlow
{
    public static Task<RoomSecrets> JoinAsync(InviteLink link, string password, string name, CancellationToken ct) =>
        JoinAsync(link, password, name, null, DwaPaths.ConfigDir, ct);

    internal static async Task<RoomSecrets> JoinAsync(InviteLink link, string password, string name, HttpMessageHandler? handler,
        string configDir, CancellationToken ct)
    {
        var (pwAuth, pwKey) = await Task.Run(() => (RoomCrypto.PasswordAuth(password, link.RoomId), RoomCrypto.PasswordKey(password, link.RoomId)), ct);
        using var http = new HttpClient(handler ?? new SocketsHttpHandler(), handler is null)
        {
            BaseAddress = link.Server,
            Timeout = TimeSpan.FromSeconds(30),
        };
        var (memberSecret, roomName) = await new JoinClient(http).JoinAsync(link.RoomId, B64Url.Encode(RoomCrypto.LinkAuth(link.Secret)), B64Url.Encode(pwAuth), name, ct);
        var secrets = new RoomSecrets(link.Server, link.RoomId, roomName, link.Secret, pwKey, name, memberSecret);
        SecretStore.Save(secrets, configDir);
        return secrets;
    }
}
