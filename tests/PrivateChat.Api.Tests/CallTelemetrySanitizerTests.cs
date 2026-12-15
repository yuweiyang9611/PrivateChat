using System.Text.Json;
using PrivateChat.Api.Features.Calls;
using PrivateChat.Contracts.Calls;
using PrivateChat.Contracts.Remote;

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

    // ---- 第二批的字段 ----

    private static TelemetryStat Stat(double v, int samples = 10) => new(samples, v, v, v, v, v, v);

    private static CallVideoTelemetry Video(int receiveSeconds = 30) => new(
        receiveSeconds, Stat(25), Stat(720), 1, 400, 30, Stat(24), Stat(720), 0, 2, 1);

    [Theory]
    [InlineData(59)]
    [InlineData(60)]
    public void Late_checkpoint_keeps_the_leave_reason_and_report_time(int seconds)
    {
        var now = DateTimeOffset.UtcNow;
        var final = CallTelemetryStore.WithClient(null, Report(seconds: 60, leave: "reauth"), now);
        Assert.Equal(final, CallTelemetryStore.WithClient(final, Report(seconds: seconds), now.AddSeconds(1)));
    }

    private static CallTelemetryReport Full(string? leave = "hangup") => Report([Event()], new Dictionary<string, int> { ["ice-failed"] = 1 }, leave: leave) with
    {
        Env = new CallTelemetryEnv("Chrome 131", "Android", "202612121030", true),
        Startup = new CallStartupTelemetry("notification-answer", 300, 120, 500, 900, 950, 1100, 1200, 1500, null),
        Path = new CallPathTelemetry(new CallCandidateTelemetry("relay", "udp", "tls"), new CallCandidateTelemetry("srflx", "udp", null),
            Stat(80), new CallDisconnectTelemetry(2, 1, 1, 4200)),
        Audio = new CallAudioTelemetry(58, Stat(12), Stat(30), Stat(60), 7, 1, 2500, 2500),
        Video = Video(),
        Screen = null,
        Capture = new CallCaptureTelemetry(true, null, 0, 0, 0, 0, 0),
        Playback = new CallPlaybackTelemetry(1),
        Page = new CallPageTelemetry(10, 2, 0, 1, 0, 11000),
    };

    [Fact]
    public void Full_valid_report_passes_through_unchanged()
    {
        var input = Full();
        Assert.Equal(JsonSerializer.Serialize(input, Web), JsonSerializer.Serialize(CallTelemetrySanitizer.Report(input), Web));
    }

    [Fact]
    public void Subscription_diagnostics_only_keep_bounded_safe_codes()
    {
        var input = Full();
        var clean = CallTelemetrySanitizer.Report(input with
        {
            Events = [Event() with
            {
                Repair = "fallback", PubState = "connected", SubState = "address to discard",
                Before = new(true, false, 200), After = new(true, true, 16_000),
            }, Event() with { Repair = "unknown" }],
            Path = input.Path! with { Segments = Enumerable.Range(1, 10).Select(i =>
                new CallPathSegment(null, new("relay", "udp", "secret"), i)).ToArray() },
        });
        var first = clean.Events![0];
        Assert.Equal("fallback", first.Repair);
        Assert.Equal("connected", first.PubState);
        Assert.Null(first.SubState);
        Assert.Equal(new CallPacketSnapshot(true, false, 200), first.Before);
        Assert.Null(first.After);
        Assert.Null(clean.Events[1].Repair);
        Assert.Equal(8, clean.Path!.Segments!.Count);
        Assert.Equal(3, clean.Path.Segments[0].Seconds);
        Assert.Null(clean.Path.Segments[0].Sub!.RelayProtocol);
    }

    [Fact]
    public void Recovery_and_screen_quality_have_independent_bounds_and_null_for_old_clients()
    {
        var input = Full();
        var clean = CallTelemetrySanitizer.Report(input with
        {
            Events = [Event() with { PubConnectedMs = -1, SubConnectedMs = 1700, FirstAudioPacketMs = int.MaxValue, FirstVideoFrameMs = 2710 }],
            Path = input.Path! with
            {
                PublishDisconnects = new CallDisconnectTelemetry(1, 0, 1, 3100),
                SubscribeDisconnects = new CallDisconnectTelemetry(3, 0, -1, 5100),
            },
            Audio = input.Audio! with { RebuildGapMs = -2 },
            Screen = Video() with
            {
                ReceivedKbps = Stat(400), SentKbps = Stat(1000), LossPermille = Stat(1800),
                NackCount = 8, PliCount = -1, FirCount = int.MaxValue,
                RetransmittedPacketsReceived = 4, RetransmittedPacketsSent = 9,
            },
        });
        var ev = Assert.Single(clean.Events!);
        Assert.Null(ev.PubConnectedMs);
        Assert.Equal(1700, ev.SubConnectedMs);
        Assert.Equal(86_400_000, ev.FirstAudioPacketMs);
        Assert.Equal(2710, ev.FirstVideoFrameMs);
        Assert.Equal(1, clean.Path!.PublishDisconnects!.WithMedia);
        Assert.Equal(0, clean.Path.SubscribeDisconnects!.WithMedia);
        Assert.Null(clean.Audio!.RebuildGapMs);
        Assert.Equal(Stat(400), clean.Screen!.ReceivedKbps);
        Assert.Equal(Stat(1000), clean.Screen.SentKbps);
        Assert.Equal(Stat(1000), clean.Screen.LossPermille);
        Assert.Equal((8, 0, 100_000_000, 4, 9), (clean.Screen.NackCount!.Value, clean.Screen.PliCount!.Value,
            clean.Screen.FirCount!.Value, clean.Screen.RetransmittedPacketsReceived!.Value, clean.Screen.RetransmittedPacketsSent!.Value));
        Assert.Null(clean.Video!.ReceivedKbps);
        Assert.Null(clean.Video.NackCount);
    }

    [Fact]
    public void Old_reports_without_the_new_blocks_keep_them_null()
    {
        var clean = CallTelemetrySanitizer.Report(JsonSerializer.Deserialize<CallTelemetryReport>("""{"seconds":5,"rebuilds":0,"pullRetries":0}""", Web)!);
        Assert.Equal((CallTelemetryEnv?)null, clean.Env);
        Assert.Null(clean.Startup);
        Assert.Null(clean.Path);
        Assert.Null(clean.Audio);
        Assert.Null(clean.Video);
        Assert.Null(clean.Screen);
        Assert.Null(clean.Capture);
        Assert.Null(clean.Playback);
        Assert.Null(clean.Page);
    }

    [Theory]
    [InlineData("update")]
    [InlineData("stale-chunk")]
    [InlineData("reauth")]
    [InlineData("unload")]
    public void New_leave_modes_are_accepted(string leave) => Assert.Equal(leave, CallTelemetrySanitizer.Report(Report(leave: leave)).Leave);

    [Fact]
    public void Unknown_codes_in_the_new_blocks_become_null()
    {
        var clean = CallTelemetrySanitizer.Report(Full() with
        {
            Env = new CallTelemetryEnv("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36 Edg/131",
                "  ", "2026 12 12; rm -rf", false),
            Startup = new CallStartupTelemetry("push", null, null, null, null, null, null, null, null, null),
            Path = new CallPathTelemetry(new CallCandidateTelemetry("192.0.2.1", "quic", "dtls"), new CallCandidateTelemetry("RELAY", "udp", "udp"), null, null),
        });
        Assert.True(clean.Env!.Browser!.Length <= 64 && clean.Env.Browser.StartsWith("Mozilla", StringComparison.Ordinal));
        Assert.Equal(((string?)null, (string?)null), (clean.Env.Platform, clean.Env.Build));
        Assert.Null(clean.Startup!.Entry);
        Assert.Equal(new CallCandidateTelemetry(null, null, null), clean.Path!.Pub);
        Assert.Equal(new CallCandidateTelemetry(null, "udp", "udp"), clean.Path.Sub);
        Assert.Null(clean.Path.RttMs);
        Assert.Null(clean.Path.Disconnects);
    }

    [Fact]
    public void Numbers_in_the_new_blocks_are_clamped_and_empty_stats_become_null()
    {
        var clean = CallTelemetrySanitizer.Report(Full() with
        {
            Startup = new CallStartupTelemetry("caller", -1, int.MaxValue, 0, null, null, null, null, null, -5),
            Path = new CallPathTelemetry(null, null, new TelemetryStat(5, double.NaN, -3, 1, 2, 3, 1e12), new CallDisconnectTelemetry(-1, int.MaxValue, 0, -10)),
            Audio = new CallAudioTelemetry(int.MaxValue, Stat(5000), new TelemetryStat(0, 9, 9, 9, 9, 9, 9), null, -2, -1, -1, int.MaxValue),
            Video = new CallVideoTelemetry(-5, Stat(5000), Stat(1e6), null, -1, 1, null, null, -1, int.MaxValue, null),
            Capture = new CallCaptureTelemetry(null, -1, -1, 1, 1, 1, 1),
            Playback = new CallPlaybackTelemetry(-3),
            Page = new CallPageTelemetry(-1, -1, 1, 1, 1, -1),
        });
        var s = clean.Startup!;
        Assert.Equal(((int?)null, (int?)86_400_000, (int?)0, (int?)null), (s.MicMs, s.JoinMs, s.PublishMs, s.RingMs));
        Assert.Equal(new TelemetryStat(5, 0, 0, 1, 2, 3, 86_400_000), clean.Path!.RttMs);
        Assert.Equal(new CallDisconnectTelemetry(0, 100_000_000, 0, 0), clean.Path.Disconnects);
        var a = clean.Audio!;
        Assert.Equal(604_800, a.Seconds);
        // 千分比不过 1000；没有样本的统计是空的，不是一份全 0
        Assert.Equal(1000, a.LossPermille!.P90);
        Assert.Null(a.ConcealPermille);
        Assert.Null(a.JitterBufferMs);
        Assert.Equal(((int?)0, 0, 0, 86_400_000), (a.ConcealmentEvents, a.Outages, a.OutageMsTotal, a.LongestOutageMs));
        var v = clean.Video!;
        Assert.Equal((0, 1000d, 16384d, (int?)null, (int?)null), (v.ReceiveSeconds, v.Fps!.Max, v.Height!.Max, v.Freezes, v.FreezeMs));
        Assert.Equal(((int?)null, (int?)604_800), (v.LimitedByBandwidthSeconds, v.LimitedByCpuSeconds));
        Assert.Equal(new CallCaptureTelemetry(null, null, 0, 1, 1, 1, 1), clean.Capture);
        Assert.Equal(0, clean.Playback!.Blocked);
        Assert.Equal(new CallPageTelemetry(0, 0, 1, 1, 1, 0), clean.Page);
    }

    [Fact]
    public void Quality_summary_for_the_log()
    {
        Assert.Equal("收音丢包 p90 12‰，丢包补偿 p90 30‰，断流 1 次 / 最长 2500 ms，经中转 是，第一次出声 1500 ms", CallTelemetryStore.QualitySummary(Full()));
        Assert.Equal("收音丢包 p90 -，丢包补偿 p90 -，断流 -，经中转 -，第一次出声 -", CallTelemetryStore.QualitySummary(Report()));
    }

    // ---- 管理员诊断里按 replaces_id 折成一台设备 ----

    private static readonly DateTimeOffset T0 = new(2026, 12, 12, 0, 0, 0, TimeSpan.Zero);

    private static string Doc(int rebuilds, string? server)
    {
        var json = CallTelemetryStore.WithClient(null, Report(rebuilds: rebuilds), T0);
        return server is null ? json : CallTelemetryStore.WithServerLeave(json, server, null, T0);
    }

    [Fact]
    public void Rejoined_rows_fold_into_one_device_with_the_latest_client_and_every_leave()
    {
        Guid a1 = Guid.NewGuid(), a2 = Guid.NewGuid(), a3 = Guid.NewGuid(), a3retry = Guid.NewGuid(), b1 = Guid.NewGuid(), orphan = Guid.NewGuid();
        Guid alice = Guid.NewGuid(), bob = Guid.NewGuid();
        var rows = new List<CallTelemetryRow>
        {
            new(a1, alice, null, T0, T0.AddSeconds(10), Doc(0, "replaced")),
            new(a2, alice, a1, T0.AddSeconds(10), T0.AddSeconds(20), Doc(1, "replaced")),
            // 重连响应丢了再重试：两行都指着 a2，还是同一台
            new(a3, alice, a2, T0.AddSeconds(20), T0.AddSeconds(21), Doc(2, "replaced")),
            new(a3retry, alice, a2, T0.AddSeconds(21), null, null),
            new(b1, bob, null, T0.AddSeconds(5), T0.AddSeconds(60), Doc(4, "left")),
            // 指着别人的行：不并进去
            new(orphan, bob, a1, T0.AddSeconds(30), null, Doc(5, null)),
        };
        var devices = CallTelemetryFold.Devices(rows);
        Assert.Equal(3, devices.Count);
        var alices = devices.Single(d => d.LatestRow.UserId == alice);
        Assert.Equal([a1, a2, a3, a3retry], alices.Rows.Select(r => r.Id));
        Assert.Equal(a3retry, alices.LatestRow.Id);
        // 最新那一行还没报：退到上一份累计
        Assert.Equal(2, alices.Latest.Client!.Rebuilds);
        Assert.Equal(3, alices.Rows.Count(r => CallTelemetryStore.Read(r.Telemetry).Server?.Reason == "replaced"));
        // 新的在前
        Assert.Equal([orphan, a3retry, b1], devices.Select(d => d.LatestRow.Id));
    }
}
