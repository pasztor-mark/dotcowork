using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dwa.Protocol;
using Dwa.Protocol.Crypto;
using Microsoft.AspNetCore.Mvc;

namespace Dwa.Join;

public static class Endpoints
{
    private static readonly HashSet<string> Reserved = ["system", "bot", "host-admin", "host-auditor", "dotwire"];

    public static void MapJoin(this WebApplication app)
    {
        app.MapPost("/v1/rooms", CreateRoom);
        app.MapGet("/v1/rooms", ListRooms);
        app.MapDelete("/v1/rooms/{id:guid}", CloseRoom);
        app.MapDelete("/v1/rooms/{id:guid}/members/{name}", RemoveMember);
        app.MapPost("/v1/rooms/{id:guid}/join", JoinRoom);
        app.MapPost("/v1/rooms/{id:guid}/sessions", CreateSession);
        app.MapPost("/v1/rooms/{id:guid}/sessions/{slot:int:min(1)}/refresh", RefreshSession);
        app.MapDelete("/v1/rooms/{id:guid}/sessions/{slot:int:min(1)}", EndSession);
        app.MapFallback(() => Results.NotFound());
    }

    private static IResult Error(int status, string error) => Results.Json(new ErrorBody(error), JoinJson.Default.ErrorBody, statusCode: status);

    private static bool IsOperator(HttpContext ctx, JoinOptions options)
    {
        var header = ctx.Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return false;
        var presented = SHA256.HashData(Encoding.UTF8.GetBytes(header["Bearer ".Length..].Trim()));
        var configured = SHA256.HashData(Encoding.UTF8.GetBytes(options.OperatorKey));
        return CryptographicOperations.FixedTimeEquals(presented, configured);
    }

    private static bool ValidVerifier(string? v) => v is not null && B64Url.TryDecode(v, out var b) && b.Length == 32;

