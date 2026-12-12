using System.Linq.Expressions;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using PrivateChat.Api.Domain;
using PrivateChat.Api.Features.Auth;
using PrivateChat.Api.Infrastructure;
using PrivateChat.Api.Infrastructure.Realtime;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Api.Features.Remote;

/// <summary>
/// 远程控制的业务规则（docs/DESIGN.md 4.8）：
/// - 谁能控：Admin / Member（孩子不行），且是设备主人或在设备的白名单里；谁能管（改名、白名单、PIN、吊销）：主人或管理员。
/// - 一台设备同一时间只有一个未结束的会话（数据库部分唯一索引兜底）；同一个人再点一次就顶掉自己之前那次。
/// - 默认要被控端点同意（30 秒）；输入设备的无人值守 PIN 则直接开始。PIN 连错 5 次锁 15 分钟。
/// - 免同意名单（主人或管理员按人勾选，默认为空）：名单里的人不用同意也不用 PIN，点了就开始。只能是主人自己或远程名单里的人。
/// - 状态迁移都是带条件的 UPDATE（WHERE 还没结束 / 还在等同意），同意、超时、挂断同时发生也只会有一个生效。
/// - 进行中的会话控制端断开超过 30 秒、被控端断开超过 90 秒就结束（RemoteMaintenanceWorker；被控端那边要扛住弱网上 90 秒以内的中断，见 AgentKeepAlive）。
/// </summary>
public sealed class RemoteService(AppDbContext db, AgentRegistry agents, RemoteRelay relay, RemoteRealtimeStore realtime, CloudflareRealtimeClient cloudflare, RemoteNotifier notifier, ILogger<RemoteService> logger)
{
    public static readonly TimeSpan ConsentTimeout = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan AbsentTimeout = TimeSpan.FromSeconds(30);
    /// <summary>被控端的数据通道断开多久会话才结束（0.8.21 起 90 秒，和被控端重连的时限 SessionRunner.ReconnectWindow 一样长）。</summary>
    public static readonly TimeSpan AgentAbsentTimeout = TimeSpan.FromSeconds(90);
    public const int MaxPinFailures = 5;
    public static readonly TimeSpan PinLockout = TimeSpan.FromMinutes(15);
    private static readonly PasswordHasher<Device> PinHasher = new();

    // ---- 权限 ----

    public static List<Guid> AllowedOf(Device d)
    {
        try { return JsonSerializer.Deserialize<List<Guid>>(d.AllowedControllers) ?? []; }
        catch (JsonException) { return []; }
    }

    public static List<Guid> TrustedOf(Device d)
    {
        try { return JsonSerializer.Deserialize<List<Guid>>(d.TrustedControllers) ?? []; }
        catch (JsonException) { return []; }
    }

    public static bool CanManage(Device d, Guid me, UserRole role) => d.UserId == me || role == UserRole.Admin;

    public static bool CanControl(Device d, Guid me, UserRole role)
        => role != UserRole.Child && (d.UserId == me || AllowedOf(d).Contains(me));

    /// <summary>在免同意名单里、而且现在还能控这台电脑（被移出远程名单、降为孩子的，名单里留着名字也不算）。</summary>
    public static bool IsTrusted(Device d, Guid me, UserRole role) => CanControl(d, me, role) && TrustedOf(d).Contains(me);

    private async Task<Device> VisibleDeviceAsync(Guid id, Guid me, UserRole role, CancellationToken ct)
    {
        var device = await db.Devices.FirstOrDefaultAsync(d => d.Id == id && d.Kind == DeviceKind.Agent && d.RevokedAt == null, ct);
        if (device is null || !(CanControl(device, me, role) || CanManage(device, me, role))) throw ApiException.NotFound("设备");
        return device;
    }

    // ---- 设备 ----

