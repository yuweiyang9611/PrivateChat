using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PrivateChat.Api.Features.Auth;
using PrivateChat.Api.Features.Remote;
using PrivateChat.Api.Infrastructure;
using PrivateChat.Contracts.Calls;

namespace PrivateChat.Api.Features.Calls;

/// <summary>
/// 通话接口（docs/DESIGN.md 4.5 与附录 A）。浏览器永远不拿 App Secret，所有 Cloudflare 调用经这里转发；
/// 状态变化经 SignalR 广播：IncomingCall / CallUpdated / ParticipantJoined / ParticipantLeft / ParticipantUpdated /
/// TrackPublished / TrackUnpublished / CallDeclined。孩子账号也可以打电话。
/// </summary>
[ApiController]
[Route("api/calls")]
[Authorize]
public sealed class CallsController(CallService calls) : ControllerBase
{
    /// <summary>通话功能是否可用（部署时填了 Cloudflare Realtime 凭据）以及前端要遵守的时间参数。</summary>
    [HttpGet("config")]
    public ActionResult<CallConfigDto> Config()
        => new CallConfigDto(calls.Enabled, (int)CallService.RingTimeout.TotalSeconds, CallService.HeartbeatSeconds);

    /// <summary>通话记录（我所在会话里的），新的在前。</summary>
    [HttpGet]
    public async Task<ActionResult<List<CallDto>>> History([FromQuery] Guid? conversationId, [FromQuery] int limit = 50, CancellationToken ct = default)
        => await calls.HistoryAsync(User.UserId(), conversationId, limit, ct);

    /// <summary>进行中的通话：响铃中的来电、可以加入的通话。</summary>
    [HttpGet("active")]
    public async Task<ActionResult<List<CallDto>>> Active(CancellationToken ct)
        => await calls.ActiveAsync(User.UserId(), ct);

    /// <summary>常驻会议室（客厅）及当前在里面的人。</summary>
    [HttpGet("rooms")]
    public async Task<ActionResult<List<CallDto>>> Rooms(CancellationToken ct)
        => await calls.RoomsAsync(User.UserId(), ct);

    /// <summary>本月通话用量估算。</summary>
    [HttpGet("usage")]
    [Authorize(Policy = AuthPolicies.Admin)]
    public async Task<ActionResult<CallUsageDto>> Usage(CancellationToken ct)
        => await calls.UsageAsync(DateTimeOffset.UtcNow, ct);

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<CallDto>> Get(Guid id, CancellationToken ct)
        => await calls.GetAsync(User.UserId(), id, ct);

    /// <summary>
    /// 在会话里发起通话，其他成员响铃（201）；已有进行中的通话则返回它（200）。之后调 join 进入。
    /// 201 的那次如果发起人自己没能进去（没有麦克风、加入失败），客户端要调 end 取消，别让对方空响。
    /// </summary>
    [HttpPost]
    [ProducesResponseType<CallDto>(StatusCodes.Status200OK)]
    [ProducesResponseType<CallDto>(StatusCodes.Status201Created)]
    public async Task<ActionResult<CallDto>> Start([FromBody] StartCallRequest req, CancellationToken ct)
    {
        var (call, created) = await calls.StartAsync(User.UserId(), req, ct);
        return created ? StatusCode(StatusCodes.Status201Created, call) : call;
    }

    /// <summary>
    /// 加入（接听）：返回参与者 Id、ICE 服务器（含短期 TURN 凭据）与通话快照。
    /// 重连时带 replacing（原来的参与者 Id）：已被别的设备顶掉时返回 410（detail = replaced），不再反过来顶掉对方。
    /// </summary>
    [HttpPost("{id:guid}/join")]
    public async Task<ActionResult<JoinResponse>> Join(Guid id, [FromQuery] Guid? replacing, CancellationToken ct)
        => await calls.JoinAsync(User.UserId(), id, ct, replacing);

