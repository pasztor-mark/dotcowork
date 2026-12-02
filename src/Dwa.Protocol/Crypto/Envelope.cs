using System.Security.Cryptography;
using System.Text;

namespace Dwa.Protocol.Crypto;

public static class Envelope
{
    public const string Prefix = "dwa1.";
    public const int MaxPlaintextBytes = 49120;
    private const int NonceSize = 12;
    private const int TagSize = 16;

    public static string Seal(ReadOnlySpan<byte> roomKey, Guid roomId, string senderId, ReadOnlySpan<byte> plaintext)
    {
        if (plaintext.Length > MaxPlaintextBytes)
            throw new ArgumentException($"Plaintext exceeds {MaxPlaintextBytes} bytes.", nameof(plaintext));
        var payload = new byte[NonceSize + plaintext.Length + TagSize];
        RandomNumberGenerator.Fill(payload.AsSpan(0, NonceSize));
        using var aes = new AesGcm(roomKey, TagSize);
        aes.Encrypt(
            payload.AsSpan(0, NonceSize),
            plaintext,
            payload.AsSpan(NonceSize, plaintext.Length),
            payload.AsSpan(NonceSize + plaintext.Length, TagSize),
            Aad(roomId, senderId));
        return Prefix + B64Url.Encode(payload);
    }

    public static bool TryOpen(ReadOnlySpan<byte> roomKey, Guid roomId, string senderId, string content, out byte[] plaintext)
    {
        plaintext = [];
        if (!content.StartsWith(Prefix, StringComparison.Ordinal)) return false;
        if (!B64Url.TryDecode(content[Prefix.Length..], out var payload)) return false;
        if (payload.Length < NonceSize + TagSize) return false;
        var length = payload.Length - NonceSize - TagSize;
        var result = new byte[length];
        try
        {
            using var aes = new AesGcm(roomKey, TagSize);
            aes.Decrypt(
                payload.AsSpan(0, NonceSize),
                payload.AsSpan(NonceSize, length),
                payload.AsSpan(NonceSize + length, TagSize),
                result,
                Aad(roomId, senderId));
        }
        catch (CryptographicException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
        plaintext = result;
        return true;
    }

    private static byte[] Aad(Guid roomId, string senderId) => Encoding.UTF8.GetBytes($"{roomId:D}|{senderId}");
}