    public async Task<List<DeviceDto>> ListDevicesAsync(Guid me, UserRole role, CancellationToken ct)
    {
        var devices = await db.Devices.AsNoTracking()
            .Where(d => d.Kind == DeviceKind.Agent && d.RevokedAt == null)
            .OrderBy(d => d.CreatedAt)
            .ToListAsync(ct);
        var visible = devices.Where(d => CanControl(d, me, role) || CanManage(d, me, role)).ToList();
        var ids = visible.Select(d => d.Id).ToList();
        var open = await db.RemoteSessions.AsNoTracking().Where(s => ids.Contains(s.TargetDeviceId) && s.EndedAt == null).ToListAsync(ct);
        return [.. visible.Select(d => ToDto(d, me, role, open.FirstOrDefault(s => s.TargetDeviceId == d.Id)))];
    }

    private DeviceDto ToDto(Device d, Guid me, UserRole role, RemoteSession? open)
    {
        var entry = agents.Get(d.Id);
        var manage = CanManage(d, me, role);
        return new DeviceDto(
            d.Id, d.Name, d.Platform, d.UserId, entry is not null, d.LastSeenAt, d.CreatedAt, d.AgentVersion, d.Os,
            [.. (entry?.Report?.Screens ?? []).Select(s => new ScreenDto(s.Width, s.Height, s.Primary))],
            CanControl(d, me, role), manage, manage ? AllowedOf(d) : null,
            d.UnattendedPinHash is not null, manage && d.PinLockedUntil > DateTimeOffset.UtcNow ? d.PinLockedUntil : null,
            open is null ? null : RemoteSessionDto.From(open, d, includeSecure: manage || open.ControllerUserId == me),
            IsTrusted(d, me, role), manage ? TrustedOf(d) : null,
            d.AgentMode, entry?.Report?.Features?.ToList(), manage ? (RemoteSecureDesktopLevel?)d.AgentSecureCeiling : null,
            manage ? DeviceLevel(d.SecureDesktopLevel) : RemoteSecureDesktopLevel.Follow);
    }

    private static RemoteSecureDesktopLevel DeviceLevel(string? level) => level is null
        ? RemoteSecureDesktopLevel.Follow
        : Enum.TryParse<RemoteSecureDesktopLevel>(level, out var value) && Enum.IsDefined(value)
            ? value : RemoteSecureDesktopLevel.None;

    private static int ServerLevel(RemoteSecureDesktopLevel level)
        => level == RemoteSecureDesktopLevel.Follow ? (int)SecureDesktopLevel.LockScreen : (int)level;

