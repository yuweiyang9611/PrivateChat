using System.Diagnostics;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using PrivateChat.Api.Features.Auth;
using PrivateChat.Api.Features.Remote;
using PrivateChat.Api.Features.Notifications;
using PrivateChat.Api.Infrastructure;

namespace PrivateChat.Api.Features.Chat;

/// <summary>服务端 → 客户端事件名（docs/DESIGN.md 附录 B）。</summary>
public static class ChatEvents
{
    public const string MessageReceived = "MessageReceived";
    public const string MessageUpdated = "MessageUpdated";
    public const string MessageDeleted = "MessageDeleted";
    public const string ReactionChanged = "ReactionChanged";
    public const string ReadReceipt = "ReadReceipt";
    public const string Typing = "Typing";
    public const string Presence = "Presence";
    public const string ConversationUpdated = "ConversationUpdated";
    public const string IncomingCall = "IncomingCall";
    public const string CallUpdated = "CallUpdated";
    public const string ParticipantJoined = "ParticipantJoined";
    public const string ParticipantLeft = "ParticipantLeft";
    public const string ParticipantUpdated = "ParticipantUpdated";
    public const string CallDeclined = "CallDeclined";
    public const string TrackPublished = "TrackPublished";
    public const string ScreenReceptionPoor = "ScreenReceptionPoor";
    public const string TrackUnpublished = "TrackUnpublished";
    public const string DriveChanged = "DriveChanged";
    public const string PostChanged = "PostChanged";
    public const string AlbumChanged = "AlbumChanged";
    public const string Notification = "Notification";
    public const string RemoteSessionChanged = "RemoteSessionChanged";
    public const string DeviceChanged = "DeviceChanged";

    public static string UserGroup(Guid userId) => $"user:{userId}";
    public static string ConversationGroup(Guid conversationId) => $"conv:{conversationId}";
}

/// <summary>在线连接跟踪（单实例内存版）。</summary>
public sealed class PresenceTracker
{
    private readonly Dictionary<Guid, HashSet<string>> _connections = new();
    // 包括正在初始化、尚未宣布在线的连接。
    private readonly Dictionary<Guid, Dictionary<string, Action>> _aborts = new();
    private readonly Lock _lock = new();

    public void Register(Guid userId, string connectionId, Action abort)
    {
        lock (_lock)
        {
            if (!_aborts.TryGetValue(userId, out var callbacks)) _aborts[userId] = callbacks = [];
            callbacks.Add(connectionId, abort);
        }
    }

    public bool Connected(Guid userId, string connectionId)
    {
        lock (_lock)
        {
            if (!_connections.TryGetValue(userId, out var set)) _connections[userId] = set = [];
            set.Add(connectionId);
            return set.Count == 1;
        }
    }

    /// <summary>
    /// 掐断该用户的所有连接（被停用、改了角色）：连接上的身份是连上那一刻的，不断开就一直沿用。
    /// 客户端会自动重连，重连时按库里现在的状态重新认证——被停用的连不上，改了角色的拿到新角色。
    /// </summary>
    public void Kick(Guid userId)
    {
        List<Action> aborts;
        lock (_lock)
        {
            aborts = _aborts.TryGetValue(userId, out var callbacks) ? [.. callbacks.Values] : [];
        }
        foreach (var abort in aborts) abort();
    }

    public bool Disconnected(Guid userId, string connectionId)
    {
        lock (_lock)
        {
            if (_aborts.TryGetValue(userId, out var callbacks))
            {
                callbacks.Remove(connectionId);
                if (callbacks.Count == 0) _aborts.Remove(userId);
            }
            if (!_connections.TryGetValue(userId, out var set)) return false;
            set.Remove(connectionId);
            if (set.Count > 0) return false;
            _connections.Remove(userId);
            return true;
        }
    }

    public bool IsOnline(Guid userId) { lock (_lock) return _connections.ContainsKey(userId); }

    /// <summary>该用户当前所有连接（新建会话后把在线成员的连接加进会话组）。</summary>
    public List<string> ConnectionsOf(Guid userId)
    {
        lock (_lock) return _connections.TryGetValue(userId, out var set) ? [.. set] : [];
    }
}

[Authorize]
public sealed class ChatHub(AppDbContext db, MessageService messages, PresenceTracker presence, PushService push, ILogger<ChatHub> logger) : Hub
{
    /// <summary>Context.Items 里这个连接连上的时刻（Stopwatch 时间戳），断开时算连了多久（只进日志）。</summary>
    private const string ConnectedAtKey = "privatechat.connectedAt";

