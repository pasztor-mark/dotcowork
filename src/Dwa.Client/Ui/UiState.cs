using System.Text.Json.Serialization;
using Dwa.Client.Engine;
using Dwa.Protocol.Fold;

namespace Dwa.Client.Ui;

internal sealed record SelfDto(string Sender, string Sid);

internal sealed record ConfigDto(string Base, string Check, string Mode, bool AutoApproveRequests);

internal sealed record LaneDto(string Person, string Lane, string? Desc);

internal sealed record TaskDto(string Id, string Title, string Detail, string Lane, int Prio, string[] Deps, string? RequestedBy, string Status,
    string? Holder, int ReleaseCount, string AddedBy, bool AutoApproved);

internal sealed record ClaimDto(string Pattern, string Holder, string? TaskId, long Seq, bool Stale);

internal sealed record FeedDto(long Seq, DateTimeOffset Time, string Sender, string Type, string Summary, string? Text, string? To, bool Human);

internal sealed record MergeDto(string Sha, string Branch, string Sender, string? TaskId, string[] Files, long Seq);

internal sealed record TakeoverDto(long Seq, string Victim, string By, string Pattern);

internal sealed record PauseDto(string Target, string By, string? Reason, DateTimeOffset? Until);

internal sealed record SessionDto(string Sender, bool Present, DateTimeOffset? AbsentSince, PauseDto? Paused);

internal sealed record PersonDto(string Person, string? Lane, List<SessionDto> Sessions);

internal sealed class StateDto
{
    public bool Bound { get; init; }
    public string? RoomName { get; init; }
    public bool Revoked { get; init; }
    public SelfDto? Self { get; init; }
    public string? Brief { get; init; }
    public ConfigDto? Config { get; init; }
    public List<LaneDto> Lanes { get; init; } = [];
    public List<TaskDto> Tasks { get; init; } = [];
    public List<ClaimDto> Claims { get; init; } = [];
    public List<FeedDto> Feed { get; init; } = [];
    public List<MergeDto> Merges { get; init; } = [];
    public List<TakeoverDto> Takeovers { get; init; } = [];
    public List<PauseDto> Pauses { get; init; } = [];
    public List<PersonDto> People { get; init; } = [];
    public int Unreadable { get; init; }
    public int Unknown { get; init; }
}

internal sealed record OkReply(bool Ok, long? Seq);

internal sealed record ErrorDto(string Error);

internal sealed record UiRequest(
    string[]? TaskIds, string? TaskId, string? Reason, string? Title, string? Detail, string? Lane, int? Prio, string[]? Deps,
    string? Target, string? Text, string? To, string? Link, string? Password, string? Name);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(StateDto))]
[JsonSerializable(typeof(OkReply))]
[JsonSerializable(typeof(ErrorDto))]
[JsonSerializable(typeof(UiRequest))]
internal sealed partial class UiJson : JsonSerializerContext;

internal static class UiProjection
{
    private const int FeedLimit = 200;
    private const int MergeLimit = 50;
    private static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(15);

    public static StateDto Unbound { get; } = new() { Bound = false };

    public static StateDto Project(IRoomSession session, TimeProvider time)
    {
        lock (session.SyncRoot)
        {
            var st = session.State;
            var now = time.GetUtcNow();
            var absent = session.AbsentSince;

            DateTimeOffset? AbsentOf(string sender) => absent.TryGetValue(sender, out var v) ? v : null;
            PauseDto Detail(string target, string by)
            {
                st.PauseDetails.TryGetValue(target, out var d);
                return new PauseDto(target, by, d.Reason, d.Until);
            }

            var feed = st.Feed.Count > FeedLimit ? st.Feed.GetRange(st.Feed.Count - FeedLimit, FeedLimit) : st.Feed;
            var notes = st.Notes.ToDictionary(n => n.Seq);
            var senders = new HashSet<string>(StringComparer.Ordinal) { session.Self.Sender };
            senders.UnionWith(absent.Keys);
            senders.UnionWith(st.Claims.Select(c => c.Holder.Sender));
            foreach (var t in st.Tasks.Values)
            {
                senders.Add(t.AddedBy.Sender);
                if (t.Holder is { } h) senders.Add(h.Sender);
            }
            senders.UnionWith(feed.Select(f => f.Sender));
            senders.RemoveWhere(string.IsNullOrEmpty);

            var people = senders
                .GroupBy(s => new SessionRef(s, "").Person, StringComparer.Ordinal)
                .OrderBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => new PersonDto(
                    g.Key,
                    st.Lanes.TryGetValue(g.Key, out var lane) ? lane.Lane : null,
                    g.OrderBy(s => s, StringComparer.Ordinal).Select(s =>
                    {
                        var since = AbsentOf(s);
                        var pause = Scheduler.EffectivePause(st, new SessionRef(s, ""));
                        return new SessionDto(s, absent.ContainsKey(s) && since is null, since, pause is { } p ? Detail(p.Target, p.By) : null);
                    }).ToList()))
                .ToList();

            return new StateDto
            {
                Bound = true,
                RoomName = session.RoomName,
                Revoked = session.Revoked,
                Self = new SelfDto(session.Self.Sender, session.Self.Sid),
                Brief = st.Brief,
                Config = new ConfigDto(st.Config.Base, st.Config.Check, st.Config.Mode, st.Config.AutoApproveRequests),
                Lanes = st.Lanes.OrderBy(l => l.Key, StringComparer.Ordinal).Select(l => new LaneDto(l.Key, l.Value.Lane, l.Value.Desc)).ToList(),
                Tasks = st.Tasks.Values.OrderBy(t => t.AddedSeq).ThenBy(t => t.Id, StringComparer.Ordinal).Select(t => new TaskDto(
                    t.Id, t.Title, t.Detail, t.Lane, t.Prio, t.Deps, t.RequestedBy, t.Status.ToString().ToLowerInvariant(),
                    t.Holder?.Sender, t.ReleaseCount, t.AddedBy.Sender, t.AutoApproved)).ToList(),
                Claims = st.Claims.OrderBy(c => c.Seq).Select(c => new ClaimDto(
                    c.Pattern, c.Holder.Sender, c.TaskId, c.Seq, AbsentOf(c.Holder.Sender) is { } since && now - since >= StaleAfter)).ToList(),
                Feed = feed.Select(f => notes.TryGetValue(f.Seq, out var n) && f.Type == Dwa.Protocol.Events.EventTypes.Note
                    ? new FeedDto(f.Seq, f.Time, f.Sender, f.Type, f.Summary, n.Text, n.To, n.Human)
                    : new FeedDto(f.Seq, f.Time, f.Sender, f.Type, f.Summary, null, null, false)).ToList(),
                Merges = st.Merges.TakeLast(MergeLimit).Select(m => new MergeDto(m.Sha, m.Branch, m.Sender, m.TaskId, m.Files, m.Seq)).ToList(),
                Takeovers = st.Takeovers.TakeLast(MergeLimit).Select(t => new TakeoverDto(t.Seq, t.Victim.Sender, t.By, t.Pattern)).ToList(),
                Pauses = st.Pauses.Where(p => p.Value.Paused).OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => Detail(p.Key, p.Value.By)).ToList(),
                People = people,
                Unreadable = st.Unreadable,
                Unknown = st.Unknown,
            };
        }
    }
}
