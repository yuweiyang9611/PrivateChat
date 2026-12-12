using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using PrivateChat.Api.Domain;
using PrivateChat.Api.Infrastructure;

namespace PrivateChat.Api.Features.Chat;

/// <summary>消息写入：幂等（sender + clientMessageId）、事务内 last_seq 自增、严格递增 seq。</summary>
public sealed class MessageService(AppDbContext db, PrivateChat.Api.Features.Blobs.BlobAccessService blobAccess)
{
    public const int SyncLimitPerConversation = 500;

    public async Task<bool> IsMemberAsync(Guid conversationId, Guid userId, CancellationToken ct)
        => await db.ConversationMembers.AnyAsync(m => m.ConversationId == conversationId && m.UserId == userId, ct);

    public async Task<(Message Message, bool Created)> SendAsync(Guid senderId, SendMessageRequest req, CancellationToken ct)
    {
        if (!await IsMemberAsync(req.ConversationId, senderId, ct)) throw ApiException.Forbidden("不是该会话成员");
        await ValidateAsync(senderId, req, ct);

        var existing = await db.Messages.Include(m => m.Attachments).Include(m => m.Reactions).AsSingleQuery()
            .FirstOrDefaultAsync(m => m.SenderId == senderId && m.ClientMessageId == req.ClientMessageId, ct);
        if (existing is not null) return (existing, false);

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        // 同一事务里原子自增，保证 seq 严格递增且不重复。
        // UPDATE … RETURNING 不是可组合 SQL，EF 的 SqlQuery 会拒绝，这里直接走 ADO 命令并挂在当前事务上。
        var seq = await NextSeqAsync(req.ConversationId, ct);

        var message = new Message
        {
            ConversationId = req.ConversationId,
            Seq = seq,
            SenderId = senderId,
            ClientMessageId = req.ClientMessageId,
            Type = req.Type,
            Body = req.Body,
            Payload = req.Payload,
            ReplyToId = req.ReplyToId,
            Attachments = (req.Attachments ?? []).Select(a => new MessageAttachment { BlobId = a.BlobId, Kind = a.Kind, Meta = a.Meta }).ToList(),
        };
        db.Messages.Add(message);

        try
        {
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch (DbUpdateException)
        {
            // 并发重发命中唯一约束：回滚并返回已有记录
            await tx.RollbackAsync(ct);
            db.ChangeTracker.Clear();
            var dup = await db.Messages.Include(m => m.Attachments).Include(m => m.Reactions).AsSingleQuery()
                .FirstOrDefaultAsync(m => m.SenderId == senderId && m.ClientMessageId == req.ClientMessageId, ct);
            if (dup is null) throw;
            return (dup, false);
        }

        // 发送者自己的已读推进到本条
        await db.ConversationMembers
            .Where(m => m.ConversationId == req.ConversationId && m.UserId == senderId && m.LastReadSeq < seq)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.LastReadSeq, seq), ct);

