using Microsoft.EntityFrameworkCore;
using PrivateChat.Api.Infrastructure;

namespace PrivateChat.Api.Features.Telemetry;

/// <summary>网页上报的一个事件：代码和这一批里它出现了几次。</summary>
public sealed record ClientEventItem(string? Code, int Count);

/// <summary>POST /api/telemetry/client-events 的请求体。</summary>
public sealed record ClientEventsReport(string? Build, string? Browser, string? Platform, List<ClientEventItem>? Events);

/// <summary>管理员看的一行（只带显示名，不带邮箱）。</summary>
public sealed record ClientEventDto(
    Guid UserId, string DisplayName, DateOnly Day, string Build, string Browser, string Platform, string Code, int Count,
    DateTimeOffset FirstAt, DateTimeOffset LastAt);

/// <summary>
/// 页面事件（见 docs/DESIGN.md）：
/// - 存什么：按"用户 + 日期 + 网页构建 + 浏览器 + 代码"计数，只有固定形状的代码（<see cref="ClientEventSanitizer"/>）。
/// - 谁能写：任何登录的人（设备令牌在认证那一步就进不来）；请求体要是 JSON，跨站表单发不了，当作防伪造。
/// - 防灌：一个用户一天最多 200 个不同的代码，多的丢掉；一次最多 50 条。
/// - 谁能看：只有管理员。留 30 天（<see cref="PurgeAsync"/>，由遥测清理循环调）。
/// </summary>
public sealed class ClientEventService(AppDbContext db, ILogger<ClientEventService> logger)
{
    public const int MaxEventsPerRequest = 50;
    public const int MaxCodesPerUserPerDay = 200;
    public const int DefaultDays = 30;
    public const int MaxRows = 1000;
    public static readonly TimeSpan Retention = TimeSpan.FromDays(30);

    /// <summary>清理后写库；返回收下的条数。</summary>
    public async Task<int> ReportAsync(Guid userId, ClientEventsReport report, DateTimeOffset now, CancellationToken ct)
    {
        // 同一个代码在一批里出现几次就合起来；超出 50 条的后面的不要
        var merged = new Dictionary<string, int>();
        foreach (var item in (report.Events ?? []).Take(MaxEventsPerRequest))
        {
            if (item is null || ClientEventSanitizer.Code(item.Code) is not { } code) continue;
            merged[code] = Math.Min(merged.GetValueOrDefault(code) + ClientEventSanitizer.Count(item.Count), ClientEventSanitizer.MaxCount);
        }
        if (merged.Count == 0) return 0;

        var build = ClientEventSanitizer.BuildOf(report.Build);
        var browser = ClientEventSanitizer.Text(report.Browser);
        var platform = ClientEventSanitizer.Text(report.Platform);
        var day = DateOnly.FromDateTime(now.UtcDateTime);

        // 同一用户的不同页面可能同时上报。先锁用户再查当天额度，整批一起提交，避免重试重复计数。
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT id FROM users WHERE id = {userId} FOR NO KEY UPDATE", ct);
        var known = (await db.ClientEvents.AsNoTracking().Where(e => e.UserId == userId && e.Day == day)
            .Select(e => e.Code).Distinct().ToListAsync(ct)).ToHashSet();
        var accepted = 0;
        foreach (var (code, count) in merged)
        {
            if (!known.Contains(code))
            {
                if (known.Count >= MaxCodesPerUserPerDay) continue;
                known.Add(code);
            }
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO client_events (user_id, day, build, browser, platform, code, count, first_at, last_at)
                VALUES ({userId}, {day}, {build}, {browser}, {platform}, {code}, {count}, {now}, {now})
                ON CONFLICT (user_id, day, build, browser, code) DO UPDATE
                SET count = LEAST(client_events.count + excluded.count, 1000000),
                    first_at = LEAST(client_events.first_at, excluded.first_at),
                    last_at = GREATEST(client_events.last_at, excluded.last_at), platform = excluded.platform
                """, ct);
            accepted++;
        }
        await tx.CommitAsync(ct);
        logger.LogDebug("页面事件：用户 {User} 报了 {Count} 种", userId, accepted);
        return accepted;
    }

    /// <summary>最近 days 天（1–90）最后出现过的事件，新的在前，最多 1000 行。</summary>
    public async Task<List<ClientEventDto>> ListAsync(int days, DateTimeOffset now, CancellationToken ct)
    {
        days = Math.Clamp(days, 1, 90);
        var since = now - TimeSpan.FromDays(days);
        return await (from e in db.ClientEvents.AsNoTracking()
                      join u in db.Users.AsNoTracking() on e.UserId equals u.Id
                      where e.LastAt >= since
                      orderby e.LastAt descending
                      select new ClientEventDto(e.UserId, u.DisplayName, e.Day, e.Build, e.Browser, e.Platform, e.Code, e.Count, e.FirstAt, e.LastAt))
            .Take(MaxRows).ToListAsync(ct);
    }

    /// <summary>删掉最后出现在 30 天前的行。返回删了几行。</summary>
    public Task<int> PurgeAsync(DateTimeOffset now, CancellationToken ct)
    {
        var cutoff = now - Retention;
        return db.ClientEvents.Where(e => e.LastAt < cutoff).ExecuteDeleteAsync(ct);
    }
}
