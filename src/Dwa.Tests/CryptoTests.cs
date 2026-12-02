using System.Diagnostics;
using Dwa.Protocol;
using Dwa.Protocol.Crypto;

namespace Dwa.Tests;

public class CryptoTests(ITestOutputHelper output)
{
    private static readonly Guid Room = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private static readonly Guid OtherRoom = Guid.Parse("66666666-2222-3333-4444-555555555555");

    private static byte[] Key(byte fill = 7) => Enumerable.Repeat(fill, 32).ToArray();

    [Fact]
    public void B64Url_RoundTrip_NoPadding()
    {
        var text = B64Url.Encode([0xfb, 0xff]);
        Assert.Equal("-_8", text);
        Assert.Equal(new byte[] { 0xfb, 0xff }, B64Url.Decode(text));
        Assert.False(B64Url.TryDecode("a$b", out _));
    }

    [Fact]
    public void Derivations_AreDeterministic()
    {
        var secret = Key();
        Assert.Equal(RoomCrypto.LinkAuth(secret), RoomCrypto.LinkAuth(secret));
        var a = RoomCrypto.PasswordAuth("pw", Room);
        Assert.Equal(a, RoomCrypto.PasswordAuth("pw", Room));
        Assert.NotEqual(a, RoomCrypto.PasswordKey("pw", Room));
    }

    [Fact]
    public void Derivations_DependOnRoomId()
    {
        Assert.NotEqual(RoomCrypto.PasswordAuth("pw", Room), RoomCrypto.PasswordAuth("pw", OtherRoom));
    }

    [Fact]
    public void RoomKey_NeedsBothFactors()
    {
        var baseKey = RoomCrypto.RoomKey(Key(1), Key(2));
        Assert.NotEqual(baseKey, RoomCrypto.RoomKey(Key(3), Key(2)));
        Assert.NotEqual(baseKey, RoomCrypto.RoomKey(Key(1), Key(3)));
        Assert.Equal(baseKey, RoomCrypto.RoomKey(Key(1), Key(2)));
        Assert.Throws<ArgumentException>(() => RoomCrypto.RoomKey(new byte[31], Key()));
        Assert.Throws<ArgumentException>(() => RoomCrypto.RoomKey(Key(), new byte[33]));
    }

    [Fact]
    public void Verifier_IsB64UrlSha256()
    {
        Assert.Equal(43, RoomCrypto.Verifier([1, 2, 3]).Length);
        Assert.Equal(32, RoomCrypto.NewSecret().Length);
    }

    [Fact]
    public void Envelope_RoundTrip()
    {
        var plain = "héllo"u8.ToArray();
        var content = Envelope.Seal(Key(), Room, "alice", plain);
        Assert.StartsWith("dwa1.", content);
        Assert.True(Envelope.TryOpen(Key(), Room, "alice", content, out var opened));
        Assert.Equal(plain, opened);
    }

    [Fact]
    public void Envelope_WrongSender_Fails() =>
        Assert.False(Envelope.TryOpen(Key(), Room, "bob", Envelope.Seal(Key(), Room, "alice", [1]), out _));

    [Fact]
    public void Envelope_WrongRoom_Fails() =>
        Assert.False(Envelope.TryOpen(Key(), OtherRoom, "alice", Envelope.Seal(Key(), Room, "alice", [1]), out _));

    [Fact]
    public void Envelope_WrongKey_Fails() =>
        Assert.False(Envelope.TryOpen(Key(8), Room, "alice", Envelope.Seal(Key(), Room, "alice", [1]), out _));

    [Fact]
    public void Envelope_Tampered_Fails()
    {
        var content = Envelope.Seal(Key(), Room, "alice", [1, 2, 3]);
        var i = content.Length - 3;
        var flipped = content[..i] + (content[i] == 'A' ? 'B' : 'A') + content[(i + 1)..];
        Assert.False(Envelope.TryOpen(Key(), Room, "alice", flipped, out _));
        Assert.False(Envelope.TryOpen(Key(), Room, "alice", "xxx" + content[3..], out _));
        Assert.False(Envelope.TryOpen(Key(), Room, "alice", "dwa1.!!!", out _));
        Assert.False(Envelope.TryOpen(Key(), Room, "alice", "dwa1.AAAA", out _));
    }

    [Fact]
    public void Envelope_TooLarge_Throws() =>
        Assert.Throws<ArgumentException>(() => Envelope.Seal(Key(), Room, "alice", new byte[49_153]));

    [Fact]
    public void Envelope_MaxSize_FitsDotwireLimit()
    {
        var content = Envelope.Seal(Key(), Room, "alice", new byte[Envelope.MaxPlaintextBytes]);
        Assert.True(content.Length <= 65_536);
    }

    [Fact]
    public void InviteLink_RoundTrip()
    {
        var link = new InviteLink(new Uri("https://dwa.example.com/"), Room, Key(9));
        var text = link.ToString();
        Assert.Equal($"https://dwa.example.com/join/{Room:D}#{B64Url.Encode(Key(9))}", text);
        Assert.True(InviteLink.TryParse("  " + text + "\n", out var parsed));
        Assert.Equal(link.Server, parsed!.Server);
        Assert.Equal(Room, parsed.RoomId);
        Assert.Equal(link.Secret, parsed.Secret);
    }

    [Fact]
    public void InviteLink_RejectsHttpNonLocal() =>
        Assert.False(InviteLink.TryParse($"http://dwa.example.com/join/{Room:D}#{B64Url.Encode(Key())}", out _));

    [Fact]
    public void InviteLink_RejectsShortSecret()
    {
        Assert.False(InviteLink.TryParse($"https://dwa.example.com/join/{Room:D}#{B64Url.Encode(new byte[16])}", out _));
        Assert.False(InviteLink.TryParse($"https://dwa.example.com/join/{Room:D}", out _));
        Assert.False(InviteLink.TryParse($"https://dwa.example.com/other/{Room:D}#{B64Url.Encode(Key())}", out _));
        Assert.False(InviteLink.TryParse("garbage", out _));
    }

    [Fact]
    public void InviteLink_AcceptsLocalhostHttp()
    {
        Assert.True(InviteLink.TryParse($"http://localhost:5000/join/{Room:D}#{B64Url.Encode(Key())}", out var a));
        Assert.Equal("http://localhost:5000/", a!.Server.ToString());
        Assert.True(InviteLink.TryParse($"http://127.0.0.1/join/{Room:D}#{B64Url.Encode(Key())}", out _));
    }

    [Fact]
    public void Pbkdf2_TakesUnderTwoSeconds()
    {
        var sw = Stopwatch.StartNew();
        RoomCrypto.PasswordAuth("correct horse", Room);
        sw.Stop();
        output.WriteLine($"PBKDF2 600k: {sw.ElapsedMilliseconds} ms");
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2));
    }
}
