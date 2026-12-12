using System.Text.Json;
using PrivateChat.Api.Features.Calls;
using PrivateChat.Contracts.Calls;

namespace PrivateChat.Api.Tests;

/// <summary>网页报来的通话重连遥测：白名单清洗、范围、条数上限，以及 client / server 两部分各写各的。</summary>
public class CallTelemetrySanitizerTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static CallRebuildEvent Event(string? reason = "ice-failed", string? connection = "publish", string? outcome = "ok", int atSec = 10,
        int attempts = 1, int? joinMs = 100, int? publishMs = 200, int? readyMs = 300, int? firstRemoteMs = 400, int pullRetries = 0)
        => new(reason, connection, atSec, outcome, attempts, joinMs, publishMs, readyMs, firstRemoteMs, pullRetries);

    private static CallTelemetryReport Report(IReadOnlyList<CallRebuildEvent>? events = null, Dictionary<string, int>? reasons = null,
        int seconds = 60, int rebuilds = 1, int pullRetries = 0, string? leave = null)
        => new(seconds, rebuilds, reasons, events, pullRetries, leave);

    [Fact]
    public void Valid_report_passes_through_unchanged()
    {
        var input = Report([Event()], new Dictionary<string, int> { ["ice-failed"] = 1 }, leave: "hangup", pullRetries: 2);
        var clean = CallTelemetrySanitizer.Report(input);
        Assert.Equal(JsonSerializer.Serialize(input, Web), JsonSerializer.Serialize(clean, Web));
    }

    [Fact]
    public void Missing_lists_become_empty()
    {
        var clean = CallTelemetrySanitizer.Report(Report(events: null, reasons: null, rebuilds: 0));
        Assert.Empty(clean.Events!);
        Assert.Empty(clean.Reasons!);
    }

    [Fact]
    public void Unknown_codes_are_mapped_or_dropped()
    {
        var clean = CallTelemetrySanitizer.Report(Report(
            [
                Event(reason: "candidate:1 192.0.2.1", connection: "both"),
                Event(outcome: "exploded"),
                Event(outcome: null),
                null!,
                Event(reason: null, connection: null, outcome: "pending"),
            ],
            new Dictionary<string, int> { ["ice-failed"] = 2, ["C:\\Users\\someone"] = 3, ["x"] = 1, ["server-timeout"] = 0, ["background"] = -4 },
            leave: "../../etc"));
        Assert.Equal(new[] { ("other", (string?)null, "ok"), ("other", null, "pending") }, clean.Events!.Select(e => (e.Reason!, e.Connection, e.Outcome!)));
        Assert.Equal(new Dictionary<string, int> { ["ice-failed"] = 2, ["other"] = 4 }, clean.Reasons);
        Assert.Null(clean.Leave);
    }

    [Fact]
    public void Numbers_are_clamped()
    {
        var clean = CallTelemetrySanitizer.Report(Report(
            [Event(atSec: -3, attempts: 1_000_000, joinMs: -1, publishMs: int.MaxValue, readyMs: 0, firstRemoteMs: null, pullRetries: -2)],
            new Dictionary<string, int> { ["ice-failed"] = int.MaxValue, ["x"] = int.MaxValue, ["y"] = int.MaxValue },
            seconds: int.MaxValue, rebuilds: -1, pullRetries: -7));
        var e = Assert.Single(clean.Events!);
        Assert.Equal((0, 1000, (int?)null, (int?)86_400_000, (int?)0, (int?)null, 0), (e.AtSec, e.Attempts, e.JoinMs, e.PublishMs, e.ReadyMs, e.FirstRemoteMs, e.PullRetries));
        Assert.Equal((604_800, 0), (clean.Seconds, clean.PullRetries));
        // 总次数不少于留下来的条数
        Assert.Equal(1, clean.Rebuilds);
        // 合并之后也不溢出
        Assert.Equal(100_000_000, clean.Reasons!["other"]);
        Assert.Equal(100_000_000, clean.Reasons["ice-failed"]);
    }

    [Fact]
    public void Only_the_last_32_events_are_kept()
    {
        var events = Enumerable.Range(0, 50).Select(i => Event(atSec: i)).ToList();
        var clean = CallTelemetrySanitizer.Report(Report(events, rebuilds: 50));
        Assert.Equal(Enumerable.Range(18, 32), clean.Events!.Select(e => e.AtSec));
        Assert.Equal(50, clean.Rebuilds);
    }

    [Fact]
    public void Unknown_fields_are_dropped_by_deserialization()
    {
        var json = """{"seconds":5,"rebuilds":1,"pullRetries":0,"leave":null,"address":"192.0.2.1","reasons":{},"events":[{"reason":"background","atSec":1,"outcome":"ok","attempts":1,"pullRetries":0,"sdp":"v=0"}]}""";
        var report = JsonSerializer.Deserialize<CallTelemetryReport>(json, Web)!;
        var stored = CallTelemetryStore.WithClient(null, CallTelemetrySanitizer.Report(report), DateTimeOffset.UnixEpoch);
        Assert.DoesNotContain("192.0.2.1", stored);
        Assert.DoesNotContain("sdp", stored);
        Assert.Equal("background", CallTelemetryStore.Read(stored).Client!.Events![0].Reason);
    }

    [Theory]
    [InlineData("unload", "unload")]
    [InlineData(null, null)]
    [InlineData("UNLOAD", null)]
    [InlineData("192.0.2.1", null)]
    public void Via_is_whitelisted(string? via, string? expected) => Assert.Equal(expected, CallTelemetrySanitizer.Via(via));

    [Fact]
    public void Client_and_server_parts_do_not_overwrite_each_other()
    {
        var t0 = new DateTimeOffset(2026, 12, 12, 0, 0, 0, TimeSpan.Zero);
        var json = CallTelemetryStore.WithClient(null, Report(rebuilds: 1), t0);
        json = CallTelemetryStore.WithServerLeave(json, "left", "unload", t0.AddSeconds(1));
        json = CallTelemetryStore.WithClient(json, Report(rebuilds: 2, leave: "unload"), t0.AddSeconds(2));
        // 离开只记第一次
        json = CallTelemetryStore.WithServerLeave(json, "timeout", null, t0.AddSeconds(3));
        var doc = CallTelemetryStore.Read(json);
        Assert.Equal((2, "unload"), (doc.Client!.Rebuilds, doc.Client.Leave));
        Assert.Equal(t0.AddSeconds(2), doc.ReportedAt);
        Assert.Equal(new CallServerLeave("left", "unload", t0.AddSeconds(1)), doc.Server);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[1,2]")]
    public void Unreadable_stored_value_is_treated_as_empty(string? stored)
    {
        Assert.Equal(new CallTelemetryDocument(null, null, null), CallTelemetryStore.Read(stored));
        var doc = CallTelemetryStore.Read(CallTelemetryStore.WithServerLeave(stored, "timeout", "bogus", DateTimeOffset.UnixEpoch));
        Assert.Equal(new CallServerLeave("timeout", null, DateTimeOffset.UnixEpoch), doc.Server);
    }

    [Fact]
    public void Reason_summary_for_the_log()
    {
        var r = Report(reasons: new Dictionary<string, int> { ["server-timeout"] = 1, ["ice-disconnected"] = 3, ["background"] = 1 });
        Assert.Equal("ice-disconnected×3, background×1, server-timeout×1", CallTelemetryStore.ReasonSummary(r));
        Assert.Equal("无", CallTelemetryStore.ReasonSummary(Report()));
    }
}