    public async Task<DeviceDto> UpdateDeviceAsync(Guid me, UserRole role, Guid id, UpdateDeviceRequest req, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var device = await db.Devices.FromSqlInterpolated($"SELECT * FROM devices WHERE id = {id} FOR UPDATE")
            .SingleOrDefaultAsync(d => d.Kind == DeviceKind.Agent && d.RevokedAt == null, ct);
        if (device is null || !(CanControl(device, me, role) || CanManage(device, me, role))) throw ApiException.NotFound("设备");
        if (!CanManage(device, me, role)) throw ApiException.Forbidden("只有电脑的主人或管理员可以修改");

        if (req.Name is { } name)
        {
            name = name.Trim();
            if (name.Length is 0 or > 64) throw ApiException.BadRequest("名称 1 到 64 个字");
            device.Name = name;
        }
        if (req.AllowedControllers is { } allowed)
        {
            var wanted = allowed.Distinct().Where(u => u != device.UserId).ToList();
            var valid = await db.Users.Where(u => wanted.Contains(u.Id) && u.DisabledAt == null && u.Role != UserRole.Child).Select(u => u.Id).ToListAsync(ct);
            if (valid.Count != wanted.Count) throw ApiException.BadRequest("名单里有不存在、已停用或孩子账号的成员");
            device.AllowedControllers = JsonSerializer.Serialize(wanted);
        }
        // 免同意名单：只能是主人自己或（这次改完之后的）远程名单里的人；没给就只把已经不在远程名单里的人清出去
        if (req.TrustedControllers is not null || req.AllowedControllers is not null)
        {
            var allowedNow = AllowedOf(device);
            var eligible = (Guid u) => u == device.UserId || allowedNow.Contains(u);
            List<Guid> trusted;
            if (req.TrustedControllers is { } wantedTrusted)
            {
                trusted = [.. wantedTrusted.Distinct()];
                if (!trusted.All(eligible)) throw ApiException.BadRequest("免同意名单里只能是电脑的主人或远程名单里的人");
                var added = trusted.Except(TrustedOf(device)).ToList();
                var valid = await db.Users.CountAsync(u => added.Contains(u.Id) && u.DisabledAt == null && u.Role != UserRole.Child, ct);
                if (valid != added.Count) throw ApiException.BadRequest("免同意名单里有不存在、已停用或孩子账号的成员");
            }
            else
            {
                trusted = [.. TrustedOf(device).Where(eligible)];
            }
            device.TrustedControllers = JsonSerializer.Serialize(trusted);
        }
        var pinChanged = req.ClearPin == true || req.Pin is not null;
        if (req.ClearPin == true)
        {
            device.UnattendedPinHash = null;
            device.PinFailures = 0;
            device.PinLockedUntil = null;
        }
        else if (req.Pin is { } pin)
        {
            if (pin.Length is < 6 or > 12 || !pin.All(char.IsAsciiDigit)) throw ApiException.BadRequest("PIN 为 6 到 12 位数字");
            device.UnattendedPinHash = PinHasher.HashPassword(device, pin);
            device.PinFailures = 0;
            device.PinLockedUntil = null;
        }
        if (req.SecureDesktopLevel is { } level)
        {
            if (!Enum.IsDefined(level)) throw ApiException.BadRequest("锁屏和管理员确认的设置无效");
            device.SecureDesktopLevel = level == RemoteSecureDesktopLevel.Follow ? null : level.ToString();
        }
        // 一台电脑最多一次远程。锁住仍在用的会话，挂断或维护超时先发生时不再改它。
        var open = await db.RemoteSessions.FromSqlInterpolated(
            $"SELECT * FROM remote_sessions WHERE target_device_id = {id} AND ended_at IS NULL FOR UPDATE").SingleOrDefaultAsync(ct);
        AgentSessionRequest? refresh = null;
        if (open is not null)
        {
            var controller = await db.Users.AsNoTracking().SingleAsync(u => u.Id == open.ControllerUserId, ct);
            var before = open.SecureDesktopLevel;
            if (req.SecureDesktopLevel is { } setting)
                open.SecureDesktopLevel = Math.Min(before, ServerLevel(setting));
            if (Disallowed(open, device, controller.Role, controller.DisabledAt)
                || (pinChanged && open.Consent == RemoteConsentType.Unattended))
            {
                open.State = RemoteSessionState.Ended;
                open.EndedAt = DateTimeOffset.UtcNow;
                open.EndReason = "stopped";
            }
            else if (open.SecureDesktopLevel < before && open.State == RemoteSessionState.Active)
                refresh = ToAgentRequest(open, controller.DisplayName, null);
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        if (open?.EndedAt is not null) await AfterEndedAsync(open.Id, "stopped");
        if (refresh is not null) await notifier.SessionRequestedAsync(id, refresh);
        await notifier.DeviceChangedAsync(device.Id);
        return ToDto(device, me, role, open?.EndedAt is null ? open : null);
    }

    /// <summary>
    /// 成员角色或停用状态变了，结束他不再有权使用的会话。
    /// </summary>
    public async Task EndDisallowedAsync(Guid controllerId)
    {
        var rows = await (from s in db.RemoteSessions.AsNoTracking()
                          join d in db.Devices.AsNoTracking() on s.TargetDeviceId equals d.Id
                          join u in db.Users.AsNoTracking() on s.ControllerUserId equals u.Id
                          where s.EndedAt == null && s.ControllerUserId == controllerId
                          select new { Session = s, Device = d, u.Role, u.DisabledAt }).ToListAsync();
        foreach (var r in rows)
        {
            var s = r.Session;
            if (Disallowed(s, r.Device, r.Role, r.DisabledAt))
                await EndCoreAsync(s.Id, "stopped");
        }
    }

    private static bool Disallowed(RemoteSession s, Device d, UserRole role, DateTimeOffset? disabledAt)
        => disabledAt is not null || d.RevokedAt is not null || !CanControl(d, s.ControllerUserId, role)
            || (s.Consent == RemoteConsentType.Trusted && !TrustedOf(d).Contains(s.ControllerUserId));

    /// <summary>吊销：令牌作废、正在进行的会话结束、断开 Agent。</summary>
    public async Task RevokeDeviceAsync(Guid me, UserRole role, Guid id, CancellationToken ct)
    {
        var device = await VisibleDeviceAsync(id, me, role, ct);
        if (!CanManage(device, me, role)) throw ApiException.Forbidden("只有电脑的主人或管理员可以移除");
        // 先告诉 Agent（它会删掉本地令牌、回到设备码登录），再作废令牌：反过来的话 Agent 下一个请求就被拒，收不到这条通知
        await notifier.RevokedAsync(id);
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            // 与发起远程用同一把设备行锁：吊销之后不会再冒出新会话
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM devices WHERE id = {id} FOR UPDATE", ct);
            device.RevokedAt = DateTimeOffset.UtcNow;
            device.TokenHash = null;
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        // 已经提交：后面的清理不受请求取消影响
        foreach (var open in await db.RemoteSessions.Where(s => s.TargetDeviceId == id && s.EndedAt == null).Select(s => s.Id).ToListAsync(CancellationToken.None))
            await EndCoreAsync(open, "revoked");
        // 稍后强制断开（Agent 自己不断开的话）：立刻断开时上面的通知可能还没送到
        _ = Task.Delay(TimeSpan.FromSeconds(2)).ContinueWith(_ => agents.Abort(id), TaskScheduler.Default);
        await notifier.DeviceChangedAsync(id);
    }

    // ---- 会话 ----

    public async Task<RemoteSessionDto> CreateSessionAsync(Guid me, UserRole role, CreateRemoteSessionRequest req, CancellationToken ct)
    {
        if (role == UserRole.Child) throw ApiException.Forbidden("孩子账号不能远程控制电脑");
        if (!Enum.IsDefined(req.Mode)) throw ApiException.BadRequest("模式无效");
        if (req.StartLine is not (null or "" or "relay" or "realtime")) throw ApiException.BadRequest("线路无效");
        var device = await db.Devices.AsNoTracking()
            .FirstOrDefaultAsync(d => d.Id == req.TargetDeviceId && d.Kind == DeviceKind.Agent && d.RevokedAt == null, ct);
        if (device is null || !(CanControl(device, me, role) || CanManage(device, me, role))) throw ApiException.NotFound("设备");
        if (!CanControl(device, me, role)) throw ApiException.Forbidden("你不在这台电脑的远程控制名单里，请让电脑的主人把你加进去");
        if (!agents.IsOnline(device.Id)) throw ApiException.Conflict("这台电脑现在不在线（没开机，或者远程协助程序没有运行）");

        var verifiedHash = string.IsNullOrEmpty(req.Pin) ? null : await VerifyPinAsync(device.Id, req.Pin, ct);

        var now = DateTimeOffset.UtcNow;
        RemoteSession session;
        List<Guid> replaced;
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            // 锁住设备行：同一台设备上的发起排队，"顶掉自己之前那次"和"别人正在用"的判断才可靠；
            // 锁里重新读一遍：刚被吊销、刚把我移出名单的，这里就拦下
            var fresh = await db.Devices.FromSqlInterpolated($"SELECT * FROM devices WHERE id = {device.Id} AND revoked_at IS NULL FOR UPDATE")
                .AsNoTracking().SingleOrDefaultAsync(ct) ?? throw ApiException.NotFound("设备");
            if (!CanControl(fresh, me, role)) throw ApiException.Forbidden("你不在这台电脑的远程控制名单里，请让电脑的主人把你加进去");
            // 不用等同意的两种情况：输对了 PIN，或者（按锁里读到的）我在免同意名单里。刚被移出名单的，这次就回到等同意
            if (verifiedHash is not null && fresh.UnattendedPinHash != verifiedHash)
                throw ApiException.Forbidden("无人值守 PIN 已更改，请重新发起远程");
            var consent = verifiedHash is not null ? RemoteConsentType.Unattended
                : IsTrusted(fresh, me, role) ? RemoteConsentType.Trusted
                : RemoteConsentType.Prompt;
            var immediate = consent != RemoteConsentType.Prompt;
            session = new RemoteSession
            {
                ControllerUserId = me,
                TargetDeviceId = device.Id,
                Mode = req.Mode,
                Consent = consent,
                SecureDesktopLevel = ServerLevel(DeviceLevel(fresh.SecureDesktopLevel)),
                State = immediate ? RemoteSessionState.Active : RemoteSessionState.Pending,
                StartedAt = now,
                ExpiresAt = now + ConsentTimeout,
                AcceptedAt = immediate ? now : null,
            };
            var open = await db.RemoteSessions.Where(s => s.TargetDeviceId == device.Id && s.EndedAt == null).ToListAsync(ct);
            if (open.FirstOrDefault(s => s.ControllerUserId != me) is { } busy)
            {
                var who = await db.Users.Where(u => u.Id == busy.ControllerUserId).Select(u => u.DisplayName).FirstOrDefaultAsync(ct) ?? "其他家人";
                throw ApiException.Conflict($"{who}正在远程这台电脑，请稍后再试");
            }
            foreach (var old in open)
            {
                old.State = RemoteSessionState.Ended;
                old.EndedAt = now;
                old.EndReason = "replaced";
            }
            replaced = [.. open.Select(o => o.Id)];
            db.RemoteSessions.Add(session);
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                throw ApiException.Conflict("这台电脑正在被远程，请稍后再试");
            }
            await tx.CommitAsync(ct);
        }
        foreach (var id in replaced) await AfterEndedAsync(id, "replaced");

