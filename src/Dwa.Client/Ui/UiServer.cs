using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading.Channels;
using Dwa.Client.Engine;
using Dwa.Client.Net;
using Dwa.Protocol;
using Dwa.Protocol.Crypto;
using Dwa.Protocol.Events;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Dwa.Client.Ui;

internal sealed class UiServer : IAsyncDisposable
{
    public delegate Task<IRoomSession> JoinAndStart(InviteLink link, string password, string name, CancellationToken ct);

    internal const string Csp =
        "default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self'; font-src 'self'; connect-src 'self'; form-action 'self'; frame-ancestors 'none'; base-uri 'none'; require-trusted-types-for 'script'";

    private const int MaxBodyBytes = 128 * 1024;
    private const int MaxIdLength = 128;
    private static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan KeepAlive = TimeSpan.FromSeconds(15);

    private readonly WebApplication _app;
    private readonly JoinAndStart? _join;
    private readonly TimeProvider _time;
    private readonly byte[] _token;
    private string _host = "";
    private string _origin = "";
    private readonly ConcurrentDictionary<Channel<bool>, byte> _subscribers = new();
    private readonly Dictionary<string, (byte[] Body, string Type)> _assets = LoadAssets();
    private IRoomSession? _session;
    private int _joining;

    private UiServer(WebApplication app, IRoomSession? session, JoinAndStart? join, TimeProvider time, string token)
    {
        _app = app;
        _join = join;
        _time = time;
        Token = token;
        _token = Encoding.UTF8.GetBytes(token);
        if (session is not null) Attach(session);
    }

    public string Token { get; }

    public int Port { get; private set; }

    public IRoomSession? Session => Volatile.Read(ref _session);

    public string Url => $"http://127.0.0.1:{Port}/#t={Token}";

