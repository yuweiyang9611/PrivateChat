using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using PrivateChat.Api.Domain;
using PrivateChat.Api.Features.Auth;
using PrivateChat.Api.Features.Notifications;
using PrivateChat.Api.Infrastructure;
using PrivateChat.Contracts.Calls;

namespace PrivateChat.Api.Features.Calls;

/// <summary>管理员的通话诊断：网页上"复制通话诊断数据"拿它的 JSON 原样放进剪贴板。</summary>
public sealed record CallTelemetryListDto(DateTimeOffset GeneratedAt, List<CallTelemetryCallDto> Calls);

/// <param name="IsRoom">客厅（常驻会议室）：它从不结束，Devices 里是保留期内每一次进出（新的在前）。</param>
/// <param name="DurationSeconds">接通到结束（还没结束的到现在）；没接通、客厅为空。</param>
/// <param name="RingPush">响铃推送的结果；没响过铃、旧通话为空。</param>
public sealed record CallTelemetryCallDto(
    Guid Id, CallType Type, bool IsRoom, DateTimeOffset StartedAt, DateTimeOffset? AnsweredAt, DateTimeOffset? EndedAt,
    int? DurationSeconds, CallEndReason? EndReason, CallTelemetryUserDto StartedBy, PushDeliverySummary? RingPush,
    List<CallTelemetryDeviceDto> Devices);

/// <summary>只给 Id 和显示名，不给邮箱。</summary>
public sealed record CallTelemetryUserDto(Guid Id, string DisplayName);

/// <summary>
/// 一台设备在这通通话里的一份：重连产生的几行按 replaces_id 连起来算一台。
/// Client 是最新那一行（网页每次都报整通的累计）的；Leaves 是每一行服务器记的离开，旧的在前。
/// </summary>
/// <param name="ParticipantIds">这台设备用过的参与者行，旧的在前。</param>
/// <param name="JoinedAt">第一次加入。</param>
/// <param name="LeftAt">最后一行离开的时刻；还在通话里为空。</param>
public sealed record CallTelemetryDeviceDto(
    CallTelemetryUserDto User, List<Guid> ParticipantIds, DateTimeOffset JoinedAt, DateTimeOffset? LeftAt,
    CallTelemetryReport? Client, DateTimeOffset? ReportedAt, List<CallTelemetryLeaveDto> Leaves);

public sealed record CallTelemetryLeaveDto(Guid ParticipantId, string Reason, string? Via, DateTimeOffset At);

/// <summary>参与者行里诊断要用的几列（call_participants 和客厅归档表都折成这个）。</summary>
public sealed record CallTelemetryRow(Guid Id, Guid UserId, Guid? ReplacesId, DateTimeOffset JoinedAt, DateTimeOffset? LeftAt, string? Telemetry);

/// <summary>按 replaces_id 把重连产生的几行折成一台设备。纯函数，单元测试直接调。</summary>
public static class CallTelemetryFold
{
    /// <summary>
    /// 连通的算一组（重连响应丢了再重试时，同一个旧行会被两行指着，也还是一台设备）；只连同一个人的行。
    /// 指向的行不在了（客厅里没遥测的行不归档）就从这里断开，各算各的。新的在前（按最后一次加入）。
    /// </summary>
    public static List<(List<CallTelemetryRow> Rows, CallTelemetryDocument Latest, CallTelemetryRow LatestRow)> Devices(IReadOnlyList<CallTelemetryRow> rows)
    {
        var byId = rows.GroupBy(r => r.Id).ToDictionary(g => g.Key, g => g.First());
        var parent = byId.Keys.ToDictionary(id => id, id => id);
        Guid Find(Guid id)
        {
            while (parent[id] != id) id = parent[id] = parent[parent[id]];
            return id;
        }
        foreach (var r in byId.Values)
            if (r.ReplacesId is { } prev && byId.TryGetValue(prev, out var old) && old.UserId == r.UserId)
                parent[Find(r.Id)] = Find(prev);

        return byId.Values.GroupBy(r => Find(r.Id))
            .Select(g =>
            {
                var ordered = g.OrderBy(r => r.JoinedAt).ThenBy(r => r.Id).ToList();
                var latestRow = ordered[^1];
                // 最新那一行还没来得及报（刚重连上）时退到上一份：那是被顶掉之前的累计，比空着有用
                var latest = ordered.AsEnumerable().Reverse().Select(r => CallTelemetryStore.Read(r.Telemetry)).FirstOrDefault(d => d.Client is not null)
                             ?? CallTelemetryStore.Read(latestRow.Telemetry);
                return (Rows: ordered, Latest: latest, LatestRow: latestRow);
            })
            .OrderByDescending(d => d.LatestRow.JoinedAt).ToList();
    }
}

/// <summary>读最近的通话和它们的遥测（管理员用）。</summary>
public static class CallTelemetryReader
{
    public const int DefaultLimit = 20;
    /// <summary>客厅一次最多给这么多台设备（每次进出算一台），免得几个月的进出把剪贴板撑爆。</summary>
    public const int MaxRoomDevices = 100;

