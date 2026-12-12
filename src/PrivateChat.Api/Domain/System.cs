using PrivateChat.Contracts.Remote;

namespace PrivateChat.Api.Domain;

public class RemoteSession
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid ControllerUserId { get; set; }
    public Guid TargetDeviceId { get; set; }
    public RemoteSessionMode Mode { get; set; }
    public RemoteConsentType Consent { get; set; }
    public RemoteSessionState State { get; set; }
    public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.UtcNow;
    /// <summary>等待同意的截止时间（Pending 时有意义）。</summary>
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? AcceptedAt { get; set; }
    public DateTimeOffset? EndedAt { get; set; }
    /// <summary>declined / timeout / controller / agent / stopped / revoked / disconnected / replaced。</summary>
    public string? EndReason { get; set; }
    /// <summary>因一端缺席而结束（disconnected）时缺的是哪一端：controller / agent / both；其它结束方式为空。</summary>
    public string? EndMissing { get; set; }
    /// <summary>结束时触发超时的那一端已经缺席了多少毫秒（两端都超时取较长的）；其它结束方式为空。</summary>
    public int? EndAbsentMs { get; set; }
    public long BytesRelayed { get; set; }
    /// <summary>服务器给这次远程的最高档，发起后只能调低。</summary>
    public int SecureDesktopLevel { get; set; }
    public bool AllowUac { get; set; }
    /// <summary>被控端报的安全桌面使用情况（JSON）。</summary>
    public string? SecureSummary { get; set; }
}

public class Notification
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid UserId { get; set; }
    public string Type { get; set; } = "";
    public string? Payload { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? ReadAt { get; set; }
}

public enum JobStatus { Pending, Running, Done, Failed }

/// <summary>持久化任务队列：缩略图、转码、推送、GC 等。HostedService 用 FOR UPDATE SKIP LOCKED 领取。</summary>
public class Job
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public string Type { get; set; } = "";
    public string? Payload { get; set; }
    public JobStatus Status { get; set; } = JobStatus.Pending;
    public int Attempts { get; set; }
    public DateTimeOffset RunAfter { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? LockedUntil { get; set; }
    public string? LastError { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
