namespace PrivateChat.Api.Domain;

// 远程协助遥测（docs/DESIGN.md 4.8"远程协助遥测"）：只有性能数字、硬件和驱动型号、出错的说明，管理员在设备页的"诊断"里看。
// 内容是 PrivateChat.Contracts.Remote 里那几个记录的 JSON（服务器清理过：字符串截短、列表限长、数字夹到范围内）。

/// <summary>
/// 被控端电脑的硬件和能力（<c>AgentTelemetrySnapshot</c>）：每台设备一行，被控端每次连上服务器后上报一次、覆盖上一次。
/// 单独一张表：devices 那一行每个设备令牌请求都要整行读一遍，几十 KB 的 JSON 不放那里。跟着设备行走（不按时间清理）。
/// </summary>
public class DeviceTelemetry
{
    public Guid DeviceId { get; set; }
    /// <summary>服务器收到的时间（被控电脑自己的时钟可能不准，探测时间在 Data 里）。</summary>
    public DateTimeOffset ReportedAt { get; set; } = DateTimeOffset.UtcNow;
    public string AgentVersion { get; set; } = "";
    /// <summary>AgentTelemetrySnapshot 的 JSON。</summary>
    public string Data { get; set; } = "{}";
}

/// <summary>最近一次安装包检查。首次到达和新版本上线时间都来自服务器。</summary>
public class DeviceUpdateStatus
{
    public Guid DeviceId { get; set; }
    public Guid CheckId { get; set; }
    public DateTimeOffset CheckedAt { get; set; }
    public DateTimeOffset FirstReceivedAt { get; set; }
    public DateTimeOffset ReceivedAt { get; set; }
    public string Source { get; set; } = "";
    public string CurrentVersion { get; set; } = "";
    public string? TargetVersion { get; set; }
    public string State { get; set; } = "";
    public int ElapsedMs { get; set; }
    public string? FailureStage { get; set; }
    public string? ErrorCode { get; set; }
    public DateTimeOffset? ConfirmedAt { get; set; }
}

/// <summary>
/// 一次远程的汇总：被控端那边（<c>AgentSessionTelemetry</c>）和控制端浏览器那边（<c>ViewerSessionTelemetry</c>）各一列，
/// 两边各自每 60 秒覆盖一次、结束时再覆盖一次（Final）；结束汇总之后晚到、秒数又不比它多的中途汇总不覆盖（<c>RemoteTelemetryService</c>）。
/// UpdatedAt 超过 90 天的整行删掉（<c>RemoteTelemetryRetentionWorker</c>）。
/// </summary>
public class RemoteSessionTelemetry
{
    public Guid SessionId { get; set; }
    /// <summary>被控的设备（冗余一份，按设备查最近几次时不用先连 remote_sessions）。</summary>
    public Guid DeviceId { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    /// <summary>AgentSessionTelemetry 的 JSON，被控端还没报过时为空。</summary>
    public string? Agent { get; set; }
    /// <summary>ViewerSessionTelemetry 的 JSON，控制端还没报过时为空。</summary>
    public string? Viewer { get; set; }
}

/// <summary>
/// 被控端连服务器的经过（弱网时连不上 / 掉线），一条一行（<c>DeviceConnectionLogService</c>）：
/// Source "agent" 是被控端攒在本地、连上后补报的（<c>AgentConnectionEvent</c>，At 是被控电脑自己的时钟）；
/// Source "server" 是服务器在 /hubs/agent 上记的上线（online）/ 下线（offline），旧版被控端不报也有。
/// 每台设备只留最新 1000 条、不超过 30 天；跟着设备行删。
/// </summary>
public class DeviceConnectionEvent
{
    public long Id { get; set; }
    public Guid DeviceId { get; set; }
    /// <summary>"agent" / "server"。</summary>
    public string Source { get; set; } = "";
    /// <summary>agent：connect / disconnect / update；server：online / offline。</summary>
    public string Kind { get; set; } = "";
    /// <summary>发生的时间：agent 的是被控电脑自己的时钟，server 的是服务器的。</summary>
    public DateTimeOffset At { get; set; }
    /// <summary>服务器收到（记下）的时间。</summary>
    public DateTimeOffset ReceivedAt { get; set; }
    public string Outcome { get; set; } = "";
    public string? Stage { get; set; }
    public string? Error { get; set; }
    public string? Code { get; set; }
    public int? DurationMs { get; set; }
    public long? Bytes { get; set; }
    public long? TotalBytes { get; set; }
    public string? Transport { get; set; }
    public int? Attempt { get; set; }
    /// <summary>连着几次一模一样的连接失败合成的这一条：一共几次（单独一次为空）和最后一次的时间（被控端的时钟）。</summary>
    public int? Count { get; set; }
    public DateTimeOffset? LastAt { get; set; }
    /// <summary>记下这一条时 devices.agent_version 是什么（被控端最近一次报的版本）。</summary>
    public string? AgentVersion { get; set; }
}