    [HttpPost("{id:guid}/decline")]
    public async Task<IActionResult> Decline(Guid id, CancellationToken ct)
    {
        await calls.DeclineAsync(User.UserId(), id, ct);
        return NoContent();
    }

    /// <summary>发布本端轨道：SDP offer → answer。</summary>
    [HttpPost("{id:guid}/publish")]
    public async Task<ActionResult<PublishResponse>> Publish(Guid id, [FromBody] PublishRequest req, [FromQuery] Guid? participantId, CancellationToken ct)
        => await calls.PublishAsync(User.UserId(), id, req, ct, participantId);

    [HttpPost("{id:guid}/unpublish")]
    public async Task<ActionResult<UnpublishResponse>> Unpublish(Guid id, [FromBody] UnpublishRequest req, [FromQuery] Guid? participantId, CancellationToken ct)
        => await calls.UnpublishAsync(User.UserId(), id, req, ct, participantId);

    /// <summary>订阅他人轨道：返回 Cloudflare 的 offer，浏览器回 answer 后调 renegotiate。</summary>
    [HttpPost("{id:guid}/pull")]
    public async Task<ActionResult<PullResponse>> Pull(Guid id, [FromBody] PullRequest req, [FromQuery] Guid? participantId, [FromQuery] int? pullGeneration, CancellationToken ct)
        => await calls.PullAsync(User.UserId(), id, req, ct, participantId, pullGeneration);

    [HttpPost("{id:guid}/pull/reset")]
    public async Task<ActionResult<PullResetResponse>> ResetPull(Guid id, [FromQuery] Guid? participantId, [FromQuery] int? pullGeneration, CancellationToken ct)
        => await calls.ResetPullAsync(User.UserId(), id, participantId, pullGeneration, ct);

    [HttpPost("{id:guid}/renegotiate")]
    public async Task<IActionResult> Renegotiate(Guid id, [FromBody] RenegotiateApiRequest req, [FromQuery] Guid? participantId, [FromQuery] int? pullGeneration, CancellationToken ct)
    {
        await calls.RenegotiateAsync(User.UserId(), id, req.Answer, ct, participantId, pullGeneration);
        return NoContent();
    }

    /// <summary>不再接收某些轨道（按订阅会话里的 mid）。</summary>
    [HttpPost("{id:guid}/pull/close")]
    public async Task<IActionResult> ClosePulled(Guid id, [FromBody] ClosePulledRequest req, [FromQuery] Guid? participantId, [FromQuery] int? pullGeneration, CancellationToken ct)
    {
        await calls.ClosePulledAsync(User.UserId(), id, req, ct, participantId, pullGeneration);
        return NoContent();
    }

    /// <summary>麦克风 / 摄像头开关状态，给别人显示图标用（媒体本身不经过这里）。</summary>
    [HttpPost("{id:guid}/state")]
    public async Task<IActionResult> State(Guid id, [FromBody] ParticipantStateRequest req, [FromQuery] Guid? participantId, CancellationToken ct)
    {
        await calls.SetStateAsync(User.UserId(), id, req, ct, participantId);
        return NoContent();
    }

    /// <summary>每 10 秒一次；返回 410 表示这台设备已不在通话里（detail = replaced：在别的设备上了）。</summary>
    [HttpPost("{id:guid}/heartbeat")]
    public async Task<IActionResult> Heartbeat(Guid id, [FromQuery] Guid? participantId, CancellationToken ct)
    {
        await calls.HeartbeatAsync(User.UserId(), id, ct, participantId);
        return NoContent();
    }

    /// <summary>
    /// 离开（只离开 participantId 这台设备）。关页面时浏览器用 sendBeacon 调它（没有请求体，参数都在查询串里），带 via=unload；
    /// via 只记进这个参与者的遥测。
    /// </summary>
    [HttpPost("{id:guid}/leave")]
    public async Task<IActionResult> Leave(Guid id, [FromQuery] Guid? participantId, [FromQuery] string? via)
    {
        // 不跟随请求取消：关页面发来的 beacon 连接随时会断，离开必须做完
        await calls.LeaveAsync(User.UserId(), id, CancellationToken.None, participantId, via);
        return NoContent();
    }

