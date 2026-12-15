using System.Text.Json;
using PrivateChat.Api.Features.Notifications;
using PrivateChat.Api.Features.Remote;
using PrivateChat.Contracts.Calls;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Api.Features.Calls;

/// <summary>
/// 存在 call_participants.telemetry（jsonb）里的一份：网页报的（client，整份覆盖）和服务器自己记的离开（server）分开放，
/// 两边各写各的、互不覆盖——关页面时遥测和离开的 beacon 谁先到都不要紧。
/// </summary>
/// <remarks>
/// 归属：重新加入会产生新的一行（replaces_id 指向旧行），网页每次都带整通通话的累计、写到当时的那一行，
/// 所以一台设备在这通通话里最新的那一行就是完整历史；旧行上的 client 是它被顶掉之前的快照，server 记着 replaced。
/// </remarks>
public sealed record CallTelemetryDocument(CallTelemetryReport? Client, DateTimeOffset? ReportedAt, CallServerLeave? Server);

/// <param name="Reason">服务器这边记的离开原因：left（调了 leave）/ timeout（心跳超时被清理）/ replaced（被重新加入顶掉）/ ended（管理员清空会议室）。</param>
/// <param name="Via">leave 接口带的 via（目前只有关页面时的 unload）；别的值不收。</param>
public sealed record CallServerLeave(string Reason, string? Via, DateTimeOffset At);

/// <summary>
/// 网页报来的通话遥测进库之前清理一遍（浏览器发来的不可信，做法照远程协助的 TelemetrySanitizer）：
/// - 代码只收白名单里的：原因不认得的并成 other（次数不丢），连接不认得的当空，结果不认得的整条不要，离开方式不认得的当空；
/// - 数字夹到范围内：秒数 0–7 天，毫秒 0–24 小时（负的当空），次数 0–一亿；
/// - 事件最多留最后 <see cref="MaxEvents"/> 条；总次数不少于留下的条数。
/// 不认得的字段反序列化时就丢了。纯函数，单元测试直接调。
/// </summary>
public static class CallTelemetrySanitizer
{
    public const int MaxEvents = 32;
    private const int MaxSeconds = 604_800;
    private const int MaxMs = 86_400_000;
    private const int MaxCount = 100_000_000;
    private const int MaxAttempts = 1000;

