using Microsoft.EntityFrameworkCore;
using PrivateChat.Api.Domain;

namespace PrivateChat.Api.Infrastructure;

public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<User> Users => Set<User>();
    public DbSet<Family> Families => Set<Family>();
    public DbSet<Invite> Invites => Set<Invite>();
    public DbSet<Device> Devices => Set<Device>();
    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();

    public DbSet<Conversation> Conversations => Set<Conversation>();
    public DbSet<ConversationMember> ConversationMembers => Set<ConversationMember>();
    public DbSet<Message> Messages => Set<Message>();
    public DbSet<MessageAttachment> MessageAttachments => Set<MessageAttachment>();
    public DbSet<MessageReaction> MessageReactions => Set<MessageReaction>();

    public DbSet<Blob> Blobs => Set<Blob>();
    public DbSet<BlobClaim> BlobClaims => Set<BlobClaim>();
    public DbSet<DerivedBlob> DerivedBlobs => Set<DerivedBlob>();
    public DbSet<Space> Spaces => Set<Space>();
    public DbSet<DriveNode> DriveNodes => Set<DriveNode>();
    public DbSet<DriveFileRegistration> DriveFileRegistrations => Set<DriveFileRegistration>();
    public DbSet<NodeShare> NodeShares => Set<NodeShare>();

    public DbSet<Post> Posts => Set<Post>();
    public DbSet<PostMedia> PostMedia => Set<PostMedia>();
    public DbSet<Comment> Comments => Set<Comment>();
    public DbSet<Reaction> Reactions => Set<Reaction>();
    public DbSet<Album> Albums => Set<Album>();
    public DbSet<AlbumItem> AlbumItems => Set<AlbumItem>();

    public DbSet<CallSession> CallSessions => Set<CallSession>();
    public DbSet<CallParticipant> CallParticipants => Set<CallParticipant>();
    public DbSet<CallTrack> CallTracks => Set<CallTrack>();
    public DbSet<CallParticipantArchive> CallParticipantArchive => Set<CallParticipantArchive>();

    public DbSet<RemoteSession> RemoteSessions => Set<RemoteSession>();
    public DbSet<DeviceTelemetry> DeviceTelemetry => Set<DeviceTelemetry>();
    public DbSet<DeviceUpdateStatus> DeviceUpdateStatuses => Set<DeviceUpdateStatus>();
    public DbSet<RemoteSessionTelemetry> RemoteSessionTelemetry => Set<RemoteSessionTelemetry>();
    public DbSet<DeviceConnectionEvent> DeviceConnectionEvents => Set<DeviceConnectionEvent>();
    public DbSet<ClientEvent> ClientEvents => Set<ClientEvent>();
    public DbSet<Notification> Notifications => Set<Notification>();
    public DbSet<Job> Jobs => Set<Job>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        // 枚举统一存字符串，便于直接查库；jsonb 列显式标注
        foreach (var et in b.Model.GetEntityTypes())
            foreach (var p in et.GetProperties())
                if ((Nullable.GetUnderlyingType(p.ClrType) ?? p.ClrType).IsEnum) p.SetProviderClrType(typeof(string));

        b.Entity<User>(e =>
        {
            e.HasIndex(x => x.Email).IsUnique();
            e.HasIndex(x => x.Username).IsUnique();
        });
        b.Entity<Invite>(e => e.HasIndex(x => x.Email));
        b.Entity<Device>(e =>
        {
            e.HasIndex(x => x.UserId);
            e.Property(x => x.PushSubscription).HasColumnType("jsonb");
            e.Property(x => x.AllowedControllers).HasColumnType("jsonb");
            e.Property(x => x.TrustedControllers).HasColumnType("jsonb").HasDefaultValueSql("'[]'::jsonb");
            e.Property(x => x.AgentMode).HasMaxLength(16);
        });
        b.Entity<RefreshToken>(e => e.HasIndex(x => x.Hash).IsUnique());

        b.Entity<Conversation>(e => e.HasMany(x => x.Members).WithOne().HasForeignKey(x => x.ConversationId));
        b.Entity<ConversationMember>(e =>
        {
            e.HasKey(x => new { x.ConversationId, x.UserId });
            e.HasIndex(x => x.UserId);
        });
        b.Entity<Message>(e =>
        {
            e.HasIndex(x => new { x.ConversationId, x.Seq }).IsUnique();
            e.HasIndex(x => new { x.SenderId, x.ClientMessageId }).IsUnique();
            e.HasIndex(x => x.ConversationId);
            e.HasIndex(x => x.Id).HasDatabaseName("ix_messages_recalled_id").HasFilter("deleted_at IS NOT NULL");
            e.Property(x => x.Payload).HasColumnType("jsonb");
            e.HasMany(x => x.Attachments).WithOne().HasForeignKey(x => x.MessageId);
            e.HasMany(x => x.Reactions).WithOne().HasForeignKey(x => x.MessageId);
            // 搜索用的 pg_trgm GIN 索引在迁移 Search 里用 SQL 建（部分索引 / 表达式索引，模型里不描述）
        });
        b.Entity<MessageAttachment>(e =>
        {
            e.Property(x => x.Meta).HasColumnType("jsonb");
            e.HasIndex(x => x.BlobId);
        });
        b.Entity<MessageReaction>(e => e.HasKey(x => new { x.MessageId, x.UserId, x.Emoji }));

        b.Entity<Blob>(e =>
        {
            e.HasIndex(x => x.Sha256).IsUnique();
            e.HasIndex(x => x.MediaProbedAt);
        });
        b.Entity<BlobClaim>(e =>
        {
            e.HasKey(x => new { x.BlobId, x.UserId });
            e.HasIndex(x => x.UserId);
        });
        // 每人一个个人空间、全家一个家庭空间（家庭空间 owner 为空，NULLS NOT DISTINCT 保证只有一个）
        b.Entity<Space>(e => e.HasIndex(x => new { x.Type, x.OwnerUserId }).IsUnique().AreNullsDistinct(false));
        b.Entity<DerivedBlob>(e =>
        {
            e.HasIndex(x => new { x.BlobId, x.Variant }).IsUnique();
            e.Property(x => x.Meta).HasColumnType("jsonb");
        });
        b.Entity<DriveNode>(e =>
        {
            e.HasIndex(x => new { x.SpaceId, x.ParentId });
            // 同一目录下（含空间根目录，parent 为空）不能重名；回收站里的不算
            e.HasIndex(x => new { x.SpaceId, x.ParentId, x.Name }).IsUnique().HasFilter("deleted_at IS NULL").AreNullsDistinct(false);
            e.HasIndex(x => x.BlobId);
            e.HasIndex(x => x.TrashRootId);
        });
        b.Entity<DriveFileRegistration>(e => e.HasKey(r => new { r.UserId, r.RequestId }));
        b.Entity<NodeShare>(e =>
        {
            e.HasIndex(x => x.NodeId);
            e.HasIndex(x => x.LinkToken).IsUnique();
        });

        b.Entity<Post>(e =>
        {
            e.HasIndex(x => x.CreatedAt).IsDescending();
            e.HasIndex(x => x.AuthorId);
            e.HasMany(x => x.Media).WithOne().HasForeignKey(x => x.PostId);
        });
        b.Entity<PostMedia>(e =>
        {
            e.Property(x => x.Meta).HasColumnType("jsonb");
            e.HasIndex(x => x.BlobId); // 读权限判断、垃圾回收
        });
        b.Entity<Comment>(e => e.HasIndex(x => new { x.PostId, x.CreatedAt }));
        b.Entity<Reaction>(e => e.HasKey(x => new { x.TargetType, x.TargetId, x.UserId, x.Emoji }));
        b.Entity<AlbumItem>(e =>
        {
            e.HasKey(x => new { x.AlbumId, x.BlobId });
            e.HasIndex(x => x.BlobId);
            // 删相册时条目一起删；相册删掉之后也插不进孤儿条目（孤儿条目会让照片一直对全家可见）
            e.HasOne<Album>().WithMany().HasForeignKey(x => x.AlbumId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<CallSession>(e =>
        {
            e.Property(x => x.DeclinedUserIds).HasDefaultValueSql("'{}'");
            e.HasIndex(x => x.ConversationId);
            // 一个会话同一时间只有一通进行中的通话
            e.HasIndex(x => x.ConversationId, "ActiveConversation").HasDatabaseName("ix_call_sessions_active_conversation").IsUnique().HasFilter("ended_at IS NULL AND conversation_id IS NOT NULL");
            e.HasIndex(x => x.RoomSlug).IsUnique();
            e.HasIndex(x => x.StartedAt);
            e.HasMany(x => x.Participants).WithOne().HasForeignKey(x => x.CallId);
            e.Property(x => x.Diagnostics).HasColumnType("jsonb");
        });
        b.Entity<CallParticipant>(e =>
        {
            e.Property(x => x.PullGeneration).HasDefaultValue(0);
            e.HasIndex(x => new { x.CallId, x.UserId });
            e.HasMany(x => x.Tracks).WithOne().HasForeignKey(x => x.ParticipantId);
            e.Property(x => x.Telemetry).HasColumnType("jsonb");
        });
        // 客厅里删掉的参与者行的遥测（CallService.PruneRoomHistoryAsync 用 SQL 写这张表，表名、列名别改）
        b.Entity<CallParticipantArchive>(e =>
        {
            e.ToTable("call_participant_archive");
            e.Property(x => x.Id).ValueGeneratedNever();
            e.HasIndex(x => new { x.CallId, x.JoinedAt });
            e.Property(x => x.Telemetry).HasColumnType("jsonb");
            e.HasOne<CallSession>().WithMany().HasForeignKey(x => x.CallId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<RemoteSession>(e =>
        {
            e.HasIndex(x => x.TargetDeviceId);
            // 一台设备同一时间只有一个未结束的会话（等待同意或进行中）
            e.HasIndex(x => x.TargetDeviceId, "open_per_device").IsUnique().HasFilter("ended_at IS NULL").HasDatabaseName("ix_remote_sessions_open_per_device");
            e.HasIndex(x => x.StartedAt);
            e.HasIndex(x => x.State).HasFilter("ended_at IS NULL");
            e.Property(x => x.SecureDesktopLevel).HasDefaultValue(0);
            e.Property(x => x.AllowUac).HasDefaultValue(false);
            e.Property(x => x.SecureSummary).HasColumnType("jsonb");
        });
        // 远程协助遥测：硬件快照每台设备一行、每次远程一行，都跟着主表的行删
        b.Entity<DeviceTelemetry>(e =>
        {
            e.HasKey(x => x.DeviceId);
            e.Property(x => x.Data).HasColumnType("jsonb");
            e.HasOne<Device>().WithOne().HasForeignKey<DeviceTelemetry>(x => x.DeviceId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<DeviceUpdateStatus>(e =>
        {
            e.HasKey(x => x.DeviceId);
            e.HasOne<Device>().WithOne().HasForeignKey<DeviceUpdateStatus>(x => x.DeviceId).OnDelete(DeleteBehavior.Cascade);
        });
        // 连接记录：按设备、时间倒着查，删旧的也走这个索引
        b.Entity<DeviceConnectionEvent>(e =>
        {
            e.HasIndex(x => new { x.DeviceId, x.At });
            e.HasOne<Device>().WithMany().HasForeignKey(x => x.DeviceId).OnDelete(DeleteBehavior.Cascade);
        });
        // 页面事件：一天一个（用户、版本、浏览器、代码）一行，upsert 靠这个唯一索引；按 last_at 清理和倒序查
        b.Entity<ClientEvent>(e =>
        {
            e.HasIndex(x => new { x.UserId, x.Day, x.Build, x.Browser, x.Code }).IsUnique();
            e.HasIndex(x => x.LastAt);
            e.Property(x => x.Build).HasMaxLength(16);
            e.Property(x => x.Browser).HasMaxLength(64);
            e.Property(x => x.Platform).HasMaxLength(64);
            e.Property(x => x.Code).HasMaxLength(120);
            e.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<RemoteSessionTelemetry>(e =>
        {
            e.HasKey(x => x.SessionId);
            e.HasIndex(x => x.DeviceId);
            e.HasIndex(x => x.UpdatedAt); // 按时间清理
            e.Property(x => x.Agent).HasColumnType("jsonb");
            e.Property(x => x.Viewer).HasColumnType("jsonb");
            e.HasOne<RemoteSession>().WithOne().HasForeignKey<RemoteSessionTelemetry>(x => x.SessionId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<Notification>(e =>
        {
            e.HasIndex(x => new { x.UserId, x.ReadAt });
            e.Property(x => x.Payload).HasColumnType("jsonb");
        });
        b.Entity<Job>(e =>
        {
            e.HasIndex(x => new { x.Status, x.RunAfter });
            e.Property(x => x.Payload).HasColumnType("jsonb");
        });
    }
}
