namespace Dwa.Protocol.Crypto;

public sealed record InviteLink(Uri Server, Guid RoomId, byte[] Secret)
{
    public override string ToString() =>
        $"{Server.GetLeftPart(UriPartial.Authority)}/join/{RoomId:D}#{B64Url.Encode(Secret)}";

    public static bool TryParse(string text, out InviteLink? link)
    {
        link = null;
        if (!Uri.TryCreate(text.Trim(), UriKind.Absolute, out var uri)) return false;
        var local = uri.Host is "localhost" or "127.0.0.1";
        if (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && local)) return false;
        if (!string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query)) return false;
        var path = uri.AbsolutePath;
        if (!path.StartsWith("/join/", StringComparison.Ordinal)) return false;
        if (!Guid.TryParseExact(path["/join/".Length..], "D", out var roomId)) return false;
        if (uri.Fragment.Length < 2 || !B64Url.TryDecode(uri.Fragment[1..], out var secret) || secret.Length != 32) return false;
        link = new InviteLink(new Uri(uri.GetLeftPart(UriPartial.Authority) + "/"), roomId, secret);
        return true;
    }
}