    public static async Task<CallTelemetryListDto> ListAsync(AppDbContext db, int limit, DateTimeOffset now, CancellationToken ct)
    {
        limit = Math.Clamp(limit, 1, 100);
        var calls = await db.CallSessions.AsNoTracking().Where(c => c.RoomSlug == null)
            .OrderByDescending(c => c.StartedAt).Take(limit).ToListAsync(ct);
        var rooms = await db.CallSessions.AsNoTracking().Where(c => c.RoomSlug != null).ToListAsync(ct);
        var callIds = calls.Select(c => c.Id).ToList();
        var roomIds = rooms.Select(c => c.Id).ToList();
        var allIds = callIds.Concat(roomIds).ToList();

        var live = await db.CallParticipants.AsNoTracking().Where(p => allIds.Contains(p.CallId))
            .Select(p => new { p.CallId, Row = new CallTelemetryRow(p.Id, p.UserId, p.ReplacesId, p.JoinedAt, p.LeftAt, p.Telemetry) })
            .ToListAsync(ct);
        var archived = await db.CallParticipantArchive.AsNoTracking().Where(a => roomIds.Contains(a.CallId))
            .Select(a => new { a.CallId, Row = new CallTelemetryRow(a.Id, a.UserId, a.ReplacesId, a.JoinedAt, a.LeftAt, a.Telemetry) })
            .ToListAsync(ct);
        var rowsByCall = live.Concat(archived).GroupBy(x => x.CallId).ToDictionary(g => g.Key, g => g.Select(x => x.Row).ToList());

        var userIds = calls.Concat(rooms).Select(c => c.StartedBy).Concat(rowsByCall.Values.SelectMany(r => r).Select(r => r.UserId)).Distinct().ToList();
        var names = await db.Users.AsNoTracking().Where(u => userIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.DisplayName, ct);
        CallTelemetryUserDto User(Guid id) => new(id, names.GetValueOrDefault(id) ?? "");

        var result = new List<(DateTimeOffset SortAt, CallTelemetryCallDto Dto)>();
        foreach (var c in calls.Concat(rooms))
        {
            var isRoom = c.RoomSlug is not null;
            var devices = CallTelemetryFold.Devices(rowsByCall.GetValueOrDefault(c.Id) ?? []);
            // 客厅只在保留期里有进出时才列出来，按最近一次进入排
            if (isRoom && devices.Count == 0) continue;
            if (isRoom) devices = devices.Take(MaxRoomDevices).ToList();
            int? duration = !isRoom && c.AnsweredAt is { } answered ? (int)Math.Max(0, ((c.EndedAt ?? now) - answered).TotalSeconds) : null;
            var dto = new CallTelemetryCallDto(
                c.Id, c.Type, isRoom, c.StartedAt, c.AnsweredAt, c.EndedAt, duration, c.EndReason, User(c.StartedBy),
                CallDiagnosticsStore.Read(c.Diagnostics).RingPush,
                devices.Select(d => new CallTelemetryDeviceDto(
                    User(d.LatestRow.UserId), d.Rows.Select(r => r.Id).ToList(), d.Rows[0].JoinedAt, d.LatestRow.LeftAt,
                    d.Latest.Client, d.Latest.ReportedAt,
                    d.Rows.Select(r => (r.Id, Server: CallTelemetryStore.Read(r.Telemetry).Server))
                        .Where(x => x.Server is not null)
                        .Select(x => new CallTelemetryLeaveDto(x.Id, x.Server!.Reason, x.Server.Via, x.Server.At)).ToList()))
                    .ToList());
            result.Add((isRoom ? devices[0].LatestRow.JoinedAt : c.StartedAt, dto));
        }
        return new CallTelemetryListDto(now, result.OrderByDescending(x => x.SortAt).Take(limit).Select(x => x.Dto).ToList());
    }
}

/// <summary>
/// 管理员看通话遥测（通话页上的"复制通话诊断数据"）。和远程协助的诊断一样：只有管理员，设备令牌不行。
/// </summary>
[ApiController]
[Authorize(Policy = AuthPolicies.Admin)]
public sealed class CallTelemetryController(AppDbContext db) : ControllerBase
{
    /// <summary>最近 limit 通（1–100，默认 20）通话，新的在前；客厅按最近一次进出排在里面。每通带每台设备的遥测和响铃推送结果。</summary>
    [HttpGet("/api/telemetry/calls")]
    public Task<CallTelemetryListDto> List(CancellationToken ct, [FromQuery] int limit = CallTelemetryReader.DefaultLimit)
    {
        // 设备令牌带着主人的身份和角色：管理员自己那台电脑上的令牌也过得了 Admin 策略（照 TelemetryController 再拦一道）
        if (User.DeviceId() is not null) throw ApiException.Forbidden("设备不能查看遥测");
        return CallTelemetryReader.ListAsync(db, limit, DateTimeOffset.UtcNow, ct);
    }
}
