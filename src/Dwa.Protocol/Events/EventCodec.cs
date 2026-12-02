using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Dwa.Protocol.Events;

public enum DecodeError { None, Malformed, UnknownVersion, UnknownType, Invalid }

public readonly record struct DecodeResult(RoomEvent? Event, DecodeError Error);

public static partial class EventCodec
{
    public static byte[] Encode(RoomEvent e) =>
        JsonSerializer.SerializeToUtf8Bytes(e, ProtocolJson.Default.RoomEvent);

    public static DecodeResult Decode(ReadOnlySpan<byte> json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json.ToArray());
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("v", out var v) || v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out var version)
                || !root.TryGetProperty("t", out var t) || t.ValueKind != JsonValueKind.String)
                return new(null, DecodeError.Malformed);
            if (version != 1) return new(null, DecodeError.UnknownVersion);
            if (!Known.Contains(t.GetString()!)) return new(null, DecodeError.UnknownType);
            var e = JsonSerializer.Deserialize(root, ProtocolJson.Default.RoomEvent);
            return e is not null && Validate(e) ? new(e, DecodeError.None) : new(null, DecodeError.Invalid);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return new(null, DecodeError.Malformed);
        }
    }

    private static readonly HashSet<string> Known =
    [
        EventTypes.Brief, EventTypes.Config, EventTypes.Lane, EventTypes.TaskAdd, EventTypes.TaskEdit,
        EventTypes.TaskApprove, EventTypes.TaskDrop, EventTypes.TaskClaim, EventTypes.TaskRelease,
        EventTypes.TaskDone, EventTypes.Claim, EventTypes.Release, EventTypes.Merged, EventTypes.Note,
        EventTypes.Pause, EventTypes.Resume,
    ];

    [GeneratedRegex("\\A[A-Za-z0-9-]{1,32}\\z")]
    private static partial Regex TaskIdRx();

    [GeneratedRegex("\\A[0-9a-fA-F]{1,64}\\z")]
    private static partial Regex ShaRx();

    [GeneratedRegex("\\A(\\*|[a-z0-9-]{1,24}(/[1-9][0-9]{0,8})?)\\z")]
    private static partial Regex TargetRx();

    private static bool Has(string? s) => !string.IsNullOrEmpty(s);

    private static bool Cap(string? s, int max) => s is null || Encoding.UTF8.GetByteCount(s) <= max;

    private static bool List(string[]? a, int maxCount, Func<string, bool> item) =>
        a is null || (a.Length <= maxCount && a.All(x => Has(x) && item(x)));

    private static bool TaskId(string s) => TaskIdRx().IsMatch(s);

    private static bool Validate(RoomEvent e)
    {
        if (!Guid.TryParseExact(e.Id, "D", out _)) return false;
        if (!B64Url.TryDecode(e.Sid, out var sid) || sid.Length != 16) return false;
        if (!(Cap(e.Text, 8000) && Cap(e.Detail, 8000) && Cap(e.Title, 200) && Cap(e.Summary, 2000)
              && Cap(e.Reason, 500) && Cap(e.Lane, 64) && Cap(e.Desc, 500) && Cap(e.To, 64)
              && Cap(e.Branch, 255) && Cap(e.Check, 1000) && Cap(e.Base, 255)
              && Cap(e.RequestedBy, 64) && (e.TaskId is null || TaskId(e.TaskId))
              && (e.Sha is null || ShaRx().IsMatch(e.Sha))
              && (e.Target is null || TargetRx().IsMatch(e.Target))
              && (e.Prio is null or >= 1 and <= 3)
              && (e.Mode is null or "agent-merge" or "pr" or "trunk")
              && List(e.Deps, 20, TaskId) && List(e.TaskIds, 200, TaskId)
              && List(e.Paths, 50, p => Cap(p, 512)) && List(e.Files, 500, p => Cap(p, 512))))
            return false;

        return e.T switch
        {
            EventTypes.Brief or EventTypes.Note => Has(e.Text),
            EventTypes.Config => e.Base is not null || e.Check is not null || e.Mode is not null
                                 || e.AutoApproveRequests is not null,
            EventTypes.Lane => Has(e.Lane),
            EventTypes.TaskAdd => Has(e.TaskId) && Has(e.Title) && Has(e.Lane) && e.Prio is not null,
            EventTypes.TaskEdit => Has(e.TaskId) && (e.Title is not null || e.Detail is not null
                                   || e.Lane is not null || e.Prio is not null || e.Deps is not null),
            EventTypes.TaskApprove => e.TaskIds is { Length: > 0 },
            EventTypes.TaskDrop or EventTypes.TaskRelease => Has(e.TaskId) && Has(e.Reason),
            EventTypes.TaskClaim => Has(e.TaskId),
            EventTypes.TaskDone => Has(e.TaskId) && Has(e.Summary),
            EventTypes.Claim or EventTypes.Release => e.Paths is { Length: > 0 },
            EventTypes.Merged => Has(e.Sha) && Has(e.Branch) && e.Files is not null,
            EventTypes.Pause => Has(e.Target),
            EventTypes.Resume => Has(e.Target) && e.Until is null,
            _ => false,
        };
    }
}
