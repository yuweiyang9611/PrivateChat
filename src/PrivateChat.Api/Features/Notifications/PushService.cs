using System.Text.Json;
using Lib.Net.Http.WebPush.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using PrivateChat.Api.Domain;
using PrivateChat.Api.Features.Chat;
using PrivateChat.Api.Infrastructure;
using PrivateChat.Api.Infrastructure.Keys;

namespace PrivateChat.Api.Features.Notifications;

/// <summary>
/// Service Worker 收到的 JSON。tag 相同的通知会互相替换（同一会话只留一条）。
/// Kind：message 新消息；moment 动态被评论 / 点赞；call 来电（带接听 / 拒绝按钮、持续显示）；call-missed 未接来电；call-answered 已在别的设备接听（把响铃通知收掉）。
/// </summary>
public sealed record PushPayload(string Title, string Body, string Url, string Tag, int Count = 1, string Kind = PushKinds.Message, Guid? CallId = null);

public static class PushKinds
{
    public const string Message = "message";
    public const string Call = "call";
    public const string CallMissed = "call-missed";
    public const string CallAnswered = "call-answered";
    /// <summary>动态被评论、回复、点赞。</summary>
    public const string Moment = "moment";
}

/// <summary>离线用户待推送的消息。取走整批后，新到的消息另起一批。</summary>
public sealed class MessagePushBatches
{
    private sealed class Batch
    {
        public DateTimeOffset LastAdded;
        public readonly List<Guid> MessageIds = [];
    }

    private readonly Dictionary<Guid, Batch> _pending = [];
    private readonly Lock _gate = new();
    private static readonly TimeSpan Debounce = TimeSpan.FromSeconds(3);

    public void Add(Guid userId, Guid messageId, DateTimeOffset at)
    {
        lock (_gate)
        {
            if (!_pending.TryGetValue(userId, out var batch)) _pending[userId] = batch = new();
            batch.MessageIds.Add(messageId);
            if (at > batch.LastAdded) batch.LastAdded = at;
        }
    }

    public List<(Guid UserId, List<Guid> Ids)> TakeDue(DateTimeOffset now)
    {
        lock (_gate)
        {
            var due = _pending.Where(p => now - p.Value.LastAdded >= Debounce)
                .Select(p => (UserId: p.Key, Ids: p.Value.MessageIds)).ToList();
            foreach (var (userId, _) in due) _pending.Remove(userId);
            return due;
        }
    }
}

/// <summary>
/// Web Push 发送（docs/DESIGN.md 3.5）：
/// - 新消息只推给不在线、未静音的会话成员，按用户去抖 3 秒合并成一条；
/// - 推送服务返回 404 / 410 时删掉失效订阅。
/// </summary>
public sealed class PushService(IHttpClientFactory httpFactory, IServiceScopeFactory scopes, KeyStore keys, IOptions<WebPushOptions> options, PresenceTracker presence, ILogger<PushService> logger)
{
    private readonly MessagePushBatches _batches = new();
    private readonly Lazy<VapidAuthentication> _vapid = new(() => new VapidAuthentication(keys.Vapid.PublicKey, keys.Vapid.PrivateKey) { Subject = options.Value.Subject });

    public static string? EndpointOf(string? stored)
    {
        if (stored is null) return null;
        try { return JsonSerializer.Deserialize<StoredPushSubscription>(stored)?.Endpoint; }
        catch (JsonException) { return null; }
    }

    /// <summary>新消息入队：不在线的成员 3 秒后收到一条合并通知。调用方不等待。</summary>
    public async Task QueueMessageAsync(Message message, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = DateTimeOffset.UtcNow;
        var recipients = await db.ConversationMembers
            .Where(m => m.ConversationId == message.ConversationId && m.UserId != message.SenderId && (m.MutedUntil == null || m.MutedUntil < now))
            .Select(m => m.UserId).ToListAsync(ct);
        foreach (var userId in recipients)
        {
            if (presence.IsOnline(userId)) continue;
            _batches.Add(userId, message.Id, DateTimeOffset.UtcNow);
        }
    }

    /// <summary>由 PushWorker 每秒调用：把静默超过 3 秒的批次发出去。</summary>
    public async Task FlushDueAsync(CancellationToken ct)
    {
        foreach (var (userId, ids) in _batches.TakeDue(DateTimeOffset.UtcNow))
        {
            // 发送前再看一眼：这 3 秒里上线了就不打扰
            if (presence.IsOnline(userId)) continue;
            try
            {
                var payload = await BuildPayloadAsync(ids, ct);
                if (payload is not null) await SendToUserAsync(userId, payload, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "推送失败 {UserId}", userId);
            }
        }
    }

    private async Task<PushPayload?> BuildPayloadAsync(List<Guid> messageIds, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var messages = await db.Messages.Where(m => messageIds.Contains(m.Id) && m.DeletedAt == null).OrderBy(m => m.Seq).ToListAsync(ct);
        if (messages.Count == 0) return null;
        var last = messages[^1];
        var conv = await db.Conversations.FirstAsync(c => c.Id == last.ConversationId, ct);
        var sender = await db.Users.FirstAsync(u => u.Id == last.SenderId, ct);
        var convIds = messages.Select(m => m.ConversationId).Distinct().Count();

        var preview = ConversationsController.Preview(last);
        if (preview.Length > 80) preview = preview[..80] + "…";
        var title = conv.Type == ConversationType.Direct ? sender.DisplayName : $"{sender.DisplayName} · {conv.Title}";
        var body = messages.Count == 1 ? preview : $"{messages.Count} 条新消息{(convIds > 1 ? $"（{convIds} 个会话）" : "")}：{preview}";
        return new PushPayload(title, body, $"/messages/{last.ConversationId}", $"conv:{last.ConversationId}", messages.Count);
    }

