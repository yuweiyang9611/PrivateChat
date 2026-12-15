using PrivateChat.Contracts.Remote;

namespace PrivateChat.Contracts.Calls;

/// <summary>
/// 网页上报的通话遥测（PUT /api/calls/{id}/telemetry?participantId=，整份覆盖）：这台设备从第一次加入到现在的累计，
/// 重新加入换了参与者行也照样带着前面的。只有固定代码和数字，不带地址、候选、设备名。
/// 代码的取值和网页 web/src/features/calls/telemetry.ts 一一对应，两边一起改。
/// Env 之后的几块是第二批加的：旧网页不带就是 null；浏览器拿不到的数也是 null（不拿 0 冒充）。
/// 数字都是整数（网页取整后再报），统计（<see cref="TelemetryStat"/>）和远程协助的同一个。
/// </summary>
/// <param name="Seconds">第一次加入到现在的秒数。</param>
/// <param name="Rebuilds">重建（重新加入 + 重新发布）的总次数；Events 只留最近的若干条。</param>
/// <param name="Reasons">各原因代码的总次数。</param>
/// <param name="Events">最近的重建，旧的在前。</param>
/// <param name="PullRetries">订阅拉不到（对方的轨道还没就绪）、重试的总次数。</param>
/// <param name="Leave">怎么离开的（<see cref="CallTelemetryCodes.LeaveModes"/>）；还在通话里为空。</param>
/// <param name="Env">浏览器短名、系统、网页构建时刻、是否装成了应用。</param>
/// <param name="Startup">这台设备第一次进入这通通话时各步的耗时。</param>
/// <param name="Path">两条连接最后选中的本地候选类型、往返时延、断开次数。</param>
/// <param name="Audio">收到的说话声音（共享屏幕带的电脑声音不算）。</param>
/// <param name="Video">摄像头；没收发过为空。</param>
/// <param name="Screen">共享屏幕；没收发过为空。</param>
/// <param name="Capture">本机麦克风、摄像头的采集情况。</param>
/// <param name="Playback">自动播放被浏览器拦下的次数。</param>
/// <param name="Page">页面在后台、被冻结、心跳失败的情况。</param>
public sealed record CallTelemetryReport(
    int Seconds,
    int Rebuilds,
    Dictionary<string, int>? Reasons,
    IReadOnlyList<CallRebuildEvent>? Events,
    int PullRetries,
    string? Leave,
    CallTelemetryEnv? Env = null,
    CallStartupTelemetry? Startup = null,
    CallPathTelemetry? Path = null,
    CallAudioTelemetry? Audio = null,
    CallVideoTelemetry? Video = null,
    CallVideoTelemetry? Screen = null,
    CallCaptureTelemetry? Capture = null,
    CallPlaybackTelemetry? Playback = null,
    CallPageTelemetry? Page = null);

/// <param name="Browser">"Chrome 131" 这种短名字，不是整串 UA。</param>
/// <param name="Build">网页的构建时刻（yyyyMMddHHmm），开发环境是 dev。</param>
/// <param name="Standalone">装成了应用（PWA）在跑。</param>
public sealed record CallTelemetryEnv(string? Browser, string? Platform, string? Build, bool Standalone);

/// <summary>只记这台设备第一次进入这通通话；毫秒都从进入起算（MicMs / JoinMs / PublishMs 是那一步自己的耗时）。</summary>
/// <param name="Entry">从哪里进来的（<see cref="CallTelemetryCodes.Entries"/>）。</param>
/// <param name="RingMs">主叫：从进入到对方接听。</param>
public sealed record CallStartupTelemetry(
    string? Entry, int? MicMs, int? JoinMs, int? PublishMs, int? PubConnectedMs, int? SubConnectedMs,
    int? FirstRemoteTrackMs, int? FirstAudioPacketMs, int? FirstAudioPlayingMs, int? RingMs, int? FirstVideoFrameMs = null);

