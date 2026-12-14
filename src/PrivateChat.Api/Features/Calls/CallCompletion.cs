using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using PrivateChat.Api.Domain;
using PrivateChat.Api.Features.Chat;
using PrivateChat.Api.Features.Notifications;
using PrivateChat.Api.Infrastructure;
using PrivateChat.Api.Infrastructure.Realtime;

namespace PrivateChat.Api.Features.Calls;

/// <summary>在通话锁内一次提交结束状态、聊天记录和已读位置，然后投递清理与通知。</summary>
public sealed class CallCompletion(AppDbContext db, MessageService messages, CallCleanupQueue cleanupQueue,
    CallEvents events, PushService push, ILogger<CallCompletion> logger)
{
    private static readonly JsonSerializerOptions PayloadJson = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    internal async Task EndAsync(CallSession call, CallEndReason reason, DateTimeOffset now, CancellationToken ct)
    {
        var cleanup = new List<CallCleanup>();
        CallDto ended;
        List<Guid>? memberIds = null;
        List<Guid> caughtUp = [];
        List<Guid> rung = [];
        MessageDto? record = null;

        var committed = false;
        try
        {
            await using (var tx = await db.Database.BeginTransactionAsync(ct))
            {
                foreach (var participant in call.Participants)
                    CallParticipantDeparture.MarkLeft(call, participant, now, cleanup);
                call.EndedAt = now;
                call.EndReason = reason;
                await db.SaveChangesAsync(ct);
                ended = CallDto.From(call);

                if (call.ConversationId is { } cid)
                {
                    var joined = ended.JoinedUserIds;
                    var duration = call.AnsweredAt is { } answered ? Math.Max(0, (int)(now - answered).TotalSeconds) : 0;
                    var payload = JsonSerializer.Serialize(new CallMessagePayload(call.Id, call.Type, reason, duration, joined), PayloadJson);
                    var (message, created) = await messages.AddServerMessageAsync(cid, call.StartedBy, call.Id, MessageType.Call,
                        CallPush.Summary(call.Type, reason, duration), payload, ct);

                    var delivery = await messages.PrepareDeliveryAsync(cid, joined, created ? message.Seq : null, now, ct);
                    memberIds = delivery.Members;
                    caughtUp = delivery.CaughtUp;
                    rung = delivery.Unmuted.Where(id => id != call.StartedBy && !joined.Contains(id)).ToList();
                    if (created) record = MessageDto.From(message);
                }

                await tx.CommitAsync(CancellationToken.None);
                committed = true;
            }
        }
        catch (Exception ex)
        {
            if (!committed)
            {
                // 事务回滚了，但 DbContext 里还留着"已结束 / 已离开"和没写进去的通话记录：
                // 同一个作用域里再查、再存都会拿到这些脏状态，清掉
                db.ChangeTracker.Clear();
                throw;
            }
            logger.LogWarning(ex, "释放通话 {CallId} 已提交的事务失败", call.Id);
            ended = CallDto.From(call);
        }

        cleanupQueue.Enqueue(cleanup);
        await events.BroadcastAsync(ended, memberIds, record, caughtUp);
        if (call.ConversationId is { } conversationId && rung.Count > 0)
            await NotifyRungAsync(call, conversationId, reason, rung);
    }

    private async Task NotifyRungAsync(CallSession call, Guid cid, CallEndReason reason, List<Guid> rung)
    {
        try
        {
            if (reason is CallEndReason.Missed or CallEndReason.Cancelled || (reason == CallEndReason.TimedOut && call.AnsweredAt is null))
            {
                var (conversation, callerName) = await messages.GetNotificationContextAsync(cid, call.StartedBy);
                push.SendToUsersInBackground(rung, CallPush.Missed(call, conversation, callerName), PushSender.DefaultTtlSeconds);
            }
            else
            {
                push.SendToUsersInBackground(rung, CallPush.Closed(call, cid, "通话已结束"), CallPush.RingTtlSeconds);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "发送通话 {CallId} 的结束推送失败", call.Id);
        }
    }
}

/// <summary>已提交的通话事件按原顺序发送；单条发送失败后继续发送其余通知。</summary>
public sealed class CallEvents(IHubContext<ChatHub> hub, ILogger<CallEvents> logger)
{
    public async Task BroadcastAsync(CallDto call, List<Guid>? memberIds, MessageDto? record, List<Guid> caughtUp)
    {
        // 按用户组发：刚建的单聊里，对方的连接可能还没进会话组。
        var groups = memberIds?.Select(ChatEvents.UserGroup).ToList();
        IClientProxy Audience() => groups is null ? hub.Clients.All : hub.Clients.Groups(groups);

        await SendCommittedAsync(Audience, call.Id, ChatEvents.CallUpdated, call);
        if (record is null) return;

        await SendCommittedAsync(Audience, call.Id, ChatEvents.MessageReceived, record);
        foreach (var userId in caughtUp)
            await SendCommittedAsync(() => hub.Clients.Group(ChatEvents.UserGroup(userId)), call.Id, ChatEvents.ReadReceipt,
                new ReadReceiptDto(record.ConversationId, userId, record.Seq));
    }

    internal async Task SendCommittedAsync(Func<IClientProxy> audience, Guid callId, string eventName, object payload)
    {
        try
        {
            await audience().SendAsync(eventName, payload, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "通话 {CallId} 广播 {EventName} 失败", callId, eventName);
        }
    }
}

internal static class CallParticipantDeparture
{
    /// <summary>标记离开：轨道一并下线，用量记账，Cloudflare 侧待关闭的轨道记进 cleanup。</summary>
    internal static void MarkLeft(CallSession call, CallParticipant p, DateTimeOffset now, List<CallCleanup> cleanup)
    {
        if (p.LeftAt is not null) return;
        var open = p.Tracks.Where(t => t.UnpublishedAt == null).ToList();
        foreach (var t in open)
        {
            AccrueEgress(call, p, t, now);
            t.UnpublishedAt = now;
        }
        p.LeftAt = now;
        if (p.CfSessionId is not null && open.Count > 0) cleanup.Add(new CallCleanup(p.CfSessionId, open.Select(t => t.Mid).ToList()));
        // 订阅会话里拉着的别人的轨道也要关：被顶掉 / 超时的设备如果还连着，否则会一直收到大家的音视频
        if (p.CfPullSessionId is not null && p.PulledMids.Count > 0) cleanup.Add(new CallCleanup(p.CfPullSessionId, p.PulledMids.Distinct().ToList()));
    }

    /// <summary>
    /// 出站流量估算：一条轨道下线时，按"时长 × 码率 × 当时在场的其他人数"累加。
    /// 只是量级估计（Cloudflare 按出站字节计费，前 1 TB 免费），实际以 Cloudflare 控制台为准。
    /// </summary>
    internal static void AccrueEgress(CallSession call, CallParticipant owner, CallTrack track, DateTimeOffset now)
    {
        // 同一次操作里一起离开的人（LeftAt == now）在这条轨道的整个时长里都在接收
        var receivers = call.Participants.Where(p => (p.LeftAt == null || p.LeftAt >= now) && p.UserId != owner.UserId).Select(p => p.UserId).Distinct().Count();
        var seconds = Math.Max(0, (now - track.PublishedAt).TotalSeconds);
        var bitsPerSecond = track.Kind switch { TrackKind.Audio => 32_000, TrackKind.ScreenAudio => 96_000, TrackKind.Video => 1_000_000, _ => 1_200_000 };
        call.EgressBytesEstimate += (long)(seconds * bitsPerSecond / 8 * receivers);
    }
}
