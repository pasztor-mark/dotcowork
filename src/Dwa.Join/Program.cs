using System.Net;
using Dotwire.Host;
using Dwa.Join;

if (args.Contains("--healthcheck"))
{
    var config = new ConfigurationBuilder().AddEnvironmentVariables().Build();
    var path = config["Dwa:DataPath"] is { Length: > 0 } p ? p : new JoinOptions().DataPath;
    try
    {
        var probe = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, $".healthcheck-{Environment.ProcessId}");
        File.WriteAllText(probe, "ok");
        File.Delete(probe);
        return 0;
    }
    catch (Exception)
    {
        return 1;
    }
}

const int MaxBody = 16384;

var builder = WebApplication.CreateSlimBuilder(args);
builder.WebHost.ConfigureKestrel(o =>
{
    o.Limits.MaxRequestBodySize = MaxBody;
    o.Listen(IPAddress.Any, 8081);
});
builder.Logging.AddFilter("Microsoft", LogLevel.Warning);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton(sp => JoinOptions.Load(sp.GetRequiredService<IConfiguration>()));
builder.Services.AddSingleton(sp => new StateStore(sp.GetRequiredService<JoinOptions>().DataPath));
builder.Services.AddSingleton<Lockout>();
builder.Services.AddSingleton(sp => new Leases(sp.GetRequiredService<TimeProvider>(), TimeSpan.FromMinutes(sp.GetRequiredService<JoinOptions>().LeaseMinutes)));
builder.Services.AddSingleton<IDotwireRooms>(sp =>
{
    var o = sp.GetRequiredService<JoinOptions>();
    var host = new DotwireHostOptions { BaseUrl = new Uri(o.DotwireUrl), Issuer = o.Issuer, KeyId = o.KeyId, PrivateKeyPem = o.PrivateKeyPem };
    var client = new DotwireHostClient(new HttpClient { BaseAddress = host.BaseUrl }, new DotwireTokenSigner(host), host);
    return new DotwireRooms(client, sp.GetRequiredService<TimeProvider>(), TimeSpan.FromMinutes(o.TokenTtlMinutes));
});

var app = builder.Build();
app.Services.GetRequiredService<JoinOptions>();
app.Services.GetRequiredService<StateStore>();
app.Services.GetRequiredService<IDotwireRooms>();

var log = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("dwa-join");
app.Use(async (ctx, next) =>
{
    await next();
    var route = ctx.GetEndpoint() is RouteEndpoint re ? re.RoutePattern.RawText : "-";
    log.LogInformation("{Method} {Route} {Status}", ctx.Request.Method, route, ctx.Response.StatusCode);
});
app.Use(async (ctx, next) =>
{
    if (ctx.Request.ContentLength > MaxBody)
    {
        ctx.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
        return;
    }
    try
    {
        await next();
    }
    catch (BadHttpRequestException ex) when (!ctx.Response.HasStarted)
    {
        ctx.Response.StatusCode = ex.StatusCode;
    }
});
app.MapJoin();
app.Run();
return 0;

public partial class Program;
