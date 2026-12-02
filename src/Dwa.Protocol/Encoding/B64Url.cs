using System.Buffers.Text;

namespace Dwa.Protocol;

public static class B64Url
{
    public static string Encode(ReadOnlySpan<byte> data) => Base64Url.EncodeToString(data);

    public static byte[] Decode(string text) => Base64Url.DecodeFromChars(text);

    public static bool TryDecode(string text, out byte[] data)
    {
        try
        {
            data = Base64Url.DecodeFromChars(text);
            return true;
        }
        catch (FormatException)
        {
            data = [];
            return false;
        }
    }
}