    public override async Task OnConnectedAsync()
    {
        var user = Context.User!;
        var userId = user.UserId();
        Context.Items[ConnectedAtKey] = Stopwatch.GetTimestamp();
        // 聊天连接断线重连的原因复盘用：只记用户 Id 前 8 位和传输方式，不进库
        logger.LogInformation("聊天连接上线：用户 {User}，传输 {Transport}", userId.ToString()[..8], DeviceConnectionLogService.TransportOf(Context) ?? "unknown");
        var role = user.Role();
        var id = Context.ConnectionId;
        var ct = Context.ConnectionAborted;
        // 先登记回调，再核对握手时的身份。更早提交的成员变更由查询发现，更晚的由 Kick 通知。
        presence.Register(userId, id, Context.Abort);
        try
        {
            if (!await db.Users.AnyAsync(u => u.Id == userId && u.DisabledAt == null && u.Role == role, ct))
            {
                Context.Abort();
                presence.Disconnected(userId, id);
                return;
            }
            await Groups.AddToGroupAsync(id, ChatEvents.UserGroup(userId), ct);
            var convs = await db.ConversationMembers.Where(m => m.UserId == userId).Select(m => m.ConversationId).ToListAsync(ct);
            foreach (var c in convs) await Groups.AddToGroupAsync(id, ChatEvents.ConversationGroup(c), ct);

            if (presence.Connected(userId, id))
                await Clients.Others.SendAsync(ChatEvents.Presence, new { userId, online = true, lastSeenAt = (DateTimeOffset?)null }, ct);
            await base.OnConnectedAsync();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // 页面在初始化期间关闭，或成员状态变化主动断开。正常返回，让 OnDisconnectedAsync
            // 统一清理登记，并在已经广播过上线时通知其他连接。
        }
        catch
        {
            presence.Disconnected(userId, id);
            throw;
        }
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        var userId = Context.User!.UserId();
        var seconds = Context.Items.TryGetValue(ConnectedAtKey, out var start) && start is long t ? (int)Stopwatch.GetElapsedTime(t).TotalSeconds : -1;
        logger.LogInformation("聊天连接断开：用户 {User}，传输 {Transport}，连了 {Seconds} 秒，{Reason}",
            userId.ToString()[..8], DeviceConnectionLogService.TransportOf(Context) ?? "unknown", seconds, exception?.GetType().Name ?? "closed");
        if (presence.Disconnected(userId, Context.ConnectionId))
            await Clients.Others.SendAsync(ChatEvents.Presence, new { userId, online = false, lastSeenAt = DateTimeOffset.UtcNow });
        await base.OnDisconnectedAsync(exception);
    }

    public async Task<MessageDto> SendMessage(SendMessageRequest req)
    {
        var (message, created) = await messages.SendAsync(Context.User!.UserId(), req, Context.ConnectionAborted);
        var dto = MessageDto.From(message);
        if (created)
        {
            await Clients.Group(ChatEvents.ConversationGroup(req.ConversationId)).SendAsync(ChatEvents.MessageReceived, dto);
            await push.QueueMessageAsync(message, Context.ConnectionAborted);
        }
        return dto;
    }

    /// <summary>只转发给当前屏幕发布者。没有自定义消息、接收者标识或质量数值，不保存。</summary>
    public async Task ReportScreenReception(Guid callId, Guid participantId, string trackName)
    {
        if (string.IsNullOrWhiteSpace(trackName) || trackName.Length > 128) return;
        var me = Context.User!.UserId();
        const string key = "privatechat.screenHint";
        if (Context.Items.TryGetValue(key, out var value) && value is long last && Stopwatch.GetElapsedTime(last) < TimeSpan.FromMinutes(1)) return;
        Context.Items[key] = Stopwatch.GetTimestamp();
        var target = await db.CallParticipants.AsNoTracking()
            .Where(p => p.CallId == callId && p.UserId != me && p.LeftAt == null &&
                p.Tracks.Any(t => t.TrackName == trackName && t.Kind == Domain.TrackKind.Screen && t.UnpublishedAt == null) &&
                db.CallParticipants.Any(r => r.Id == participantId && r.UserId == me && r.CallId == callId &&
                    r.LeftAt == null && r.CfPullSessionId != null))
            .Select(p => new { p.Id, p.UserId }).FirstOrDefaultAsync(Context.ConnectionAborted);
        if (target is null) return;
        await Clients.Group(ChatEvents.UserGroup(target.UserId)).SendAsync(ChatEvents.ScreenReceptionPoor,
            new { callId, participantId = target.Id, trackName }, Context.ConnectionAborted);
    }

    public async Task Typing(Guid conversationId)
    {
        var userId = Context.User!.UserId();
        if (!await messages.IsMemberAsync(conversationId, userId, Context.ConnectionAborted)) return;
        await Clients.OthersInGroup(ChatEvents.ConversationGroup(conversationId))
            .SendAsync(ChatEvents.Typing, new TypingDto(conversationId, userId));
    }

    public async Task<ReactionsDto> React(Guid messageId, string emoji)
    {
        var dto = await messages.ToggleReactionAsync(messageId, Context.User!.UserId(), emoji, Context.ConnectionAborted);
        await Clients.Group(ChatEvents.ConversationGroup(dto.ConversationId)).SendAsync(ChatEvents.ReactionChanged, dto);
        return dto;
    }

    public async Task MarkRead(Guid conversationId, long seq)
    {
        var userId = Context.User!.UserId();
        var effective = await messages.MarkReadAsync(conversationId, userId, seq, Context.ConnectionAborted);
        await Clients.Group(ChatEvents.ConversationGroup(conversationId))
            .SendAsync(ChatEvents.ReadReceipt, new ReadReceiptDto(conversationId, userId, effective));
    }

    /// <summary>重连后补拉：每个会话 since seq 之后的消息，超过 500 条则提示整页刷新。</summary>
    public async Task<SyncResultDto> Sync(Dictionary<Guid, long> lastSeqs)
    {
        try
        {
            return await messages.SyncAsync(Context.User!.UserId(), lastSeqs, Context.ConnectionAborted);
        }
        catch (OperationCanceledException) when (Context.ConnectionAborted.IsCancellationRequested)
        {
            // 客户端在补拉途中断开 / 刷新了页面：不是错误，下次连上会再补
            return new SyncResultDto([], []);
        }
    }

    public Task<RecallPageDto> SyncRecalls(Guid afterId) =>
        messages.RecallsAsync(Context.User!.UserId(), afterId, Context.ConnectionAborted);
}