/// <param name="Pub">发布连接最后选中的本地候选。</param>
/// <param name="Sub">订阅连接最后选中的本地候选。</param>
/// <param name="PublishDisconnects">发布连接断开时的统计，WithMedia 只看本地发送包。</param>
/// <param name="SubscribeDisconnects">订阅连接断开时的统计，WithMedia 只看本地收到的包。</param>
public sealed record CallPathTelemetry(CallCandidateTelemetry? Pub, CallCandidateTelemetry? Sub, TelemetryStat? RttMs, CallDisconnectTelemetry? Disconnects,
    CallDisconnectTelemetry? PublishDisconnects = null, CallDisconnectTelemetry? SubscribeDisconnects = null,
    IReadOnlyList<CallPathSegment>? Segments = null);

/// <summary>按时间排列的最近八段路径，时长只含连续观测窗口。</summary>
public sealed record CallPathSegment(CallCandidateTelemetry? Pub, CallCandidateTelemetry? Sub, int Seconds);
public sealed record CallPacketSnapshot(bool? Sent, bool? Received, int AgeMs);

/// <param name="LocalType">host / srflx / prflx / relay（relay = 经 TURN 中转）。</param>
/// <param name="Protocol">udp / tcp。</param>
/// <param name="RelayProtocol">中转时到 TURN 的协议：udp / tcp / tls。</param>
public sealed record CallCandidateTelemetry(string? LocalType, string? Protocol, string? RelayProtocol);

/// <param name="Count">进入 disconnected 的次数。</param>
/// <param name="Recovered">宽限期内自己好了的次数。</param>
/// <param name="WithMedia">断开期间在对应连接上仍然观察到发包（发布）或收包（订阅）的次数。</param>
/// <param name="LongestMs">最长一次。</param>
public sealed record CallDisconnectTelemetry(int Count, int Recovered, int WithMedia, int LongestMs);

/// <param name="ConcealPermille">丢包补偿：(Δconcealed − ΔsilentConcealed) / ΔtotalSamplesReceived，千分比。</param>
/// <param name="Outages">断流：对方在发布、已经收到过包，之后整段没来包，包括重建时的等待。</param>
/// <param name="RebuildGapMs">OutageMsTotal 中拆旧连接到首次观测新音频包的部分（含尚未恢复的时长）。</param>
public sealed record CallAudioTelemetry(
    int Seconds, TelemetryStat? LossPermille, TelemetryStat? ConcealPermille, TelemetryStat? JitterBufferMs, int? ConcealmentEvents,
    int Outages, int OutageMsTotal, int LongestOutageMs, int? RebuildGapMs = null);

/// <summary>收发码率按 RTP 字节增量和采样间隔计算（kbps）；丢包率和 NACK / PLI / FIR 请求均为接收侧。</summary>
public sealed record CallVideoTelemetry(
    int ReceiveSeconds, TelemetryStat? Fps, TelemetryStat? Height, int? Freezes, int? FreezeMs,
    int SendSeconds, TelemetryStat? SentFps, TelemetryStat? SentHeight,
    int? LimitedByBandwidthSeconds, int? LimitedByCpuSeconds, int? ResolutionChanges,
    TelemetryStat? ReceivedKbps = null, TelemetryStat? SentKbps = null, TelemetryStat? LossPermille = null,
    int? NackCount = null, int? PliCount = null, int? FirCount = null,
    int? RetransmittedPacketsReceived = null, int? RetransmittedPacketsSent = null);

/// <param name="MicEverHadEnergy">这通通话里麦克风采到过声音没有（浏览器拿不到能量时为空）。</param>
/// <param name="MicSilentLongestMs">麦克风开着（没静音）却连续 ≥15 秒没有能量，最长一次。</param>
public sealed record CallCaptureTelemetry(
    bool? MicEverHadEnergy, int? MicSilentLongestMs, int MicEnded, int MicRecovered, int MicRecoverFailed, int CamEnded, int CamFailed);

