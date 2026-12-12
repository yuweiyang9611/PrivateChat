using System.Collections.Concurrent;
using Microsoft.AspNetCore.Http.Connections.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using PrivateChat.Api.Domain;
using PrivateChat.Api.Infrastructure;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Api.Features.Remote;

/// <summary>
/// 被控端连服务器的经过（弱网时连不上 / 掉线），存在 device_connection_events（<see cref="DeviceConnectionEvent"/>）：
/// - 被控端补报的（Source "agent"）：PUT /api/remote/agent/connection-log，清理见 <see cref="TelemetrySanitizer.ConnectionLog"/>。
///   弱网时回应可能丢了、被控端会再报一遍：同一台设备已经有的（Kind、At、Outcome 都一样）不再存。
/// - 服务器自己记的（Source "server"）：/hubs/agent 每次连上一条 online（ok），每次断开一条 offline（见 <see cref="OfflineOutcome"/>）。
///   记不下来只写警告，不能让 hub 出错；不碰 devices 的行锁（只读 agent_version，插入时外键检查拿的 KEY SHARE 锁和 hub 的 UPDATE 不冲突）。
/// - 留多少：每台设备最新 <see cref="Keep"/> 条、不超过 30 天。被控端补报后马上删一次；服务器记的每台设备最多每 5 分钟顺手删一次；
///   另外每小时删一遍所有设备 30 天前的（<see cref="RemoteTelemetryRetentionWorker"/>）。行跟着设备删。
/// - 谁能看：只有管理员（GET /api/telemetry/devices/{deviceId}/connections）。
/// </summary>
public sealed class DeviceConnectionLogService(AppDbContext db, ILogger<DeviceConnectionLogService> logger)
{
    public const int Keep = 1000;
    public static readonly TimeSpan Retention = TimeSpan.FromDays(30);
    public const int DefaultLimit = 200;
    public const int MaxLimit = 1000;
    private static readonly TimeSpan TrimEvery = TimeSpan.FromMinutes(5);
    /// <summary>每台设备上次顺手删旧记录的时间（Environment.TickCount64）：服务器记的上线 / 下线不必每条都删一次。</summary>
    private static readonly ConcurrentDictionary<Guid, long> LastTrim = new();

    // ---- 被控端补报 ----

    public async Task PutAsync(Guid deviceId, AgentConnectionLogReport report, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var events = TelemetrySanitizer.ConnectionLog(report, now);
        var stored = 0;
        if (events.Count > 0)
        {
            // PostgreSQL 存到微秒：先截到同样的精度，重报的才比得上
            var cleaned = events.Select(e => e with { At = Microseconds(e.At) }).ToList();
            var from = cleaned.Min(e => e.At);
            var to = cleaned.Max(e => e.At);
            var existing = (await db.DeviceConnectionEvents.AsNoTracking()
                    .Where(e => e.DeviceId == deviceId && e.Source == "agent" && e.At >= from && e.At <= to)
                    .Select(e => new { e.Kind, e.At, e.Outcome }).ToListAsync(ct))
                .Select(e => (e.Kind, e.At.ToUniversalTime(), e.Outcome)).ToHashSet();
            var version = await db.Devices.AsNoTracking().Where(d => d.Id == deviceId).Select(d => d.AgentVersion).FirstOrDefaultAsync(ct);
            foreach (var e in cleaned)
            {
                if (!existing.Add((e.Kind, e.At, e.Outcome))) continue;
                db.DeviceConnectionEvents.Add(new DeviceConnectionEvent
                {
                    DeviceId = deviceId, Source = "agent", Kind = e.Kind, At = e.At, ReceivedAt = now, Outcome = e.Outcome,
                    Stage = e.Stage, Error = e.Error, Code = e.Code, DurationMs = e.DurationMs, Bytes = e.Bytes, TotalBytes = e.TotalBytes,
                    Transport = e.Transport, Attempt = e.Attempt, Count = e.Count, LastAt = e.LastAt, AgentVersion = version,
                });
                stored++;
            }
            if (stored > 0) await db.SaveChangesAsync(ct);
        }
        await TrimAsync(deviceId, now, ct);
        LastTrim[deviceId] = Environment.TickCount64;
        logger.LogInformation("连接记录：设备 {Device} 补报了 {Count} 条（收下 {Valid} 条，新的 {Stored} 条）",
            deviceId, report.Events?.Count ?? 0, events.Count, stored);
    }

    // ---- 服务器自己记（/hubs/agent） ----

