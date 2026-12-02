using System.Text;
using Dwa.Protocol;
using Dwa.Protocol.Events;

namespace Dwa.Tests;

public class EventCodecTests
{
    private static readonly string Sid = B64Url.Encode(new byte[16]);

    private static RoomEvent Base(string t) => new() { Id = Guid.NewGuid().ToString(), Sid = Sid, T = t };

    private static readonly RoomEvent[] Samples =
    [
        Base(EventTypes.Brief) with { Text = "build it", Human = true },
        Base(EventTypes.Config) with { Base = "main", Check = "dotnet test", Mode = "agent-merge", AutoApproveRequests = true },
        Base(EventTypes.Lane) with { Lane = "backend", Desc = "server work" },
        Base(EventTypes.TaskAdd) with { TaskId = "T-1", Title = "Do it", Detail = "d", Lane = "backend", Prio = 2, Deps = ["T-0"], RequestedBy = "mark" },
        Base(EventTypes.TaskEdit) with { TaskId = "T-1", Title = "Better" },
        Base(EventTypes.TaskApprove) with { TaskIds = ["T-1", "T-2"], Human = true },
        Base(EventTypes.TaskDrop) with { TaskId = "T-1", Reason = "obsolete", Human = true },
        Base(EventTypes.TaskClaim) with { TaskId = "T-1" },
        Base(EventTypes.TaskRelease) with { TaskId = "T-1", Reason = "stuck" },
        Base(EventTypes.TaskDone) with { TaskId = "T-1", Summary = "done" },
        Base(EventTypes.Claim) with { Paths = ["src/**"], TaskId = "T-1", Takeover = 7 },
        Base(EventTypes.Release) with { Paths = ["src/**"] },
        Base(EventTypes.Merged) with { Sha = "0123456789abcdef0123456789abcdef01234567", Branch = "mark-1", Files = ["a.cs"] },
        Base(EventTypes.Note) with { Text = "hello", To = "backend" },
        Base(EventTypes.Pause) with { Target = "mark/1", Reason = "usage", Until = DateTimeOffset.Parse("2026-12-04T10:00:00Z") },
        Base(EventTypes.Resume) with { Target = "*" },
    ];

    public static TheoryData<string> Types() => new(Samples.Select(s => s.T));

    private static DecodeResult Round(RoomEvent e) => EventCodec.Decode(EventCodec.Encode(e));

    [Fact]
    public void Encode_OmitsNulls_UsesCamelCase()
    {
        var json = Encoding.UTF8.GetString(EventCodec.Encode(Samples.Single(s => s.T == EventTypes.TaskAdd)));
        Assert.Contains("\"taskId\"", json);
        Assert.DoesNotContain("\"human\"", json);
    }

    [Theory]
    [MemberData(nameof(Types))]
    public void Decode_RoundTripsEveryType(string t)
    {
        var sample = Samples.Single(s => s.T == t);
        var bytes = EventCodec.Encode(sample);
        var r = EventCodec.Decode(bytes);
        Assert.Equal(DecodeError.None, r.Error);
        Assert.Equal(t, r.Event!.T);
        Assert.Equal(bytes, EventCodec.Encode(r.Event));
    }

    [Fact]
    public void Decode_UnknownType_Reported()
    {
        var r = Round(Base("nope") with { Title = new string('x', 5000) });
        Assert.Equal(DecodeError.UnknownType, r.Error);
        Assert.Null(r.Event);
    }

    [Fact]
    public void Decode_Version2_Reported()
    {
        var r = Round(Base(EventTypes.Note) with { V = 2 });
        Assert.Equal(DecodeError.UnknownVersion, r.Error);
    }

    [Fact]
    public void Decode_Garbage_Malformed()
    {
        Assert.Equal(DecodeError.Malformed, EventCodec.Decode("{"u8).Error);
        Assert.Equal(DecodeError.Malformed, EventCodec.Decode("[]"u8).Error);
        Assert.Equal(DecodeError.Malformed, EventCodec.Decode(""u8).Error);
        Assert.Equal(DecodeError.Malformed, EventCodec.Decode("{\"v\":\"x\",\"t\":1}"u8).Error);
    }

    [Fact]
    public void Decode_MissingRequired_Invalid()
    {
        var e = Samples.Single(s => s.T == EventTypes.TaskAdd) with { Title = null };
        Assert.Equal(DecodeError.Invalid, Round(e).Error);
    }

    [Fact]
    public void Decode_OverCap_Invalid()
    {
        var e = Samples.Single(s => s.T == EventTypes.TaskAdd);
        Assert.Equal(DecodeError.None, Round(e with { Title = new string('x', 200) }).Error);
        Assert.Equal(DecodeError.Invalid, Round(e with { Title = new string('x', 201) }).Error);
        Assert.Equal(DecodeError.Invalid, Round(e with { Title = new string('é', 101) }).Error);
    }

