using System.Security.Cryptography;
using System.Text;

namespace Dwa.Protocol.Crypto;

public static class RoomCrypto
{
    public const int Pbkdf2Iterations = 600_000;

    public static byte[] LinkAuth(ReadOnlySpan<byte> roomSecret) => Hkdf(roomSecret, "dwa/v1/link-auth"u8);

    public static byte[] PasswordAuth(string password, Guid roomId) => Pbkdf2(password, roomId, "dwa/v1/pw-auth");

    public static byte[] PasswordKey(string password, Guid roomId) => Pbkdf2(password, roomId, "dwa/v1/pw-enc");

    public static byte[] RoomKey(ReadOnlySpan<byte> roomSecret, ReadOnlySpan<byte> passwordKey)
    {
        if (roomSecret.Length != 32) throw new ArgumentException("Room secret must be 32 bytes.", nameof(roomSecret));
        if (passwordKey.Length != 32) throw new ArgumentException("Password key must be 32 bytes.", nameof(passwordKey));
        Span<byte> ikm = stackalloc byte[64];
        roomSecret.CopyTo(ikm);
        passwordKey.CopyTo(ikm[32..]);
        return Hkdf(ikm, "dwa/v1/room-key"u8);
    }

    public static string Verifier(ReadOnlySpan<byte> proof) => B64Url.Encode(SHA256.HashData(proof));

    public static byte[] NewSecret() => RandomNumberGenerator.GetBytes(32);

    private static byte[] Hkdf(ReadOnlySpan<byte> ikm, ReadOnlySpan<byte> info)
    {
        var output = new byte[32];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, output, [], info);
        return output;
    }

    private static byte[] Pbkdf2(string password, Guid roomId, string purpose) =>
        Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password),
            Encoding.UTF8.GetBytes(roomId.ToString("D") + purpose),
            Pbkdf2Iterations,
            HashAlgorithmName.SHA256,
            32);
}