    public static async Task<UiServer> StartAsync(IRoomSession? session, JoinAndStart? join, TimeProvider? time, CancellationToken ct)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o =>
        {
            o.Listen(IPAddress.Loopback, 0);
            o.AddServerHeader = false;
            o.Limits.MaxRequestBodySize = MaxBodyBytes;
        });
        var app = builder.Build();
        var server = new UiServer(app, session, join, time ?? TimeProvider.System, B64Url.Encode(RandomNumberGenerator.GetBytes(32)));
        app.Run(server.HandleAsync);
        await app.StartAsync(ct);
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        server.Port = new Uri(address).Port;
        server._host = $"127.0.0.1:{server.Port}";
        server._origin = $"http://{server._host}";
        return server;
    }

    public async ValueTask DisposeAsync()
    {
        if (Volatile.Read(ref _session) is { } s) s.Changed -= Notify;
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    private static Dictionary<string, (byte[], string)> LoadAssets()
    {
        var asm = typeof(UiServer).Assembly;
        var assets = new Dictionary<string, (byte[], string)>(StringComparer.Ordinal);
        foreach (var name in asm.GetManifestResourceNames())
        {
            if (!name.StartsWith("ui/", StringComparison.Ordinal)) continue;
            using var stream = asm.GetManifestResourceStream(name)!;
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            var path = name["ui/".Length..].Replace('\\', '/');
            assets[path] = (ms.ToArray(), ContentType(path));
        }
        return assets;
    }

    private static string ContentType(string path) => Path.GetExtension(path) switch
    {
        ".html" => "text/html; charset=utf-8",
        ".js" or ".mjs" => "text/javascript; charset=utf-8",
        ".css" => "text/css; charset=utf-8",
        ".woff2" => "font/woff2",
        ".txt" => "text/plain; charset=utf-8",
        _ => "application/octet-stream",
    };

    private void Attach(IRoomSession session)
    {
        Volatile.Write(ref _session, session);
        session.Changed += Notify;
        Notify();
    }

    private void Notify()
    {
        foreach (var ch in _subscribers.Keys) ch.Writer.TryWrite(true);
    }

    private async Task HandleAsync(HttpContext ctx)
    {
        var res = ctx.Response;
        res.Headers.ContentSecurityPolicy = Csp;
        res.Headers.XContentTypeOptions = "nosniff";
        res.Headers["Referrer-Policy"] = "no-referrer";
        res.Headers.CacheControl = "no-store";
        var req = ctx.Request;
        if (req.Host.Value != _host)
        {
            res.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        var path = req.Path.Value ?? "/";
        if (path == "/api" || path.StartsWith("/api/", StringComparison.Ordinal)) await ApiAsync(ctx, path);
        else await StaticAsync(ctx, path);
    }

    private async Task StaticAsync(HttpContext ctx, string path)
    {
        var res = ctx.Response;
        if (!HttpMethods.IsGet(ctx.Request.Method))
        {
            res.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return;
        }
        var key = path == "/" ? "index.html" : path.TrimStart('/');
        if (!_assets.TryGetValue(key, out var asset))
        {
            res.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        res.ContentType = asset.Type;
        res.ContentLength = asset.Body.Length;
        await res.Body.WriteAsync(asset.Body, ctx.RequestAborted);
    }

    private bool Authorized(HttpContext ctx)
    {
        var req = ctx.Request;
        if (!req.Headers.TryGetValue("X-Dwa-Token", out var given) || given.Count != 1) return false;
        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given[0]!), _token)) return false;
        return HttpMethods.IsGet(req.Method) || (req.Headers.TryGetValue("Origin", out var origin) && origin.Count == 1 && origin[0] == _origin);
    }

    private async Task ApiAsync(HttpContext ctx, string path)
    {
        var res = ctx.Response;
        if (!Authorized(ctx))
        {
            res.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        var get = HttpMethods.IsGet(ctx.Request.Method);
        var post = HttpMethods.IsPost(ctx.Request.Method);
        var known = path is "/api/state" or "/api/events" or "/api/approve" or "/api/drop" or "/api/edit" or "/api/pause" or "/api/resume"
            or "/api/note" or "/api/brief" or "/api/join";
        if (!known)
        {
            await WriteJson(ctx, StatusCodes.Status404NotFound, new ErrorDto("not_found"), UiJson.Default.ErrorDto);
            return;
        }
        if (path is "/api/state" or "/api/events" ? !get : !post)
        {
            await WriteJson(ctx, StatusCodes.Status405MethodNotAllowed, new ErrorDto("method_not_allowed"), UiJson.Default.ErrorDto);
            return;
        }
        try
        {
            switch (path)
            {
                case "/api/state":
                    await WriteJson(ctx, StatusCodes.Status200OK, StateNow(), UiJson.Default.StateDto);
                    return;
                case "/api/events":
                    await StreamAsync(ctx);
                    return;
            }
            UiRequest? body;
            try
            {
                body = await JsonSerializer.DeserializeAsync(ctx.Request.Body, UiJson.Default.UiRequest, ctx.RequestAborted);
            }
            catch (JsonException)
            {
                body = null;
            }
            if (body is null)
            {
                await Bad(ctx, "invalid_json");
                return;
            }
            if (path == "/api/join")
            {
                await JoinAsync(ctx, body);
                return;
            }
            await MutateAsync(ctx, path, body);
        }
        catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested || _app.Lifetime.ApplicationStopping.IsCancellationRequested)
        {
        }
    }

    private StateDto StateNow() => Session is { } s ? UiProjection.Project(s, _time) : UiProjection.Unbound;

    private async Task StreamAsync(HttpContext ctx)
    {
        var res = ctx.Response;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, _app.Lifetime.ApplicationStopping);
        var ct = linked.Token;
        res.ContentType = "text/event-stream";
        var channel = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
        _subscribers[channel] = 0;
        try
        {
            channel.Writer.TryWrite(true);
            while (!ct.IsCancellationRequested)
            {
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
                wait.CancelAfter(KeepAlive);
                var changed = true;
                try
                {
                    await channel.Reader.WaitToReadAsync(wait.Token);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    changed = false;
                }
                if (changed)
                {
                    await Task.Delay(Debounce, ct);
                    channel.Reader.TryRead(out _);
                    await res.Body.WriteAsync("event: state\ndata: "u8.ToArray(), ct);
                    await res.Body.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(StateNow(), UiJson.Default.StateDto), ct);
                    await res.Body.WriteAsync("\n\n"u8.ToArray(), ct);
                }
                else
                {
                    await res.Body.WriteAsync(": keepalive\n\n"u8.ToArray(), ct);
                }
                await res.Body.FlushAsync(ct);
            }
        }
        finally
        {
            _subscribers.TryRemove(channel, out _);
        }
    }

    private static bool Ids(string[]? ids) => ids is { Length: > 0 and <= 200 } && ids.All(i => !string.IsNullOrWhiteSpace(i) && i.Length <= MaxIdLength);

    private static bool Text(string? s) => !string.IsNullOrWhiteSpace(s);

    private static RoomEvent? BuildEvent(string path, UiRequest b) => path switch
    {
        "/api/approve" when Ids(b.TaskIds) => new RoomEvent { T = EventTypes.TaskApprove, TaskIds = b.TaskIds },
        "/api/drop" when Text(b.TaskId) => new RoomEvent { T = EventTypes.TaskDrop, TaskId = b.TaskId, Reason = b.Reason ?? "" },
        "/api/edit" when Text(b.TaskId) && (b.Title is not null || b.Detail is not null || b.Lane is not null || b.Prio is not null || b.Deps is not null)
            && b.Title?.Trim().Length != 0 && b.Lane?.Trim().Length != 0 =>
            new RoomEvent { T = EventTypes.TaskEdit, TaskId = b.TaskId, Title = b.Title, Detail = b.Detail, Lane = b.Lane, Prio = b.Prio, Deps = b.Deps },
        "/api/pause" when Text(b.Target) => new RoomEvent { T = EventTypes.Pause, Target = b.Target },
        "/api/resume" when Text(b.Target) => new RoomEvent { T = EventTypes.Resume, Target = b.Target },
        "/api/note" when Text(b.Text) => new RoomEvent { T = EventTypes.Note, Text = b.Text, To = string.IsNullOrWhiteSpace(b.To) ? null : b.To },
        "/api/brief" when b.Text is not null => new RoomEvent { T = EventTypes.Brief, Text = b.Text },
        _ => null,
    };

    private async Task MutateAsync(HttpContext ctx, string path, UiRequest body)
    {
        if (Session is not { } session)
        {
            await WriteJson(ctx, StatusCodes.Status409Conflict, new ErrorDto("not_bound"), UiJson.Default.ErrorDto);
            return;
        }
        if (BuildEvent(path, body) is not { } e)
        {
            await Bad(ctx, "invalid_request");
            return;
        }
        try
        {
            var seq = await session.PostAsync(e with { Human = true }, ctx.RequestAborted);
            await WriteJson(ctx, StatusCodes.Status200OK, new OkReply(true, seq), UiJson.Default.OkReply);
        }
        catch (ArgumentException)
        {
            await Bad(ctx, "too_large");
        }
        catch (Exception ex) when (ex is HttpRequestException or DotwireException or IOException)
        {
            await WriteJson(ctx, StatusCodes.Status502BadGateway, new ErrorDto("post_failed"), UiJson.Default.ErrorDto);
        }
    }

    private async Task JoinAsync(HttpContext ctx, UiRequest body)
    {
        if (Session is not null || _join is null || Interlocked.CompareExchange(ref _joining, 1, 0) != 0)
        {
            await WriteJson(ctx, StatusCodes.Status409Conflict, new ErrorDto("already_bound"), UiJson.Default.ErrorDto);
            return;
        }
        try
        {
            if (Session is not null)
            {
                await WriteJson(ctx, StatusCodes.Status409Conflict, new ErrorDto("already_bound"), UiJson.Default.ErrorDto);
                return;
            }
            if (!Text(body.Link) || !Text(body.Password) || !Text(body.Name) || !InviteLink.TryParse(body.Link!, out var link))
            {
                await Bad(ctx, "invalid_request");
                return;
            }
            var session = await _join(link!, body.Password!, body.Name!.Trim(), ctx.RequestAborted);
            Attach(session);
            await WriteJson(ctx, StatusCodes.Status200OK, new OkReply(true, null), UiJson.Default.OkReply);
        }
        catch (JoinException ex)
        {
            await WriteJson(ctx, ex.Status is >= 400 and < 500 ? ex.Status : StatusCodes.Status502BadGateway, new ErrorDto(ex.Kind), UiJson.Default.ErrorDto);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException or TaskCanceledException)
        {
            await WriteJson(ctx, StatusCodes.Status502BadGateway, new ErrorDto("unreachable"), UiJson.Default.ErrorDto);
        }
        finally
        {
            Volatile.Write(ref _joining, 0);
        }
    }

    private static Task Bad(HttpContext ctx, string error) =>
        WriteJson(ctx, StatusCodes.Status400BadRequest, new ErrorDto(error), UiJson.Default.ErrorDto);

    private static async Task WriteJson<T>(HttpContext ctx, int status, T value, JsonTypeInfo<T> info)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, info);
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/json; charset=utf-8";
        ctx.Response.ContentLength = bytes.Length;
        await ctx.Response.Body.WriteAsync(bytes, ctx.RequestAborted);
    }
}