        var controller = await db.Users.Where(u => u.Id == me).Select(u => u.DisplayName).FirstAsync(ct);
        await notifier.SessionRequestedAsync(device.Id, ToAgentRequest(session, controller, string.IsNullOrEmpty(req.StartLine) ? null : req.StartLine));
        var dto = RemoteSessionDto.From(session, device);
        await notifier.SessionChangedAsync(dto);
        logger.LogInformation("远程控制：{User} 请求{Mode} 设备 {Device}（{Consent}）", me, req.Mode, device.Id, session.Consent);
        return dto;
    }

    /// <summary>
    /// 倒计时用相对秒数：被控电脑的时钟可能不准，不能拿服务器的绝对时间去减它自己的时间。
    /// 免同意名单（Trusted）按无人值守（Unattended）告诉 Agent：已经装出去的 Agent 不认识新值——枚举按字符串传，
    /// 解析不了整条通知就丢了——而它只看 Active 决定要不要弹窗。
    /// </summary>
    /// <summary>被控端问的：这台电脑上这次进行中的远程现在的档位（只降不升的那个；不是这台电脑的、已经结束的、没记档位的是 null）。</summary>
    public Task<int?> SessionLevelAsync(Guid deviceId, Guid sessionId, CancellationToken ct)
        => db.RemoteSessions.AsNoTracking()
            .Where(s => s.Id == sessionId && s.TargetDeviceId == deviceId && s.EndedAt == null && s.State == RemoteSessionState.Active)
            .Select(s => (int?)s.SecureDesktopLevel)
            .FirstOrDefaultAsync(ct);

    /// <summary>
    /// startLine：浏览器这次打算从哪条线路开始。只在创建会话当场推送时有；会话没有存这一列（不加迁移），
    /// 被控端重连后补发（OpenRequestsAsync）、档位降低后的刷新都给空，被控端按"不知道"处理，回到自己去问的老路径。
    /// FastLineAvailable 每次都带：它只取决于服务器有没有配 Cloudflare Realtime，和会话无关。
    /// </summary>
    private AgentSessionRequest ToAgentRequest(RemoteSession s, string controllerName, string? startLine)
        => new(s.Id, controllerName, s.Mode,
            s.Consent == RemoteConsentType.Trusted ? RemoteConsentType.Unattended : s.Consent,
            s.ExpiresAt, s.State == RemoteSessionState.Active,
            Math.Max(0, (int)Math.Floor((s.ExpiresAt - DateTimeOffset.UtcNow).TotalSeconds)),
            s.SecureDesktopLevel, s.AllowUac, cloudflare.IsConfigured, startLine);

    /// <summary>在设备行锁里校验 PIN：并发猜 PIN 也只能一个个来，错满 5 次立刻锁上。</summary>
    private async Task<string> VerifyPinAsync(Guid deviceId, string pin, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        string? verifiedHash = null;
        int left;
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            var d = await db.Devices.FromSqlInterpolated($"SELECT * FROM devices WHERE id = {deviceId} FOR UPDATE").SingleAsync(ct);
            if (d.UnattendedPinHash is null) throw ApiException.BadRequest("这台电脑没有设置无人值守 PIN，请等对方点同意");
            if (d.PinLockedUntil is { } expired && expired <= now) d.PinLockedUntil = null;
            if (d.PinLockedUntil is { } until && until > now)
                throw new ApiException(429, "PIN 错误次数太多", $"请 {Math.Ceiling((until - now).TotalMinutes)} 分钟后再试");
            if (PinHasher.VerifyHashedPassword(d, d.UnattendedPinHash, pin) != PasswordVerificationResult.Failed)
            {
                verifiedHash = d.UnattendedPinHash;
                d.PinFailures = 0;
                d.PinLockedUntil = null;
            }
            else if (++d.PinFailures >= MaxPinFailures)
            {
                d.PinFailures = 0;
                d.PinLockedUntil = now + PinLockout;
            }
            left = d.PinLockedUntil is { } locked && locked > now ? 0 : MaxPinFailures - d.PinFailures;
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        db.ChangeTracker.Clear();
        if (verifiedHash is null)
            throw left > 0
                ? ApiException.Forbidden($"PIN 不正确，还可以再试 {left} 次")
                : new ApiException(429, "PIN 错误次数太多", $"已锁定 {PinLockout.TotalMinutes:0} 分钟");
        return verifiedHash;
    }

    /// <summary>被控端 Agent 回复同意 / 拒绝。</summary>
    public async Task<RemoteSessionDto> ConsentAsync(Guid deviceId, Guid sessionId, bool accept, bool allowUac, CancellationToken ct)
    {
        _ = await db.RemoteSessions.AsNoTracking().FirstOrDefaultAsync(s => s.Id == sessionId && s.TargetDeviceId == deviceId, ct)
            ?? throw ApiException.NotFound("会话");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM devices WHERE id = {deviceId} FOR UPDATE", ct);
        var now = DateTimeOffset.UtcNow;
        var pending = db.RemoteSessions.Where(s => s.Id == sessionId && s.State == RemoteSessionState.Pending && s.EndedAt == null && s.ExpiresAt > now);
        var changed = accept
            ? await pending.ExecuteUpdateAsync(set => set
                .SetProperty(s => s.State, RemoteSessionState.Active).SetProperty(s => s.AcceptedAt, now)
                .SetProperty(s => s.AllowUac, s => allowUac && s.Mode == RemoteSessionMode.Control
                    && s.SecureDesktopLevel >= (int)SecureDesktopLevel.UacWhenAsked), ct)
            : await pending.ExecuteUpdateAsync(set => set
                .SetProperty(s => s.State, RemoteSessionState.Ended).SetProperty(s => s.EndedAt, now).SetProperty(s => s.EndReason, "declined"), ct);
        if (changed == 0) throw ApiException.Conflict("这次请求已经结束了");
        await tx.CommitAsync(ct);
        if (!accept)
        {
            await AfterEndedAsync(sessionId, "declined");
            return await DtoAsync(sessionId);
        }
        var dto = await DtoAsync(sessionId);
        await notifier.SessionChangedAsync(dto);
        return dto;
    }

    public async Task<RemoteSessionDto> GetSessionAsync(ClaimsPrincipal user, Guid id, CancellationToken ct)
    {
        var (session, device) = await VisibleSessionAsync(user, id, ct);
        return RemoteSessionDto.From(session, device);
    }

    /// <summary>挂断：控制的人、被控的 Agent、设备主人、管理员都可以。</summary>
    public async Task<RemoteSessionDto> EndSessionAsync(ClaimsPrincipal user, Guid id, CancellationToken ct)
    {
        var (session, _) = await VisibleSessionAsync(user, id, ct);
        var reason = user.DeviceId() is not null ? "agent" : session.ControllerUserId == user.UserId() ? "controller" : "stopped";
        await EndCoreAsync(id, reason);
        return await DtoAsync(id);
    }

    private async Task<(RemoteSession, Device)> VisibleSessionAsync(ClaimsPrincipal user, Guid id, CancellationToken ct)
    {
        var row = await (from s in db.RemoteSessions.AsNoTracking()
                         join d in db.Devices.AsNoTracking() on s.TargetDeviceId equals d.Id
                         where s.Id == id
                         select new { s, d }).FirstOrDefaultAsync(ct) ?? throw ApiException.NotFound("会话");
        var me = user.UserId();
        var visible = user.DeviceId() is { } deviceId
            ? deviceId == row.s.TargetDeviceId
            : row.s.ControllerUserId == me || row.d.UserId == me || user.Role() == UserRole.Admin;
        if (!visible) throw ApiException.NotFound("会话");
        return (row.s, row.d);
    }

    public async Task<RemoteSessionPageDto> ListSessionsAsync(Guid me, UserRole role, DateTimeOffset? before, int limit, CancellationToken ct)
    {
        limit = Math.Clamp(limit, 1, 100);
        var q = from s in db.RemoteSessions.AsNoTracking()
                join d in db.Devices.AsNoTracking() on s.TargetDeviceId equals d.Id
                select new { s, d };
        if (role != UserRole.Admin) q = q.Where(x => x.s.ControllerUserId == me || x.d.UserId == me);
        if (before is { } b) q = q.Where(x => x.s.StartedAt < b);
        var rows = await q.OrderByDescending(x => x.s.StartedAt).Take(limit + 1).ToListAsync(ct);
        var items = rows.Take(limit).Select(x => RemoteSessionDto.From(x.s, x.d)).ToList();
        return new RemoteSessionPageDto(items, rows.Count > limit ? items[^1].StartedAt : null);
    }

    /// <summary>
    /// Agent 连上来时补发未结束的会话（请求发出时它恰好在重连、或服务器还记着它的旧连接）：
    /// 等同意的再弹一次窗，进行中的（无人值守）直接连数据面。Agent 对已经在跑的会话会忽略重复的通知。
    /// </summary>
    public async Task<List<AgentSessionRequest>> OpenRequestsAsync(Guid deviceId, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var rows = await (from s in db.RemoteSessions.AsNoTracking()
                          join u in db.Users.AsNoTracking() on s.ControllerUserId equals u.Id
                          where s.TargetDeviceId == deviceId && s.EndedAt == null
                                && (s.State == RemoteSessionState.Active || (s.State == RemoteSessionState.Pending && s.ExpiresAt > now))
                          select new { s, u.DisplayName }).ToListAsync(ct);
        return [.. rows.Select(r => ToAgentRequest(r.s, r.DisplayName, null))];
    }

    /// <summary>带条件地结束：已经结束的不动。返回这次是否真的结束了它。通知不受调用方取消影响。</summary>
    public async Task<bool> EndCoreAsync(Guid id, string reason, Expression<Func<RemoteSession, bool>>? only = null, string? missing = null, int? absentMs = null)
    {
        var now = DateTimeOffset.UtcNow;
        var target = db.RemoteSessions.Where(s => s.Id == id && s.EndedAt == null);
        if (only is not null) target = target.Where(only);
        var changed = await target.ExecuteUpdateAsync(set => set
            .SetProperty(s => s.State, RemoteSessionState.Ended)
            .SetProperty(s => s.EndedAt, now)
            .SetProperty(s => s.EndReason, reason)
            .SetProperty(s => s.EndMissing, missing)
            .SetProperty(s => s.EndAbsentMs, absentMs));
        if (changed == 0) return false;
        if (missing is not null) logger.LogInformation("远程控制会话 {Session} 因缺席结束：缺 {Missing}，缺席 {AbsentMs} 毫秒", id, missing, absentMs);
        await AfterEndedAsync(id, reason);
        return true;
    }

    private async Task AfterEndedAsync(Guid id, string reason)
    {
        var bytes = await relay.CloseAsync(id);
        realtime.Close(id); // 快速线路在 Cloudflare 那边的轨道也关掉
        if (bytes > 0) await db.RemoteSessions.Where(s => s.Id == id).ExecuteUpdateAsync(set => set.SetProperty(s => s.BytesRelayed, s => s.BytesRelayed + bytes));
        var dto = await DtoAsync(id);
        await notifier.SessionEndedAsync(dto.TargetDeviceId, new AgentSessionEnded(id, reason));
        await notifier.SessionChangedAsync(dto);
        logger.LogInformation("远程控制会话 {Session} 结束：{Reason}，转发 {Bytes} 字节", id, reason, bytes);
    }

    private async Task<RemoteSessionDto> DtoAsync(Guid id)
    {
        var row = await (from s in db.RemoteSessions.AsNoTracking()
                         join d in db.Devices.AsNoTracking() on s.TargetDeviceId equals d.Id
                         where s.Id == id
                         select new { s, d }).FirstAsync();
        return RemoteSessionDto.From(row.s, row.d);
    }

    // ---- 维护 ----

    public async Task SweepAsync(DateTimeOffset now, CancellationToken ct)
    {
        var expired = await db.RemoteSessions
            .Where(s => s.EndedAt == null && s.State == RemoteSessionState.Pending && s.ExpiresAt <= now)
            .Select(s => s.Id).ToListAsync(ct);
        // 只结束仍在等同意的：与同意同时发生时，已经被同意的不能再被当成超时结束
        foreach (var id in expired) await EndCoreAsync(id, "timeout", s => s.State == RemoteSessionState.Pending && s.ExpiresAt <= now);

        var active = await db.RemoteSessions.AsNoTracking()
            .Where(s => s.EndedAt == null && s.State == RemoteSessionState.Active)
            .Select(s => new { s.Id, s.Mode }).ToListAsync(ct);
        foreach (var s in active)
        {
            var p = relay.Track(s.Id, s.Mode);
            var agentGone = !p.Agent && now - p.AgentAbsentSince > AgentAbsentTimeout;
            var controllerGone = !p.Controller && now - p.ControllerAbsentSince > AbsentTimeout;
            if (!agentGone && !controllerGone) continue;
            // 结束原因的值不变（界面和被控端都在用），缺的是哪一端另记，复盘时才分得清
            var missing = agentGone && controllerGone ? "both" : agentGone ? "agent" : "controller";
            var absent = TimeSpan.FromTicks(Math.Max(agentGone ? (now - p.AgentAbsentSince).Ticks : 0, controllerGone ? (now - p.ControllerAbsentSince).Ticks : 0));
            await EndCoreAsync(s.Id, "disconnected", null, missing, (int)Math.Min(int.MaxValue, absent.TotalMilliseconds));
        }

        // 中继里还挂着、会话却已结束的（结束和连上恰好同时发生）：关掉
        var tracked = relay.Sessions.Except(active.Select(a => a.Id)).ToList();
        if (tracked.Count > 0)
            foreach (var id in await db.RemoteSessions.Where(s => tracked.Contains(s.Id) && s.EndedAt != null).Select(s => s.Id).ToListAsync(ct))
                await relay.CloseAsync(id);
    }

    public Task TouchAsync(Guid deviceId)
        => db.Devices.Where(d => d.Id == deviceId).ExecuteUpdateAsync(set => set.SetProperty(d => d.LastSeenAt, DateTimeOffset.UtcNow));
}