    public static CallTelemetryReport Report(CallTelemetryReport r)
    {
        var events = (r.Events ?? []).Where(e => e is not null && e.Outcome is not null && CallTelemetryCodes.Outcomes.Contains(e.Outcome))
            .TakeLast(MaxEvents).Select(Event).ToList();
        var reasons = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (key, count) in r.Reasons ?? new Dictionary<string, int>())
        {
            if (count <= 0) continue;
            var name = Reason(key);
            reasons[name] = (int)Math.Min(MaxCount, (long)reasons.GetValueOrDefault(name) + count);
        }
        return new CallTelemetryReport(
            Math.Clamp(r.Seconds, 0, MaxSeconds),
            Math.Max(Math.Clamp(r.Rebuilds, 0, MaxCount), events.Count),
            reasons,
            events,
            Math.Clamp(r.PullRetries, 0, MaxCount),
            Code(r.Leave, CallTelemetryCodes.LeaveModes),
            r.Env is { } env ? Env(env) : null,
            r.Startup is { } s ? Startup(s) : null,
            r.Path is { } p ? Path(p) : null,
            r.Audio is { } a ? Audio(a) : null,
            r.Video is { } v ? Video(v) : null,
            r.Screen is { } sc ? Video(sc) : null,
            r.Capture is { } c ? Capture(c) : null,
            r.Playback is { } pb ? new CallPlaybackTelemetry(Count(pb.Blocked)) : null,
            r.Page is { } pg ? Page(pg) : null);
    }

    // ---- 第二批的几块：枚举只收白名单（不认得的当空），数字夹到范围内，统计复用远程协助的清理 ----

    private const int MaxBrowser = 64;
    private const int MaxBuild = 32;
    private const double MaxPermille = 1000;
    private const double MaxFps = 1000;
    private const double MaxPixels = 16384;
    private const double MaxKbps = 1_000_000;

    private static CallTelemetryEnv Env(CallTelemetryEnv e) => new(
        TextOrNull(e.Browser, MaxBrowser), TextOrNull(e.Platform, MaxBrowser), Build(e.Build), e.Standalone);

    /// <summary>构建号只该是 yyyyMMddHHmm 或 dev 这种：别的字符一律当空，免得被拿来夹带别的东西。</summary>
    private static string? Build(string? b)
        => b is { Length: > 0 and <= MaxBuild } && b.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '.' or '_') ? b : null;

    private static string? TextOrNull(string? s, int max)
        => s is null ? null : TelemetrySanitizer.Text(s, max) is { Length: > 0 } t ? t : null;

    private static CallStartupTelemetry Startup(CallStartupTelemetry s) => new(
        Code(s.Entry, CallTelemetryCodes.Entries),
        Ms(s.MicMs), Ms(s.JoinMs), Ms(s.PublishMs), Ms(s.PubConnectedMs), Ms(s.SubConnectedMs),
        Ms(s.FirstRemoteTrackMs), Ms(s.FirstAudioPacketMs), Ms(s.FirstAudioPlayingMs), Ms(s.RingMs), Ms(s.FirstVideoFrameMs));

    private static CallPathTelemetry Path(CallPathTelemetry p) => new(
        p.Pub is { } pub ? Candidate(pub) : null,
        p.Sub is { } sub ? Candidate(sub) : null,
        Stat(p.RttMs, MaxMs),
        Disconnects(p.Disconnects), Disconnects(p.PublishDisconnects), Disconnects(p.SubscribeDisconnects),
        p.Segments?.Where(s => s is not null).TakeLast(8).Select(s => new CallPathSegment(
            s.Pub is null ? null : Candidate(s.Pub), s.Sub is null ? null : Candidate(s.Sub),
            Math.Clamp(s.Seconds, 0, MaxSeconds))).ToArray());

    private static CallDisconnectTelemetry? Disconnects(CallDisconnectTelemetry? d)
        => d is null ? null : new(Count(d.Count), Count(d.Recovered), Count(d.WithMedia), Ms(d.LongestMs) ?? 0);

    private static CallCandidateTelemetry Candidate(CallCandidateTelemetry c) => new(
        Code(c.LocalType, CallTelemetryCodes.CandidateTypes), Code(c.Protocol, CallTelemetryCodes.Protocols), Code(c.RelayProtocol, CallTelemetryCodes.RelayProtocols));

    private static CallAudioTelemetry Audio(CallAudioTelemetry a) => new(
        Math.Clamp(a.Seconds, 0, MaxSeconds),
        Stat(a.LossPermille, MaxPermille), Stat(a.ConcealPermille, MaxPermille), Stat(a.JitterBufferMs, MaxMs),
        a.ConcealmentEvents is { } ce ? Count(ce) : null,
        Count(a.Outages), Ms(a.OutageMsTotal) ?? 0, Ms(a.LongestOutageMs) ?? 0, Ms(a.RebuildGapMs));

    private static CallVideoTelemetry Video(CallVideoTelemetry v) => new(
        Math.Clamp(v.ReceiveSeconds, 0, MaxSeconds), Stat(v.Fps, MaxFps), Stat(v.Height, MaxPixels),
        v.Freezes is { } f ? Count(f) : null, Ms(v.FreezeMs),
        Math.Clamp(v.SendSeconds, 0, MaxSeconds), Stat(v.SentFps, MaxFps), Stat(v.SentHeight, MaxPixels),
        Seconds(v.LimitedByBandwidthSeconds), Seconds(v.LimitedByCpuSeconds),
        OptionalCount(v.ResolutionChanges),
        Stat(v.ReceivedKbps, MaxKbps), Stat(v.SentKbps, MaxKbps), Stat(v.LossPermille, MaxPermille),
        OptionalCount(v.NackCount), OptionalCount(v.PliCount), OptionalCount(v.FirCount),
        OptionalCount(v.RetransmittedPacketsReceived), OptionalCount(v.RetransmittedPacketsSent));

    private static CallCaptureTelemetry Capture(CallCaptureTelemetry c) => new(
        c.MicEverHadEnergy, Ms(c.MicSilentLongestMs),
        Count(c.MicEnded), Count(c.MicRecovered), Count(c.MicRecoverFailed), Count(c.CamEnded), Count(c.CamFailed));

    private static CallPageTelemetry Page(CallPageTelemetry p) => new(
        Math.Clamp(p.HiddenSeconds, 0, MaxSeconds), Count(p.HiddenCount), Count(p.FrozenCount), Count(p.MutedWhileHiddenCount),
        Count(p.HeartbeatFailed), Ms(p.MaxHeartbeatGapMs) ?? 0);

    /// <summary>
    /// 统计：没有样本的当空（不留一份全是 0 的冒充"测到了 0"），其余交给远程协助那边的清理（非有限值当 0、不小于 0、留 3 位），
    /// 再按这个量的合理上限夹一次（千分比不过 1000）。
    /// </summary>
    private static TelemetryStat? Stat(TelemetryStat? s, double max)
    {
        if (s is null || s.Samples <= 0) return null;
        var c = TelemetrySanitizer.Stat(s);
        return new TelemetryStat(Math.Min(c.Samples, MaxCount),
            Math.Min(c.Mean, max), Math.Min(c.Min, max), Math.Min(c.P10, max), Math.Min(c.P50, max), Math.Min(c.P90, max), Math.Min(c.Max, max));
    }

    private static string? Code(string? code, IReadOnlySet<string> allowed) => code is not null && allowed.Contains(code) ? code : null;

    private static int Count(int n) => Math.Clamp(n, 0, MaxCount);
    private static int? OptionalCount(int? n) => n is { } value ? Count(value) : null;

    private static int? Seconds(int? s) => s is >= 0 ? Math.Min(s.Value, MaxSeconds) : null;

    private static CallRebuildEvent Event(CallRebuildEvent e) => new(
        Reason(e.Reason),
        e.Connection is not null && CallTelemetryCodes.Connections.Contains(e.Connection) ? e.Connection : null,
        Math.Clamp(e.AtSec, 0, MaxSeconds),
        e.Outcome,
        Math.Clamp(e.Attempts, 0, MaxAttempts),
        Ms(e.JoinMs), Ms(e.PublishMs), Ms(e.ReadyMs), Ms(e.FirstRemoteMs),
        Math.Clamp(e.PullRetries, 0, MaxCount), Ms(e.PubConnectedMs), Ms(e.SubConnectedMs), Ms(e.FirstAudioPacketMs), Ms(e.FirstVideoFrameMs),
        e.Repair is "pending" or "ok" or "fallback" or "cancelled" ? e.Repair : null,
        State(e.PubState), State(e.SubState), Packets(e.Before), Packets(e.After));

    private static string? State(string? state) =>
        state is "new" or "connecting" or "connected" or "disconnected" or "failed" or "closed" ? state : null;

    private static CallPacketSnapshot? Packets(CallPacketSnapshot? p) =>
        p is { AgeMs: >= 0 and <= 15_000 } ? p : null;

    private static string Reason(string? code)
        => code is not null && CallTelemetryCodes.Reasons.Contains(code) ? code : CallTelemetryCodes.OtherReason;

    private static int? Ms(int? ms) => ms is >= 0 ? Math.Min(ms.Value, MaxMs) : null;

    /// <summary>leave 接口的 via：只收认得的，别的当空（它只进遥测，不影响离开本身）。</summary>
    public static string? Via(string? via) => via is "unload" ? via : null;
}