    /// <summary>
    /// 这台设备的重连遥测（CallTelemetryReport：整通通话到目前为止的累计，整份覆盖）。通话中每次重连完成、离开时各发一次，
    /// 关页面时用 fetch keepalive。只能写自己在这通通话里的参与者行（不是的 404）；JSON、最多 64 KB（TelemetryBody）。
    /// </summary>
    [HttpPut("{id:guid}/telemetry")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Telemetry(Guid id, [FromQuery] Guid participantId, CancellationToken ct)
    {
        var report = await TelemetryBody.ReadAsync<CallTelemetryReport>(Request, ct);
        // 读完请求体之后不跟随请求取消：关页面时连接随时会断，这一份往往就是最后一份
        await calls.SaveTelemetryAsync(User.UserId(), id, participantId, report, CancellationToken.None);
        return NoContent();
    }

    /// <summary>结束整通通话（发起人或管理员）。ifUnanswered：只在还没人接通时才结束（发起人自己没能进去时取消用）。</summary>
    [HttpPost("{id:guid}/end")]
    public async Task<IActionResult> End(Guid id, [FromQuery] bool ifUnanswered, CancellationToken ct)
    {
        await calls.EndAsync(User.UserId(), User.Role(), id, ct, ifUnanswered);
        return NoContent();
    }
}

/// <summary>每 5 秒扫一遍：响铃超时记未接，心跳断了的参与者按离开处理。另外每小时清一次过期的通话遥测。</summary>
public sealed class CallMaintenanceWorker(IServiceScopeFactory scopes, ILogger<CallMaintenanceWorker> logger) : BackgroundService
{
    private static readonly TimeSpan Period = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan TelemetryPurgePeriod = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        // 刚启动、刚从故障里恢复、主机刚从休眠里醒来（两次扫描间隔远超周期）时，之前的心跳本来就送不进来：
        // 从那一刻起重新计时，满一个掉线判定时长之后才按心跳判掉线
        var healthySince = DateTimeOffset.UtcNow;
        var lastOk = healthySince;
        // 启动后第一轮就清一次，之后每小时一次
        var nextPurge = DateTimeOffset.MinValue;
        using var timer = new PeriodicTimer(Period);
        while (await timer.WaitForNextTickAsync(ct))
        {
            var now = DateTimeOffset.UtcNow;
            if (now - lastOk > Period * 3) healthySince = now;
            try
            {
                using var scope = scopes.CreateScope();
                await scope.ServiceProvider.GetRequiredService<CallService>().SweepAsync(now, ct, healthySince);
                lastOk = now;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                healthySince = DateTimeOffset.UtcNow;
                logger.LogWarning(ex, "通话清理任务出错");
            }
            if (now >= nextPurge)
            {
                // 失败了也等下一个小时再试：遥测晚删一会儿无所谓，别每 5 秒打一遍出错的大更新
                nextPurge = now + TelemetryPurgePeriod;
                await PurgeTelemetryAsync(now, ct);
            }
        }
    }

    private async Task PurgeTelemetryAsync(DateTimeOffset now, CancellationToken ct)
    {
        try
        {
            using var scope = scopes.CreateScope();
            var (cleared, archived) = await scope.ServiceProvider.GetRequiredService<CallService>().PurgeTelemetryAsync(now, ct);
            if (cleared > 0 || archived > 0)
                logger.LogInformation("通话遥测：置空 {Cleared} 行、删掉客厅归档 {Archived} 行（加入超过 {Days} 天）", cleared, archived, CallService.TelemetryRetention.TotalDays);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "清理过期的通话遥测失败");
        }
    }
}