    /// <summary>
    /// 记一条 Source "server" 的（online / offline）。用服务器的时间，AgentVersion 取这时 devices 里的。
    /// 出了任何错都只写警告、不往外抛：连接记录不能让 hub 出错。不跟着连接的取消令牌走（断开时它早就取消了）。
    /// </summary>
    public async Task RecordServerAsync(Guid deviceId, string kind, string outcome, string? code = null, int? durationMs = null, string? transport = null)
    {
        try
        {
            var now = DateTimeOffset.UtcNow;
            // 可空的参数显式转类型：值是 null 时参数没有类型，PostgreSQL 推不出来
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO device_connection_events (device_id, source, kind, at, received_at, outcome, code, duration_ms, transport, agent_version)
                SELECT id, 'server', {kind}, {now}, {now}, {outcome}, {code}::text, {durationMs}::integer, {transport}::text, agent_version FROM devices WHERE id = {deviceId}
                """, CancellationToken.None);
            var tick = Environment.TickCount64;
            if (!LastTrim.TryGetValue(deviceId, out var last) || tick - last >= TrimEvery.TotalMilliseconds)
            {
                LastTrim[deviceId] = tick;
                await TrimAsync(deviceId, now, CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "连接记录：设备 {Device} 的 {Kind}（{Outcome}）没记下来", deviceId, kind, outcome);
        }
    }

    /// <summary>
    /// 这个 hub 连接用的传输方式（WebSockets / ServerSentEvents / LongPolling）：弱网上被控端会退到后两种，复盘要看得出来。
    /// 服务器自己记的行用这个值（和被控端补报的 bundled / system 不是一回事，同一列、靠 Source 区分）。拿不到返回 null。
    /// </summary>
    public static string? TransportOf(HubCallerContext context)
        => context.Features.Get<IHttpTransportFeature>()?.TransportType.ToString();

    /// <summary>
    /// 下线的原因（OnDisconnectedAsync 拿到的异常）：
    /// - 没有异常：被控端正常关的（发了关闭消息 / WebSocket 关闭帧）是 "closed"；这个连接已经被同一台设备的新连接顶掉了（服务器把旧的断掉）是 "replaced"。
    ///   注意 TCP 被对面重置、WebSocket 没走完关闭握手就断了、WebSocket 层的 Ping 超时（KeepAliveTimeout），SignalR 的传输层都吞掉了，这里也是没有异常（"closed"）。
    /// - 超时 "timeout"：ClientTimeoutInterval（/hubs/agent 设成了 90 秒，见 <see cref="AgentKeepAlive"/>）里没收到被控端任何消息 / Ping，SignalR 给的是
    ///   OperationCanceledException("Client hasn't sent a message/ping within the configured ClientTimeoutInterval.")；
    ///   别的 OperationCanceledException、TimeoutException、说明里带 timeout / timed out 的（包括内层异常）也算。
    /// - 别的都是 "error"。
    /// </summary>
    public static string OfflineOutcome(Exception? exception, bool current = true)
    {
        if (exception is null) return current ? "closed" : "replaced";
        return IsTimeout(exception, 0) ? "timeout" : "error";
    }

    private static bool IsTimeout(Exception? exception, int depth)
    {
        if (exception is null || depth > 8) return false;
        if (exception is TimeoutException or OperationCanceledException) return true;
        var message = exception.Message ?? "";
        if (message.Contains("timeout", StringComparison.OrdinalIgnoreCase) || message.Contains("timed out", StringComparison.OrdinalIgnoreCase)) return true;
        if (exception is AggregateException aggregate) return aggregate.InnerExceptions.Any(inner => IsTimeout(inner, depth + 1));
        return IsTimeout(exception.InnerException, depth + 1);
    }

    /// <summary>异常的类型名（去掉泛型的 `1 之类、只留字母数字和 _ . -、最多 40 个字符）。没有异常是空。</summary>
    public static string? CodeOf(Exception? exception)
    {
        if (exception is null) return null;
        var name = new string(exception.GetType().Name.TakeWhile(ch => ch != '`')
            .Where(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '.' or '-').Take(40).ToArray());
        return TelemetrySanitizer.ConnectionCode(name);
    }

    // ---- 管理员看 ----

    /// <summary>这台电脑最近 limit 条（1–1000，默认 200）连接记录，按 At 新的在前（同一时刻的后记的在前）。不是被控电脑 / 没有这台设备 404。</summary>
    public async Task<DeviceConnectionLogDto> ListAsync(Guid deviceId, int limit, CancellationToken ct)
    {
        limit = Math.Clamp(limit, 1, MaxLimit);
        if (!await db.Devices.AsNoTracking().AnyAsync(d => d.Id == deviceId && d.Kind == DeviceKind.Agent, ct))
            throw ApiException.NotFound("设备");
        var events = await db.DeviceConnectionEvents.AsNoTracking()
            .Where(e => e.DeviceId == deviceId)
            .OrderByDescending(e => e.LastAt ?? e.At).ThenByDescending(e => e.Id)
            .Take(limit)
            .Select(e => new ConnectionEventDto(e.Source, e.Kind, e.At, e.ReceivedAt, e.Outcome, e.Stage, e.Error, e.Code,
                e.DurationMs, e.Bytes, e.TotalBytes, e.Transport, e.Attempt, e.AgentVersion, e.Count, e.LastAt))
            .ToListAsync(ct);
        return new DeviceConnectionLogDto(deviceId, events);
    }

    // ---- 维护 ----

    /// <summary>这台设备只留最新 <see cref="Keep"/> 条，并删掉 At 在 30 天前的。返回删了几行。</summary>
    public Task<int> TrimAsync(Guid deviceId, DateTimeOffset now, CancellationToken ct)
    {
        var cutoff = now - Retention;
        return db.Database.ExecuteSqlInterpolatedAsync($"""
            DELETE FROM device_connection_events WHERE device_id = {deviceId} AND (at < {cutoff} OR id IN (
                SELECT id FROM device_connection_events WHERE device_id = {deviceId} ORDER BY at DESC, id DESC OFFSET {Keep}))
            """, ct);
    }

    /// <summary>所有设备 At 在 30 天前的都删掉（不再连上的设备不会走到 <see cref="TrimAsync"/>）。返回删了几行。</summary>
    public Task<int> PurgeAsync(DateTimeOffset now, CancellationToken ct)
    {
        var cutoff = now - Retention;
        return db.DeviceConnectionEvents.Where(e => e.At < cutoff).ExecuteDeleteAsync(ct);
    }

    private static DateTimeOffset Microseconds(DateTimeOffset at)
    {
        var ticks = at.UtcTicks;
        return new DateTimeOffset(ticks - ticks % 10, TimeSpan.Zero);
    }
}