/// <summary>call_sessions.diagnostics（jsonb）：服务器这边对整通通话的诊断。目前只有响铃推送的结果。</summary>
public sealed record CallDiagnostics(PushDeliverySummary? RingPush);

/// <summary>读写 call_sessions.diagnostics。读不出来当空的。</summary>
public static class CallDiagnosticsStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>ringPush 那一块的 JSON（由 SQL 并进 diagnostics，别的键不动）。</summary>
    public static string Serialize(PushDeliverySummary summary) => JsonSerializer.Serialize(summary, Json);

    public static CallDiagnostics Read(string? json)
    {
        if (string.IsNullOrEmpty(json)) return new CallDiagnostics(null);
        try
        {
            return JsonSerializer.Deserialize<CallDiagnostics>(json, Json) ?? new CallDiagnostics(null);
        }
        catch (JsonException)
        {
            return new CallDiagnostics(null);
        }
    }
}

/// <summary>读写 call_participants.telemetry。读不出来（旧数据、手改坏了）当空的，不让遥测影响通话。</summary>
public static class CallTelemetryStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static CallTelemetryDocument Read(string? json)
    {
        if (string.IsNullOrEmpty(json)) return new CallTelemetryDocument(null, null, null);
        try
        {
            return JsonSerializer.Deserialize<CallTelemetryDocument>(json, Json) ?? new CallTelemetryDocument(null, null, null);
        }
        catch (JsonException)
        {
            return new CallTelemetryDocument(null, null, null);
        }
    }

    /// <summary>换上网页报来的这份（已清理），服务器记的离开保留。</summary>
    public static string WithClient(string? existing, CallTelemetryReport clean, DateTimeOffset now)
    {
        var doc = Read(existing);
        // 定时汇总可能比离开时的 keepalive 请求晚到。同一秒内优先保留带离开原因的报告。
        if (doc.Client is { } previous && (previous.Seconds > clean.Seconds ||
            (previous.Seconds == clean.Seconds && previous.Leave is not null && clean.Leave is null)))
            return existing!;
        return JsonSerializer.Serialize(doc with { Client = clean, ReportedAt = now }, Json);
    }

    /// <summary>记下服务器这边的离开，网页报的保留。同一行只记第一次（离开只会发生一次）。</summary>
    public static string WithServerLeave(string? existing, string reason, string? via, DateTimeOffset now)
    {
        var doc = Read(existing);
        if (doc.Server is not null) return existing!;
        return JsonSerializer.Serialize(doc with { Server = new CallServerLeave(reason, CallTelemetrySanitizer.Via(via), now) }, Json);
    }

    /// <summary>日志里的一行摘要：ice-failed×3, server-timeout×1。</summary>
    public static string ReasonSummary(CallTelemetryReport r)
        => r.Reasons is { Count: > 0 } reasons
            ? string.Join(", ", reasons.OrderByDescending(x => x.Value).ThenBy(x => x.Key, StringComparer.Ordinal).Select(x => $"{x.Key}×{x.Value}"))
            : "无";

    /// <summary>
    /// 日志里的质量摘要：收到的声音丢包 / 丢包补偿的 p90（千分比）、断流次数和最长一次、是否经 TURN 中转、第一次出声耗时。
    /// 网页没报的块写"-"（旧网页、还没测到），不写 0。
    /// </summary>
    public static string QualitySummary(CallTelemetryReport r)
    {
        static string P90(TelemetryStat? s) => s is null ? "-" : $"{s.P90:0.#}‰";
        var audio = r.Audio;
        var outages = audio is null ? "-" : $"{audio.Outages} 次 / 最长 {audio.LongestOutageMs} ms";
        var types = new[] { r.Path?.Pub?.LocalType, r.Path?.Sub?.LocalType };
        var relay = types.All(t => t is null) ? "-" : types.Contains("relay") ? "是" : "否";
        var firstSound = r.Startup?.FirstAudioPlayingMs is { } ms ? $"{ms} ms" : "-";
        return $"收音丢包 p90 {P90(audio?.LossPermille)}，丢包补偿 p90 {P90(audio?.ConcealPermille)}，断流 {outages}，经中转 {relay}，第一次出声 {firstSound}";
    }
}