    [Fact]
    public void Decode_BadMode_Invalid()
    {
        var e = Samples.Single(s => s.T == EventTypes.Config) with { Mode = "yolo" };
        Assert.Equal(DecodeError.Invalid, Round(e).Error);
    }

    [Fact]
    public void Decode_TooManyPaths_Invalid()
    {
        var e = Samples.Single(s => s.T == EventTypes.Claim);
        Assert.Equal(DecodeError.None, Round(e with { Paths = Enumerable.Range(0, 50).Select(i => $"f{i}").ToArray() }).Error);
        Assert.Equal(DecodeError.Invalid, Round(e with { Paths = Enumerable.Range(0, 51).Select(i => $"f{i}").ToArray() }).Error);
    }

    [Fact]
    public void Decode_BadEnvelopeFields_Invalid()
    {
        var e = Samples.Single(s => s.T == EventTypes.Note);
        Assert.Equal(DecodeError.Invalid, Round(e with { Id = "x" }).Error);
        Assert.Equal(DecodeError.Invalid, Round(e with { Sid = "AAAA" }).Error);
        Assert.Equal(DecodeError.Invalid, Round(e with { Sid = "!!!" }).Error);
    }

    [Theory]
    [InlineData("*", true)]
    [InlineData("mark", true)]
    [InlineData("mark/2", true)]
    [InlineData("Mark", false)]
    [InlineData("mark/0", false)]
    [InlineData("mark/x", false)]
    [InlineData("mark/", false)]
    public void Decode_Target(string target, bool ok)
    {
        var e = Samples.Single(s => s.T == EventTypes.Resume) with { Target = target };
        Assert.Equal(ok ? DecodeError.None : DecodeError.Invalid, Round(e).Error);
    }

    [Fact]
    public void Decode_PerTypeRules_Invalid()
    {
        Assert.Equal(DecodeError.Invalid, Round(Samples.Single(s => s.T == EventTypes.Resume) with { Until = DateTimeOffset.UtcNow }).Error);
        Assert.Equal(DecodeError.Invalid, Round(Samples.Single(s => s.T == EventTypes.Config) with { Base = null, Check = null, Mode = null, AutoApproveRequests = null }).Error);
        Assert.Equal(DecodeError.Invalid, Round(Samples.Single(s => s.T == EventTypes.TaskEdit) with { Title = null }).Error);
        Assert.Equal(DecodeError.Invalid, Round(Samples.Single(s => s.T == EventTypes.TaskAdd) with { Prio = 4 }).Error);
        Assert.Equal(DecodeError.Invalid, Round(Samples.Single(s => s.T == EventTypes.TaskApprove) with { TaskIds = [] }).Error);
        Assert.Equal(DecodeError.Invalid, Round(Samples.Single(s => s.T == EventTypes.Claim) with { Paths = [] }).Error);
        Assert.Equal(DecodeError.Invalid, Round(Samples.Single(s => s.T == EventTypes.TaskClaim) with { TaskId = "bad id" }).Error);
        Assert.Equal(DecodeError.Invalid, Round(Samples.Single(s => s.T == EventTypes.Merged) with { Sha = "xyz" }).Error);
    }

    [Fact]
    public void Decode_BadStringEncodings_Malformed()
    {
        Assert.Equal(DecodeError.Malformed, EventCodec.Decode("{\"v\":1,\"t\":\"\\ud800\"}"u8).Error);
        byte[] raw = [.. "{\"v\":1,\"t\":\""u8, 0xFF, .. "\"}"u8];
        Assert.Equal(DecodeError.Malformed, EventCodec.Decode(raw).Error);
        var deep = Encoding.UTF8.GetBytes("{\"v\":1,\"t\":\"note\",\"x\":" + new string('[', 100) + new string(']', 100) + "}");
        Assert.Equal(DecodeError.Malformed, EventCodec.Decode(deep).Error);
    }

    [Fact]
    public void Decode_TrailingNewline_Invalid()
    {
        Assert.Equal(DecodeError.Invalid, Round(Samples.Single(s => s.T == EventTypes.TaskClaim) with { TaskId = "T-1\n" }).Error);
        Assert.Equal(DecodeError.Invalid, Round(Samples.Single(s => s.T == EventTypes.Resume) with { Target = "mark/2\n" }).Error);
        Assert.Equal(DecodeError.Invalid, Round(Samples.Single(s => s.T == EventTypes.Merged) with { Sha = "abc\n" }).Error);
    }

    [Fact]
    public void Decode_NonCanonicalId_Invalid()
    {
        var e = Samples.Single(s => s.T == EventTypes.Note);
        var g = Guid.NewGuid();
        Assert.Equal(DecodeError.None, Round(e with { Id = g.ToString("D") }).Error);
        Assert.Equal(DecodeError.Invalid, Round(e with { Id = g.ToString("N") }).Error);
        Assert.Equal(DecodeError.Invalid, Round(e with { Id = g.ToString("B") }).Error);
    }
}
