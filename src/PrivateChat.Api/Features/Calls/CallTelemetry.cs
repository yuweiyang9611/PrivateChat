using System.Text.Json;
using PrivateChat.Contracts.Calls;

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
            r.Leave is not null && CallTelemetryCodes.LeaveModes.Contains(r.Leave) ? r.Leave : null);
    }

    private static CallRebuildEvent Event(CallRebuildEvent e) => new(
        Reason(e.Reason),
        e.Connection is not null && CallTelemetryCodes.Connections.Contains(e.Connection) ? e.Connection : null,
        Math.Clamp(e.AtSec, 0, MaxSeconds),
        e.Outcome,
        Math.Clamp(e.Attempts, 0, MaxAttempts),
        Ms(e.JoinMs), Ms(e.PublishMs), Ms(e.ReadyMs), Ms(e.FirstRemoteMs),
        Math.Clamp(e.PullRetries, 0, MaxCount));

    private static string Reason(string? code)
        => code is not null && CallTelemetryCodes.Reasons.Contains(code) ? code : CallTelemetryCodes.OtherReason;

    private static int? Ms(int? ms) => ms is >= 0 ? Math.Min(ms.Value, MaxMs) : null;

    /// <summary>leave 接口的 via：只收认得的，别的当空（它只进遥测，不影响离开本身）。</summary>
    public static string? Via(string? via) => via is "unload" ? via : null;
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
        => JsonSerializer.Serialize(Read(existing) with { Client = clean, ReportedAt = now }, Json);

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
}