public sealed record CallPlaybackTelemetry(int Blocked);

public sealed record CallPageTelemetry(int HiddenSeconds, int HiddenCount, int FrozenCount, int MutedWhileHiddenCount, int HeartbeatFailed, int MaxHeartbeatGapMs);

/// <param name="Reason">触发原因（<see cref="CallTelemetryCodes.Reasons"/>）。</param>
/// <param name="Connection">先出问题的连接：publish / subscribe；不知道为空。</param>
/// <param name="AtSec">加入通话后第几秒开始的。</param>
/// <param name="Outcome">ok / failed / ended / aborted / pending。</param>
/// <param name="Attempts">这一轮调了几次 join。</param>
/// <param name="JoinMs">成功的那次 join 请求耗时。</param>
/// <param name="PublishMs">成功的那次重新发布耗时。</param>
/// <param name="ReadyMs">从开始重建到重新发布成功（含等待）。</param>
/// <param name="FirstRemoteMs">从开始重建到收到对方的第一条媒体轨道。</param>
/// <param name="PullRetries">这一轮拿到对方媒体之前订阅重试的次数。</param>
/// <param name="PubConnectedMs">从本轮开始到新发布连接首次连通。</param>
/// <param name="SubConnectedMs">从本轮开始到新订阅连接首次连通。</param>
/// <param name="FirstAudioPacketMs">从本轮开始到首次在接收统计中观测到对方话音包。</param>
/// <param name="FirstVideoFrameMs">从本轮开始到首次观测到解码成功的摄像头或屏幕帧。</param>
public sealed record CallRebuildEvent(
    string? Reason,
    string? Connection,
    int AtSec,
    string? Outcome,
    int Attempts,
    int? JoinMs,
    int? PublishMs,
    int? ReadyMs,
    int? FirstRemoteMs,
    int PullRetries,
    int? PubConnectedMs = null, int? SubConnectedMs = null, int? FirstAudioPacketMs = null, int? FirstVideoFrameMs = null,
    string? Repair = null, string? PubState = null, string? SubState = null,
    CallPacketSnapshot? Before = null, CallPacketSnapshot? After = null);

public static class CallTelemetryCodes
{
    public static readonly IReadOnlySet<string> Reasons = new HashSet<string>(StringComparer.Ordinal)
    {
        "ice-failed", "ice-disconnected", "transport-closed", "publish-error", "subscribe-error", "first-publish",
        "background", "server-removed", "server-timeout", "server-left", "mic-restored", "session-other",
    };

    /// <summary>不认得的原因都并到这里（网页比服务器新时也不丢次数）。</summary>
    public const string OtherReason = "other";

    public static readonly IReadOnlySet<string> Connections = new HashSet<string>(StringComparer.Ordinal) { "publish", "subscribe" };

    public static readonly IReadOnlySet<string> Outcomes = new HashSet<string>(StringComparer.Ordinal) { "pending", "ok", "failed", "ended", "aborted" };

    public static readonly IReadOnlySet<string> LeaveModes = new HashSet<string>(StringComparer.Ordinal)
    {
        "hangup", "unload", "ended", "replaced", "lost", "setup-failed", "dispose",
        // 关页面时页面正要整页刷新 / 跳走：装新版本、旧代码块失效、重新登录
        "update", "stale-chunk", "reauth",
    };

    public static readonly IReadOnlySet<string> Entries = new HashSet<string>(StringComparer.Ordinal)
    {
        "caller", "dialog", "notification", "notification-answer", "room",
    };

    public static readonly IReadOnlySet<string> CandidateTypes = new HashSet<string>(StringComparer.Ordinal) { "host", "srflx", "prflx", "relay" };

    public static readonly IReadOnlySet<string> Protocols = new HashSet<string>(StringComparer.Ordinal) { "udp", "tcp" };

    public static readonly IReadOnlySet<string> RelayProtocols = new HashSet<string>(StringComparer.Ordinal) { "udp", "tcp", "tls" };
}