    private static bool ValidName(string name)
    {
        if (name.Length is < 1 or > 24 || Reserved.Contains(name)) return false;
        foreach (var c in name)
            if (!(c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-')) return false;
        return true;
    }

    private static bool VerifierEquals(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    private static string ClientIp(HttpContext ctx)
    {
        var xff = ctx.Request.Headers["X-Forwarded-For"].ToString();
        if (xff.Length > 0)
        {
            var last = xff[(xff.LastIndexOf(',') + 1)..].Trim();
            if (last.Length > 0) return last;
        }
        return ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
    }

    private static async Task<T?> ReadBody<T>(HttpContext ctx, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> info) where T : class
    {
        try
        {
            return await JsonSerializer.DeserializeAsync(ctx.Request.Body, info);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task<IResult> CreateRoom(HttpContext ctx, [FromServices] JoinOptions options, [FromServices] StateStore store, [FromServices] TimeProvider time)
    {
        if (!IsOperator(ctx, options)) return Error(401, "unauthorized");
        var req = await ReadBody(ctx, JoinJson.Default.CreateRoomRequest);
        if (req is null || req.RoomId == Guid.Empty || string.IsNullOrWhiteSpace(req.Name) || req.Name.Length > 100
            || !ValidVerifier(req.LinkVerifier) || !ValidVerifier(req.PwVerifier))
            return Error(400, "invalid");

        var created = await store.WriteAsync(s =>
        {
            if (s.Rooms.Any(r => r.RoomId == req.RoomId)) return false;
            s.Rooms.Add(new RoomRecord
            {
                RoomId = req.RoomId,
                Name = req.Name,
                LinkVerifier = req.LinkVerifier!,
                PwVerifier = req.PwVerifier!,
                CreatedAt = time.GetUtcNow(),
            });
            return true;
        });
        return created
            ? Results.Json(new RoomCreated(req.RoomId), JoinJson.Default.RoomCreated, statusCode: 201)
            : Error(409, "room_exists");
    }

    private static IResult ListRooms(HttpContext ctx, [FromServices] JoinOptions options, [FromServices] StateStore store)
    {
        if (!IsOperator(ctx, options)) return Error(401, "unauthorized");
        var rows = store.Read().Rooms
            .OrderBy(r => r.CreatedAt)
            .Select(r => new RoomSummary(r.RoomId, r.Name, r.CreatedAt, r.Closed, r.Members.Select(m => m.Name).ToList()))
            .ToList();
        return Results.Json(rows, JoinJson.Default.ListRoomSummary);
    }

    private static async Task<IResult> CloseRoom(HttpContext ctx, Guid id, [FromServices] JoinOptions options, [FromServices] StateStore store,
        [FromServices] IDotwireRooms dotwire, [FromServices] ILoggerFactory logs)
    {
        if (!IsOperator(ctx, options)) return Error(401, "unauthorized");
        var found = await store.WriteAsync(s =>
        {
            var room = s.Rooms.FirstOrDefault(r => r.RoomId == id);
            if (room is null) return false;
            room.Closed = true;
            return true;
        });
        if (!found) return Error(404, "not_found");
        await RemoveDotwireMembers(dotwire, logs, id, _ => true, ctx.RequestAborted);
        return Results.NoContent();
    }

    private static async Task<IResult> RemoveMember(HttpContext ctx, Guid id, string name, [FromServices] JoinOptions options, [FromServices] StateStore store,
        [FromServices] IDotwireRooms dotwire, [FromServices] ILoggerFactory logs)
    {
        if (!IsOperator(ctx, options)) return Error(401, "unauthorized");
        var removed = await store.WriteAsync(s =>
            s.Rooms.FirstOrDefault(r => r.RoomId == id)?.Members.RemoveAll(m => m.Name == name) > 0);
        if (!removed) return Error(404, "not_found");
        await RemoveDotwireMembers(dotwire, logs, id, u => u.StartsWith(name + "/", StringComparison.Ordinal), ctx.RequestAborted);
        return Results.NoContent();
    }

    private static async Task RemoveDotwireMembers(IDotwireRooms dotwire, ILoggerFactory logs, Guid room, Func<string, bool> match, CancellationToken ct)
    {
        var failed = 0;
        var members = await Retry(() => dotwire.MembersAsync(room, ct));
        if (members is null) failed++;
        foreach (var user in members?.Where(match) ?? [])
            if (!await Retry(async () => { await dotwire.RemoveMemberAsync(room, user, ct); return true; })) failed++;
        if (failed > 0) logs.CreateLogger("dwa-join").LogWarning("dotwire member removal incomplete: {Failed} failed", failed);
    }

    private static async Task<T?> Retry<T>(Func<Task<T>> op)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await op();
            }
            catch (Exception) when (attempt == 0)
            {
            }
            catch (Exception)
            {
                return default;
            }
        }
    }

    private static async Task<(IResult? Error, SessionRequest Req)> Member(HttpContext ctx, Guid id, StateStore store, bool requireLease = false)
    {
        var req = await ReadBody(ctx, JoinJson.Default.SessionRequest);
        if (req?.Name is null || req.MemberSecret is null || (requireLease && string.IsNullOrEmpty(req.LeaseId)))
            return (Error(400, "invalid"), new SessionRequest());
        var room = store.Read().Rooms.FirstOrDefault(r => r.RoomId == id);
        if (room is null || room.Closed) return (Error(404, "not_found"), req);
        var member = room.Members.FirstOrDefault(m => m.Name == req.Name);
        if (member is null || !B64Url.TryDecode(req.MemberSecret, out var secret)
            || !VerifierEquals(RoomCrypto.Verifier(secret), member.SecretVerifier))
            return (Error(401, "unauthorized"), req);
        return (null, req);
    }

    private static async Task<IResult> CreateSession(HttpContext ctx, Guid id, [FromServices] StateStore store, [FromServices] Leases leases,
        [FromServices] IDotwireRooms dotwire, [FromServices] ILoggerFactory logs)
    {
        var (error, req) = await Member(ctx, id, store);
        if (error is not null) return error;
        var leaseId = B64Url.Encode(RandomNumberGenerator.GetBytes(16));
        var slot = leases.Acquire(id, req.Name!, leaseId);
        var senderId = $"{req.Name}/{slot}";
        try
        {
            await dotwire.AddMemberAsync(id, senderId, ctx.RequestAborted);
            var (token, expiresAt) = dotwire.MintMemberToken(senderId);
            return Results.Json(new SessionCreated(slot, senderId, token, expiresAt, leaseId), JoinJson.Default.SessionCreated);
        }
        catch (Exception ex)
        {
            leases.Release(id, req.Name!, slot, leaseId);
            logs.CreateLogger("dwa-join").LogWarning("dotwire unavailable: {Type}", ex.GetType().Name);
            return Error(503, "dotwire_unavailable");
        }
    }

    private static async Task<IResult> RefreshSession(HttpContext ctx, Guid id, int slot, [FromServices] StateStore store, [FromServices] Leases leases,
        [FromServices] IDotwireRooms dotwire, [FromServices] ILoggerFactory logs)
    {
        var (error, req) = await Member(ctx, id, store, requireLease: true);
        if (error is not null) return error;
        if (!leases.Renew(id, req.Name!, slot, req.LeaseId)) return Error(409, "slot_taken");
        var senderId = $"{req.Name}/{slot}";
        try
        {
            await dotwire.AddMemberAsync(id, senderId, ctx.RequestAborted);
            var (token, expiresAt) = dotwire.MintMemberToken(senderId);
            return Results.Json(new TokenResult(token, expiresAt), JoinJson.Default.TokenResult);
        }
        catch (Exception ex)
        {
            logs.CreateLogger("dwa-join").LogWarning("dotwire unavailable: {Type}", ex.GetType().Name);
            return Error(503, "dotwire_unavailable");
        }
    }

    private static async Task<IResult> EndSession(HttpContext ctx, Guid id, int slot, [FromServices] StateStore store, [FromServices] Leases leases)
    {
        var (error, req) = await Member(ctx, id, store, requireLease: true);
        if (error is not null) return error;
        leases.Release(id, req.Name!, slot, req.LeaseId);
        return Results.NoContent();
    }

    private static async Task<IResult> JoinRoom(HttpContext ctx, Guid id, [FromServices] StateStore store, [FromServices] Lockout lockout, [FromServices] TimeProvider time)
    {
        var ip = ClientIp(ctx);
        var req = await ReadBody(ctx, JoinJson.Default.JoinRequest);
        if (req is null || req.LinkAuth is null || req.PwAuth is null || req.Name is null
            || !B64Url.TryDecode(req.LinkAuth, out var linkAuth) || !B64Url.TryDecode(req.PwAuth, out var pwAuth))
            return Error(400, "invalid");

        var room = store.Read().Rooms.FirstOrDefault(r => r.RoomId == id);
        if (room is null || room.Closed)
        {
            lockout.Fail(null, ip);
            return Error(404, "not_found");
        }
        if (!VerifierEquals(RoomCrypto.Verifier(linkAuth), room.LinkVerifier))
        {
            lockout.Fail(null, ip);
            return Error(404, "not_found");
        }
        if (lockout.IsLocked(id, ip, out var retryAfter))
        {
            ctx.Response.Headers.RetryAfter = ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString();
            return Error(429, "locked");
        }
        if (!VerifierEquals(RoomCrypto.Verifier(pwAuth), room.PwVerifier))
        {
            lockout.Fail(id, ip);
            return Error(401, "bad_password");
        }
        if (!ValidName(req.Name)) return Error(400, "invalid_name");

        var secret = RoomCrypto.NewSecret();
        var verifier = RoomCrypto.Verifier(secret);
        var outcome = await store.WriteAsync(s =>
        {
            var current = s.Rooms.FirstOrDefault(r => r.RoomId == id);
            if (current is null || current.Closed) return 404;
            if (current.Members.Any(m => m.Name == req.Name)) return 409;
            current.Members.Add(new MemberRecord { Name = req.Name, SecretVerifier = verifier, JoinedAt = time.GetUtcNow() });
            return 200;
        });
        return outcome switch
        {
            200 => Results.Json(new JoinResult(B64Url.Encode(secret), room.Name), JoinJson.Default.JoinResult),
            409 => Error(409, "name_taken"),
            _ => Error(404, "not_found"),
        };
    }
}
