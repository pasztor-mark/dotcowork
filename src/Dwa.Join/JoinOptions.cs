using Dwa.Protocol;

namespace Dwa.Join;

public sealed class JoinOptions
{
    public string OperatorKey { get; set; } = "";
    public string DataPath { get; set; } = "/data/state.json";
    public string DotwireUrl { get; set; } = "";
    public string Issuer { get; set; } = "dwa-join";
    public string KeyId { get; set; } = "dwa";
    public string PrivateKeyPem { get; set; } = "";
    public int TokenTtlMinutes { get; set; } = 15;
    public int LeaseMinutes { get; set; } = 20;

    public static JoinOptions Load(IConfiguration config)
    {
        var o = new JoinOptions();
        o.OperatorKey = Get(config, nameof(OperatorKey)) ?? o.OperatorKey;
        o.DataPath = Get(config, nameof(DataPath)) ?? o.DataPath;
        o.DotwireUrl = Get(config, nameof(DotwireUrl)) ?? o.DotwireUrl;
        o.Issuer = Get(config, nameof(Issuer)) ?? o.Issuer;
        o.KeyId = Get(config, nameof(KeyId)) ?? o.KeyId;
        o.PrivateKeyPem = Get(config, nameof(PrivateKeyPem)) ?? o.PrivateKeyPem;
        o.TokenTtlMinutes = GetInt(config, nameof(TokenTtlMinutes)) ?? o.TokenTtlMinutes;
        o.LeaseMinutes = GetInt(config, nameof(LeaseMinutes)) ?? o.LeaseMinutes;
        o.Validate();
        return o;
    }

    public void Validate()
    {
        if (!B64Url.TryDecode(OperatorKey, out var key) || key.Length < 32)
            throw new InvalidOperationException("Dwa:OperatorKey must be base64url and decode to at least 32 bytes.");
        if (string.IsNullOrWhiteSpace(PrivateKeyPem))
            throw new InvalidOperationException("Dwa:PrivateKeyPem is required.");
        if (!Uri.TryCreate(DotwireUrl, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https"))
            throw new InvalidOperationException("Dwa:DotwireUrl must be an absolute http(s) URL.");
    }

    private static string? Get(IConfiguration config, string name)
    {
        var v = config["Dwa:" + name];
        return string.IsNullOrEmpty(v) ? null : v;
    }

    private static int? GetInt(IConfiguration config, string name) =>
        int.TryParse(Get(config, name), out var n) && n > 0 ? n : null;
}