    /// <summary>
    /// 来电一类不能等的通知：立刻发给这些人的所有设备，不看在线状态（在线只说明某一台设备开着页面，手机照样要响），不阻塞调用方。
    /// 页面正开着的那台设备由 Service Worker 判断，不重复弹通知。
    /// </summary>
    /// <param name="done">全部发完之后拿到这一批的汇总（来电用它记进通话的诊断）；它出错只记日志。</param>
    public void SendToUsersInBackground(IReadOnlyCollection<Guid> userIds, PushPayload payload, int ttlSeconds, Func<PushDeliverySummary, Task>? done = null)
    {
        if (userIds.Count == 0) return;
        _ = Task.Run(async () =>
        {
            var tally = new PushTally();
            var clock = System.Diagnostics.Stopwatch.StartNew();
            foreach (var userId in userIds)
            {
                try
                {
                    await SendToUserAsync(userId, payload, CancellationToken.None, ttlSeconds, tally);
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "推送失败 {UserId}", userId);
                }
            }
            if (done is null) return;
            try
            {
                await done(tally.Summary(userIds.Count, (int)Math.Min(int.MaxValue, clock.ElapsedMilliseconds)));
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "推送结果没能记下来");
            }
        });
    }

    /// <summary>向该用户所有浏览器订阅发送；返回成功数。tally 给了就把每台设备的结果累计进去。</summary>
    public async Task<int> SendToUserAsync(Guid userId, PushPayload payload, CancellationToken ct, int ttlSeconds = PushSender.DefaultTtlSeconds, PushTally? tally = null)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var devices = await db.Devices.Where(d => d.UserId == userId && d.Kind == DeviceKind.Browser && d.RevokedAt == null && d.PushSubscription != null).ToListAsync(ct);
        if (devices.Count == 0) return 0;

        var sender = new PushSender(httpFactory.CreateClient(nameof(PushService)), _vapid.Value, logger);
        var sent = 0;
        foreach (var d in devices)
        {
            StoredPushSubscription? sub;
            try { sub = JsonSerializer.Deserialize<StoredPushSubscription>(d.PushSubscription!); }
            catch (JsonException) { sub = null; }
            if (sub is null)
            {
                d.PushSubscription = null;
                tally?.Add(null, PushSendResult.Gone);
                continue;
            }

            var result = await sender.SendAsync(sub, payload, ct, ttlSeconds);
            tally?.Add(sub.Endpoint, result);
            switch (result)
            {
                case PushSendResult.Sent:
                    sent++;
                    break;
                case PushSendResult.Gone:
                    logger.LogInformation("推送订阅已失效，移除 {DeviceId}", d.Id);
                    d.PushSubscription = null;
                    break;
            }
        }
        await db.SaveChangesAsync(ct);
        return sent;
    }

}

/// <summary>
/// 一批推送发得怎么样（JSON 是 camelCase，存进 call_sessions.diagnostics 的 ringPush）：
/// 发给几个人、几台设备（订阅），送到推送服务的、订阅已失效的、失败的各几台，按推送服务分的台数，总耗时。
/// "送出"只说明推送服务收下了，不说明手机真的弹出来了。
/// </summary>
public sealed record PushDeliverySummary(int Users, int Devices, int Sent, int Gone, int Failed, PushServiceCounts Services, int Ms);

/// <summary>按 endpoint 的主机名归类的台数。endpoint 本身是能直接给这台设备发推送的凭据，绝不存。</summary>
public sealed record PushServiceCounts(int Fcm, int Apple, int Mozilla, int Wns, int Other);

/// <summary>累计一批推送的结果。同一批是顺序发的，不用加锁。</summary>
public sealed class PushTally
{
    private int _devices, _sent, _gone, _failed, _fcm, _apple, _mozilla, _wns, _other;

    public void Add(string? endpoint, PushSendResult result)
    {
        _devices++;
        switch (result)
        {
            case PushSendResult.Sent: _sent++; break;
            case PushSendResult.Gone: _gone++; break;
            default: _failed++; break;
        }
        switch (ServiceOf(endpoint))
        {
            case "fcm": _fcm++; break;
            case "apple": _apple++; break;
            case "mozilla": _mozilla++; break;
            case "wns": _wns++; break;
            default: _other++; break;
        }
    }

    public PushDeliverySummary Summary(int users, int ms)
        => new(users, _devices, _sent, _gone, _failed, new PushServiceCounts(_fcm, _apple, _mozilla, _wns, _other), ms);

    /// <summary>fcm（Chrome、Edge 安卓、大多数 Chromium）/ apple（Safari、iOS）/ mozilla（Firefox）/ wns（Windows 上的 Edge）/ other。</summary>
    public static string ServiceOf(string? endpoint)
    {
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)) return "other";
        var host = uri.Host.ToLowerInvariant();
        static bool Under(string host, string domain) => host == domain || host.EndsWith("." + domain, StringComparison.Ordinal);
        if (Under(host, "googleapis.com")) return "fcm";
        if (Under(host, "push.apple.com")) return "apple";
        if (Under(host, "push.services.mozilla.com")) return "mozilla";
        if (Under(host, "notify.windows.com")) return "wns";
        return "other";
    }
}

/// <summary>每秒刷一次去抖批次。</summary>
public sealed class PushWorker(PushService push) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (await timer.WaitForNextTickAsync(ct))
            await push.FlushDueAsync(ct);
    }
}
