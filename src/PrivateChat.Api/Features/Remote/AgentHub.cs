using System.Diagnostics;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using PrivateChat.Api.Features.Auth;
using PrivateChat.Api.Infrastructure;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Api.Features.Remote;

/// <summary>
/// Agent 的控制面：/hubs/agent，只认设备令牌。和网页用的 /hubs/chat 分开——
/// Agent 连着不算主人"在线"（否则主人永远收不到推送），也收不到聊天消息。
/// </summary>
[Authorize(AuthenticationSchemes = AuthSchemes.DeviceToken)]
public sealed class AgentHub(AgentRegistry agents, RemoteService remote, RemoteNotifier notifier, DeviceConnectionLogService connections,
    AppDbContext db, ILogger<AgentHub> logger) : Hub
{
    /// <summary>Context.Items 里这个连接连上的时刻（Stopwatch 时间戳），下线时算连了多久。</summary>
    private const string ConnectedAtKey = "privatechat.connectedAt";

    private Guid DeviceId => Context.User?.DeviceId() ?? throw new HubException("需要设备令牌");

    public override async Task OnConnectedAsync()
    {
        var deviceId = DeviceId;
        Context.Items[ConnectedAtKey] = Stopwatch.GetTimestamp();
        // 同一台设备的旧连接（网络切换后旧连接还没超时）：断掉
        agents.Connected(deviceId, Context)?.Context.Abort();
        try
        {
            logger.LogInformation("Agent 上线：设备 {Device}", deviceId);
            await connections.RecordServerAsync(deviceId, "online", "ok", transport: DeviceConnectionLogService.TransportOf(Context));
            await notifier.DeviceChangedAsync(deviceId);
            foreach (var request in await remote.OpenRequestsAsync(deviceId, Context.ConnectionAborted))
                await Clients.Caller.SendAsync(AgentHubEvents.SessionRequested, request);
            await base.OnConnectedAsync();
        }
        catch (Exception ex)
        {
            // OnConnectedAsync 抛异常时 SignalR 不会再调 OnDisconnectedAsync：自己把登记撤掉，免得一直显示在线；连接记录也在这里记下线
            var current = agents.Disconnected(deviceId, Context.ConnectionId);
            await connections.RecordServerAsync(deviceId, "offline", DeviceConnectionLogService.OfflineOutcome(ex, current),
                DeviceConnectionLogService.CodeOf(ex), ConnectedMs(), DeviceConnectionLogService.TransportOf(Context));
            if (current) await notifier.DeviceChangedAsync(deviceId);
            throw;
        }
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        if (Context.User?.DeviceId() is { } deviceId)
        {
            var current = agents.Disconnected(deviceId, Context.ConnectionId);
            var outcome = DeviceConnectionLogService.OfflineOutcome(exception, current);
            var connectedMs = ConnectedMs();
            await connections.RecordServerAsync(deviceId, "offline", outcome, DeviceConnectionLogService.CodeOf(exception), connectedMs, DeviceConnectionLogService.TransportOf(Context));
            if (current)
            {
                logger.LogInformation("Agent 下线：设备 {Device}（{Outcome}，连了 {Seconds} 秒）", deviceId, outcome, connectedMs / 1000);
                await remote.TouchAsync(deviceId);
                await notifier.DeviceChangedAsync(deviceId);
            }
        }
        await base.OnDisconnectedAsync(exception);
    }

    private int? ConnectedMs() => Context.Items.TryGetValue(ConnectedAtKey, out var value) && value is long start
        ? (int)Math.Min(int.MaxValue, Stopwatch.GetElapsedTime(start).TotalMilliseconds)
        : null;

    /// <summary>Agent 问：这次远程现在在服务器上的档位（见 <see cref="AgentHubEvents.SessionLevel"/>）。</summary>
    public Task<int?> SessionLevel(Guid sessionId) => remote.SessionLevelAsync(DeviceId, sessionId, Context.ConnectionAborted);

    /// <summary>Agent 上报版本、系统、显示器（连上后、显示器变化时）。</summary>
    public async Task Report(AgentReport report)
    {
        var deviceId = DeviceId;
        var version = Clip(report.Version, 32);
        var os = Clip(report.Os, 128);
        var screens = (report.Screens ?? []).Take(16)
            .Select(s => new AgentScreen(Math.Clamp(s.Width, 0, 16384), Math.Clamp(s.Height, 0, 16384), s.Primary)).ToList();
        var mode = report.Mode is "user" or "service" ? report.Mode : null;
        var features = report.Features?.Select(f => new string((f ?? "").Where(c => char.IsAsciiLetterOrDigit(c) || c == '-')
            .Take(32).ToArray())).Where(f => f.Length > 0).Take(16).ToList();
        int? ceiling = report.SecureCeiling is { } level ? Math.Clamp(level, 0, 3) : null;
        agents.Reported(deviceId, Context.ConnectionId, new AgentReport(version, os, screens, mode, features, ceiling));
        var entry = agents.Get(deviceId);
        if (entry?.ConnectionId != Context.ConnectionId) return;
        var now = DateTimeOffset.UtcNow;
        await using var tx = await db.Database.BeginTransactionAsync();
        await db.Devices.Where(d => d.Id == deviceId).ExecuteUpdateAsync(set => set
            .SetProperty(d => d.AgentVersion, version)
            .SetProperty(d => d.Os, os)
            .SetProperty(d => d.AgentMode, mode)
            .SetProperty(d => d.AgentSecureCeiling, ceiling)
            .SetProperty(d => d.LastSeenAt, now));
        await db.DeviceUpdateStatuses.Where(s => s.DeviceId == deviceId && s.State == "restarting" &&
            s.TargetVersion == version && s.FirstReceivedAt <= entry.Since && s.ConfirmedAt == null)
            .ExecuteUpdateAsync(set => set.SetProperty(s => s.ConfirmedAt, now));
        await tx.CommitAsync();
        await notifier.DeviceChangedAsync(deviceId);
    }

    private static string Clip(string? value, int max) => (value ?? "").Length > max ? value![..max] : value ?? "";
}