        return (message, true);
    }

    /// <summary>
    /// 服务端生成的消息（通话记录、系统提示）：不校验成员身份与内容，按 (sender, clientMessageId) 幂等。
    /// 参与调用方的事务；没有现有事务时自行提交。调用方负责广播；不触发新消息推送。
    /// </summary>
    public async Task<(Message Message, bool Created)> AddServerMessageAsync(Guid conversationId, Guid senderId, Guid clientMessageId, MessageType type, string? body, string? payload, CancellationToken ct)
    {
        await using var ownedTransaction = db.Database.CurrentTransaction is null ? await db.Database.BeginTransactionAsync(ct) : null;
        // 先取得分配 seq 用的行锁，让并发重试在查询幂等键时就能读到已提交的记录。
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM conversations WHERE id = {conversationId} FOR NO KEY UPDATE", ct);
        var effectiveClientMessageId = clientMessageId;
        while (true)
        {
            var existing = await db.Messages.Include(m => m.Attachments).Include(m => m.Reactions).AsSingleQuery()
                .FirstOrDefaultAsync(m => m.SenderId == senderId && m.ClientMessageId == effectiveClientMessageId, ct);
            if (existing is null) break;
            if (existing.ConversationId == conversationId && existing.Type == type) return (existing, false);

            // 普通消息也可占用这个键。每次从被占用的键派生下一个，重试时沿同一路径找回服务端消息。
            var key = FormattableString.Invariant($"server-msg:{conversationId}:{senderId}:{(int)type}:{effectiveClientMessageId}");
            effectiveClientMessageId = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(key)).AsSpan(0, 16));
        }

        var seq = await NextSeqAsync(conversationId, ct);
        var message = new Message
        {
            ConversationId = conversationId,
            Seq = seq,
            SenderId = senderId,
            ClientMessageId = effectiveClientMessageId,
            Type = type,
            Body = body,
            Payload = payload,
        };
        db.Messages.Add(message);
        await db.SaveChangesAsync(ct);
        if (ownedTransaction is not null) await ownedTransaction.CommitAsync(ct);
        return (message, true);
    }

    /// <summary>类型与载荷一致；引用的 blob 必须存在且发送者有权引用（自己上传或本来就能读到）。</summary>
    /// <summary>在写入服务端消息的事务中确定收件人。参与者原本已读到上一条时，才将新记录一并标为已读。</summary>
    internal async Task<(List<Guid> Members, List<Guid> Unmuted, List<Guid> CaughtUp)> PrepareDeliveryAsync(
        Guid conversationId, List<Guid> participants, long? newSeq, DateTimeOffset now, CancellationToken ct)
    {
        var members = await db.ConversationMembers.Where(m => m.ConversationId == conversationId)
            .Select(m => new { m.UserId, m.MutedUntil }).ToListAsync(ct);
        List<Guid> caughtUp = [];
        if (newSeq is { } seq && participants.Count > 0)
        {
            // RETURNING 只给实际发生更新的人发已读回执。
            caughtUp = await db.Database.SqlQuery<Guid>($"""
                UPDATE conversation_members SET last_read_seq = {seq}
                WHERE conversation_id = {conversationId} AND user_id = ANY({participants.ToArray()}) AND last_read_seq = {seq - 1}
                RETURNING user_id AS "Value"
                """).ToListAsync(ct);
        }
        return (members.Select(m => m.UserId).ToList(),
            members.Where(m => m.MutedUntil == null || m.MutedUntil < now).Select(m => m.UserId).ToList(), caughtUp);
    }

    internal async Task<(Conversation Conversation, string SenderName)> GetNotificationContextAsync(Guid conversationId, Guid senderId)
    {
        var result = await (from c in db.Conversations.AsNoTracking()
                            from u in db.Users
                            where c.Id == conversationId && u.Id == senderId
                            select new { Conversation = c, SenderName = u.DisplayName }).SingleAsync();
        return (result.Conversation, result.SenderName);
    }

    private async Task ValidateAsync(Guid senderId, SendMessageRequest req, CancellationToken ct)
    {
        var attachments = req.Attachments ?? [];
        switch (req.Type)
        {
            case MessageType.Text when string.IsNullOrWhiteSpace(req.Body):
                throw ApiException.BadRequest("文字消息不能为空");
            case MessageType.Text when req.Body!.Length > 10_000:
                throw ApiException.BadRequest("消息过长");
            case MessageType.Image or MessageType.Video or MessageType.Audio or MessageType.File when attachments.Count == 0:
                throw ApiException.BadRequest("附件消息必须带附件");
            case MessageType.Call or MessageType.System:
                throw ApiException.BadRequest("该类型由服务端生成");
        }
        if (attachments.Count > 9) throw ApiException.BadRequest("一条消息最多 9 个附件");
        foreach (var a in attachments)
        {
            if (a.Meta is { Length: > 4_000 }) throw ApiException.BadRequest("附件元数据过长");
            if (!await blobAccess.CanReferenceAsync(a.BlobId, senderId, ct)) throw ApiException.Forbidden("无权引用该文件");
        }
    }

    private async Task<long> NextSeqAsync(Guid conversationId, CancellationToken ct)
    {
        var conn = db.Database.GetDbConnection();
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
        cmd.CommandText = "UPDATE conversations SET last_seq = last_seq + 1 WHERE id = @id RETURNING last_seq";
        var p = cmd.CreateParameter();
        p.ParameterName = "id";
        p.Value = conversationId;
        cmd.Parameters.Add(p);
        var result = await cmd.ExecuteScalarAsync(ct);
        if (result is null || result is DBNull) throw ApiException.NotFound("会话");
        return (long)result;
    }

    public async Task<List<Message>> ListAsync(Guid conversationId, Guid userId, long? beforeSeq, int limit, CancellationToken ct, long? afterSeq = null)
    {
        if (!await IsMemberAsync(conversationId, userId, ct)) throw ApiException.Forbidden("不是该会话成员");
        limit = Math.Clamp(limit, 1, 200);
        // 拆成三条查询：一条消息带多个附件和回应时，单条 JOIN 会行数相乘。排序键 (conversation_id, seq) 唯一，拆开后各条查询的顺序一致
        var q = db.Messages.Include(m => m.Attachments).Include(m => m.Reactions).AsSplitQuery()
            .Where(m => m.ConversationId == conversationId);
        if (beforeSeq is { } b) q = q.Where(m => m.Seq < b);
        if (afterSeq is { } a)
        {
            // 紧挨着 afterSeq 之后的一段（升序取，再倒过来和向前翻页保持一致）
            var after = await q.Where(m => m.Seq > a).OrderBy(m => m.Seq).Take(limit).ToListAsync(ct);
            after.Reverse();
            return after;
        }
        return await q.OrderByDescending(m => m.Seq).Take(limit).ToListAsync(ct);
    }

    public async Task<SyncResultDto> SyncAsync(Guid userId, Dictionary<Guid, long> lastSeqs, CancellationToken ct)
    {
        var result = new SyncResultDto([], [], await RecallsAsync(userId, null, ct));
        var memberOf = await db.ConversationMembers.Where(m => m.UserId == userId).Select(m => m.ConversationId).ToListAsync(ct);
        foreach (var convId in memberOf)
        {
            var since = lastSeqs.GetValueOrDefault(convId, 0);
            var msgs = await db.Messages.Include(m => m.Attachments).Include(m => m.Reactions).AsSplitQuery()
                .Where(m => m.ConversationId == convId && m.Seq > since)
                .OrderBy(m => m.Seq).Take(SyncLimitPerConversation + 1).ToListAsync(ct);
            if (msgs.Count > SyncLimitPerConversation) { result.NeedFullReload.Add(convId); continue; }
            if (msgs.Count > 0) result.Messages[convId] = msgs.Select(MessageDto.From).ToList();
        }
        return result;
    }

    // 撤回保留原 seq。每次重连从头对一次撤回编号，老缓存也能补上；实时事件覆盖翻页期间的新撤回。
    public async Task<RecallPageDto> RecallsAsync(Guid userId, Guid? afterId, CancellationToken ct)
    {
        const int pageSize = 200;
        var q = db.Messages.Where(m => m.DeletedAt != null &&
            db.ConversationMembers.Any(member => member.UserId == userId && member.ConversationId == m.ConversationId));
        if (afterId is { } after) q = q.Where(m => m.Id > after);
        var items = await q.OrderBy(m => m.Id).Select(m => new MessageDeletedDto(m.Id, m.ConversationId, m.Seq))
            .Take(pageSize + 1).ToListAsync(ct);
        if (items.Count <= pageSize) return new(items, null);
        items.RemoveAt(pageSize);
        return new(items, items[^1].MessageId);
    }

    public async Task<long> MarkReadAsync(Guid conversationId, Guid userId, long seq, CancellationToken ct)
    {
        var member = await db.ConversationMembers.FirstOrDefaultAsync(m => m.ConversationId == conversationId && m.UserId == userId, ct)
                     ?? throw ApiException.Forbidden("不是该会话成员");
        if (seq > member.LastReadSeq)
        {
            member.LastReadSeq = seq;
            await db.SaveChangesAsync(ct);
        }
        return member.LastReadSeq;
    }

    /// <summary>表情回应开关：已有则取消，没有则添加。emoji 只允许短字符串（≤ 8 个码点）。</summary>
    public async Task<ReactionsDto> ToggleReactionAsync(Guid messageId, Guid userId, string emoji, CancellationToken ct)
    {
        emoji = (emoji ?? "").Trim();
        if (emoji.Length == 0 || emoji.EnumerateRunes().Count() > 8 || emoji.Any(char.IsWhiteSpace) || emoji.Any(char.IsAsciiLetterOrDigit))
            throw ApiException.BadRequest("无效的表情");
        var m = await db.Messages.Include(x => x.Reactions).FirstOrDefaultAsync(x => x.Id == messageId, ct) ?? throw ApiException.NotFound("消息");
        if (m.DeletedAt is not null) throw ApiException.BadRequest("消息已撤回");
        if (!await IsMemberAsync(m.ConversationId, userId, ct)) throw ApiException.Forbidden("不是该会话成员");

        var existing = m.Reactions.FirstOrDefault(r => r.UserId == userId && r.Emoji == emoji);
        if (existing is not null) m.Reactions.Remove(existing);
        else
        {
            // 每人每条最多 3 种回应，免得刷屏
            if (m.Reactions.Count(r => r.UserId == userId) >= 3) throw ApiException.BadRequest("最多 3 种回应");
            m.Reactions.Add(new MessageReaction { MessageId = m.Id, UserId = userId, Emoji = emoji });
        }
        await db.SaveChangesAsync(ct);
        return new ReactionsDto(m.Id, m.ConversationId, m.Seq, m.Reactions.Select(r => new ReactionDto(r.UserId, r.Emoji)).ToList());
    }

    /// <summary>撤回：发送者本人 2 分钟内，或 Admin 任意时间。</summary>
    public async Task<Message> RecallAsync(Guid messageId, Guid userId, UserRole role, CancellationToken ct)
    {
        var m = await db.Messages.Include(x => x.Attachments).Include(x => x.Reactions).AsSingleQuery()
            .FirstOrDefaultAsync(x => x.Id == messageId, ct) ?? throw ApiException.NotFound("消息");
        var own = m.SenderId == userId && DateTimeOffset.UtcNow - m.CreatedAt <= TimeSpan.FromMinutes(2);
        if (!own && role != UserRole.Admin) throw ApiException.Forbidden("只能撤回 2 分钟内自己发的消息");
        m.DeletedAt ??= DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        return m;
    }
}
