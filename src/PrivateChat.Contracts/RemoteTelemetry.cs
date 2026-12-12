namespace PrivateChat.Contracts.Remote;

/// <summary>一台被控设备的最近一次更新检查。同次检查复用 ID 和起始时间，状态、阶段和错误仅使用固定类别。</summary>
public sealed record AgentUpdateStatusReport(
    Guid CheckId, DateTimeOffset CheckedAt, string Source, string CurrentVersion, string? TargetVersion,
    string State, int ElapsedMs, string? FailureStage, string? ErrorCode);

// 远程协助遥测（docs/DESIGN.md"远程协助遥测"）：被控端和控制端浏览器把性能数字、硬件型号报到我们自己的服务器上，管理员在设备页的"诊断"里看。
// 只有数字、型号和出错的说明：不含屏幕内容、键盘输入、剪贴板、窗口标题、文件名。被控端设 PRIVATECHAT_AGENT_TELEMETRY=off 就全都不报。
// 网页那份类型定义是照着这里手写的（web/src/features/remote/telemetry.ts）。

/// <summary>被控端这台电脑的硬件和能力：连上服务器后上报（PUT /api/remote/agent/telemetry）。</summary>
/// <param name="Fingerprint">程序版本、显卡和驱动、显示器算出来的指纹：没变就不重新探测编码器 / 抓屏（用上次的结果）。</param>
/// <param name="RemoteDesktopSession">程序跑在远程桌面（RDP）会话里。</param>
/// <param name="Problems">探测时出的问题（每条截到 300 字）。</param>
public sealed record AgentTelemetrySnapshot(
    string AgentVersion,
    DateTimeOffset CollectedAt,
    string Fingerprint,
    TelemetryOs Os,
    TelemetryCpu Cpu,
    long MemoryBytes,
    IReadOnlyList<TelemetryGpu> Gpus,
    IReadOnlyList<TelemetryDisplay> Displays,
    IReadOnlyList<TelemetryEncoder> Encoders,
    TelemetryCapture Capture,
    bool RemoteDesktopSession,
    IReadOnlyList<string> Problems);

public sealed record TelemetryOs(string ProductName, string DisplayVersion, int Build, int Revision, string Edition, bool Is64Bit);

public sealed record TelemetryCpu(string Name, int Cores, int Threads, int BaseMhz);

/// <param name="Outputs">接在这张卡上的显示器（\\.\DISPLAY1 这种名字）。</param>
public sealed record TelemetryGpu(string Name, int VendorId, int DeviceId, string DriverVersion, long DedicatedMemoryBytes, bool Software, IReadOnlyList<string> Outputs);

/// <param name="Adapter">这块显示器接在哪张显卡上（显卡名）；查不到是 null。</param>
public sealed record TelemetryDisplay(string DeviceName, int Width, int Height, int RefreshHz, int DpiScalePercent, bool Primary, string? Adapter);

/// <summary>一个 H.264 编码器（Media Foundation）：软件的那个和各家显卡的硬件编码器。</summary>
/// <param name="RateControlModes">它接受的码率控制方式：CBR / VBR / Quality / LowDelayVBR / ……（ICodecAPI 问到的）。</param>
/// <param name="QualityMode">能"按质量"编（AVEncCommonQuality 可设）。</param>
/// <param name="PerFrameQp">能逐帧给量化参数（AVEncVideoEncodeQP 可设）。</param>
public sealed record TelemetryEncoder(
    string Name, bool Hardware, int VendorId, bool Activated, bool Async,
    IReadOnlyList<string> RateControlModes,
    bool QualityMode,
    bool PerFrameQp,
    bool LowLatency,
    bool Accepts1080p, bool Accepts4k,
    TelemetryEncodeTest? Test,
    string? Error);

/// <summary>实际编一小段测试画面（系统内存里的 NV12，1920×1080，30 帧）。</summary>
public sealed record TelemetryEncodeTest(int Width, int Height, int Frames, int FramesOut, double FirstFrameMs, double AvgMs, double P90Ms, int Bytes, string? Error);

/// <param name="GdiNativeMs">GDI 按原尺寸截主显示器一帧平均多久（BitBlt）。</param>
/// <param name="GdiScaledMs">GDI 缩到 1280×720 截一帧平均多久（StretchBlt HALFTONE）。</param>
public sealed record TelemetryCapture(
    IReadOnlyList<TelemetryDuplication> Duplication,
    double? GdiNativeMs, double? GdiScaledMs,
    string? Error);

/// <summary>Desktop Duplication 在这块显示器上能不能用（在接着它的那张卡上建 D3D11 设备、DuplicateOutput、取一帧）。</summary>
/// <param name="FrameMs">能用时：画面在动时每来一幅新画面要多久（显卡上缩放转 NV12 + 读回内存），按自动档最大的尺寸（FrameSize）连做 20 次的平均；
/// 和 <see cref="TelemetryCapture.GdiNativeMs"/> 比就知道快了多少。0.8.7 起，老版本没有这几项。</param>
public sealed record TelemetryDuplication(string Output, string? Adapter, bool Ok, double? FirstFrameMs, string? Error,
    double? FrameMs = null, double? FrameP90Ms = null, string? FrameSize = null);

/// <summary>
/// 一次远程里被控端这边的汇总：每 60 秒一次（Final=false），结束时一次（Final=true）。PUT /api/remote/sessions/{id}/telemetry
/// </summary>
/// <param name="Encoder">现在用的编码器（"Microsoft H.264（软件）"）。</param>
/// <param name="Capture">怎么截屏（"GDI"）。</param>
/// <param name="LossPermille">快速线路上控制端每秒的回报：丢包千分比（没走快速线路时 null，下面三个同）。</param>
public sealed record AgentSessionTelemetry(
    string AgentVersion, bool Final,
    int VideoSeconds, int RelaySeconds, int RealtimeSeconds,
    string Encoder, bool QualityMode, string Capture,
    IReadOnlyList<TelemetrySettingsUse> Settings,
    IReadOnlyList<TelemetrySizeUse> Sizes,
    TelemetryStat SentFps, TelemetryStat SentKbps, TelemetryStat TargetKbps,
    TelemetryStat CaptureMs, TelemetryStat EncodeMs, TelemetryStat CpuPercent, TelemetryStat RttMs,
    int CpuBoundSeconds, int SecureDesktopSeconds,
    int AutoNetworkSteps, int AutoCpuSteps, int AutoCpuUndos,
    int KeyFramesRequested, int Stalls, int RelaySendDrops,
    int MaxFpsCaps, int MinMaxFps,
    int LineConnects, int LineFailures, IReadOnlyList<string> LineProblems,
    TelemetryStat? LossPermille, TelemetryStat? ReceivedKbps, TelemetryStat? JitterBufferMs, TelemetryStat? ViewerFps,
    IReadOnlyList<string> Errors, IReadOnlyList<PublisherAttemptTelemetry>? PublisherAttempts = null,
    SecureDesktopSummary? Secure = null, AgentDesktopTelemetry? Desktop = null, AgentConnectionTelemetry? Connection = null,
    AgentRelayRateTelemetry? RelayRate = null);

public sealed record AgentDesktopTelemetry(int? NormalSeconds = null, int? SecurePromptSeconds = null,
    int? LockScreenSeconds = null, int? SignInSeconds = null, int? UnknownSeconds = null, int? Transitions = null,
    IReadOnlyList<string>? PauseReasons = null, IReadOnlyList<string>? UnknownCauses = null, int? CaptureDeniedCount = null,
    string? LastCaptureProblem = null, int? DisplayWakeAttempts = null, int? InputDroppedCount = null);

/// <param name="Kex">被控端到服务器这条连接用的密钥交换（Cloudflare 的 /cdn-cgi/trace 报的 kex，如 X25519MLKEM768）；
/// 服务器地址是 http 时是 "none"，不经 Cloudflare、没量到时 null。</param>
public sealed record AgentConnectionTelemetry(string? AgentMode = null, string? TlsMode = null,
    int? WsReconnects = null, int? AudioSeconds = null, int? FirstFrameMs = null, string? Kex = null, IReadOnlyList<string>? WsCloses = null);

/// <summary>中继（标准线路）的码率控制（0.8.18 起）：降过几次；该降、但线路空着（最近一秒发的不到目标的四分之一）所以没降几次。</summary>
public sealed record AgentRelayRateTelemetry(int? Decreases = null, int? IdleHolds = null);

/// <summary>被控端上报的安全桌面使用情况，供会话记录参考。</summary>
public sealed record SecureDesktopSummary(int UacSeeSeconds, int UacOperateSeconds, int LockSeconds, int SasPresses,
    bool UnlockedByRemote, bool Relocked);

public sealed record PublisherAttemptTelemetry(
    int Attempt, string Outcome, string Strategy, int TotalMs, int? IceConfigMs, int? GatherMs,
    int? PublishMs, int? HandshakeMs, string? LocalCandidateType, string? RemoteCandidateType,
    string? FailureStage = null, string? Error = null);

/// <summary>每秒一个样本的统计（Samples=0 时其余都是 0）。</summary>
public sealed record TelemetryStat(int Samples, double Mean, double Min, double P10, double P50, double P90, double Max);

public sealed record TelemetrySettingsUse(RemoteVideoMode Mode, int MaxWidth, int MaxHeight, int Fps, int MaxKbps, int Seconds);

public sealed record TelemetrySizeUse(int Width, int Height, int Seconds);

/// <summary>
/// 一次远程里控制端浏览器这边的汇总（看到的才是用户觉得卡不卡）。POST /api/remote/sessions/{id}/viewer-telemetry
/// （每 60 秒一次，结束 / 关页面时用 sendBeacon 再发一次）。
/// </summary>
/// <param name="Freezes">该有画面却超过 500 ms 没出新帧算一次卡住：次数（最长一次、加起来多久见后两个）。</param>
/// <param name="Kex">浏览器到服务器这条连接用的密钥交换，取值同 <see cref="AgentConnectionTelemetry.Kex"/>。</param>
/// <param name="VisibleSeconds">页面在前台、连着对方的累计秒数（2026-12-12 起）：Seconds 连页面在后台的时间也算，
/// 解码帧率、卡住只在前台看，拿它当分母才不偏乐观。老页面没有，是 null。</param>
/// <param name="PageLoads">这次远程里这个浏览器标签页加载了几次（刷新后接着同一次远程 +1；2026-12-12 起，老页面是 null）。</param>
/// <param name="Quiet">标准线路上对方电脑连续 5 秒以上什么都没发过来（中继连接还挂着）的次数和最长一次（2026-12-12 起）。</param>
/// <param name="ReloadReasons">PageLoads 里每次重新加载的原因计数（2026-12-12 起，老页面是 null）。</param>
public sealed record ViewerSessionTelemetry(
    bool Final, string Browser, string Platform,
    int ScreenWidth, int ScreenHeight, double DevicePixelRatio, int HardwareConcurrency,
    int Seconds, int RelaySeconds, int RealtimeSeconds,
    TelemetryStat DecodedFps,
    int Freezes, int LongestFreezeMs, int FreezeMsTotal,
    int KeyFrameRequests, int MaxFpsCaps, int MinMaxFps,
    int RealtimeReconnects, IReadOnlyList<string> LineProblems,
    TelemetryStat? JitterBufferMs, TelemetryStat? LossPermille,
    IReadOnlyList<string> Errors, ViewerStartupTelemetry? Startup = null, ViewerPlaybackTelemetry? Playback = null,
    ViewerDesktopTelemetry? Desktop = null, int? RelayReconnects = null, int? AudioSeconds = null, string? Kex = null,
    ViewerLinesTelemetry? Lines = null, ViewerNetworkTelemetry? Network = null,
    int? VisibleSeconds = null, int? PageLoads = null, ViewerQuietTelemetry? Quiet = null,
    ViewerReloadReasons? ReloadReasons = null);

/// <summary>
/// 这个标签页为什么被重新加载（PageLoads 加一的那几次，按原因计数）：Update = 点了"立即更新"，StaleChunk = 旧分片打不开自动刷新，
/// Reauth = 登录过期跳去重新验证，Other = 不是我们发起的（用户自己刷新、浏览器恢复页面等）。
/// </summary>
public sealed record ViewerReloadReasons(int? Update = null, int? StaleChunk = null, int? Reauth = null, int? Other = null);

/// <summary>
/// 标准线路上"对方暂时没响应"（2026-12-12 起）：页面在前台、画面不在快速线路上时，连续 5 秒没从中继收到对方电脑的任何帧算一次。
/// Count：几次；LongestMs：最长一次从最后收到帧起到又收到帧（或者不再看）为止多少毫秒。
/// </summary>
public sealed record ViewerQuietTelemetry(int? Count = null, int? LongestMs = null);

/// <summary>
/// 控制端的线路（0.8.18 起）。Initial：开始时用的哪条（relay / realtime，就是用户上次的选择）；ToRealtime / ToRelay：在菜单里手动切了几次；
/// OverlayToRelay：在"快速线路没接上"的提示上点"用标准线路"几次；FastSegmentMs：快速线路每次出了画面之后撑了多久（每段一个样本）；
/// RelayCloses：中继连接每次断开的关闭码（"1006"、"1001"……，不是正常关闭的后面写"非正常"）。
/// </summary>
public sealed record ViewerLinesTelemetry(string? Initial = null, int? ToRealtime = null, int? ToRelay = null, int? OverlayToRelay = null,
    TelemetryStat? FastSegmentMs = null, IReadOnlyList<string>? RelayCloses = null);

/// <summary>
/// 控制端浏览器的网络（0.8.18 起）：开始时 navigator.connection 报的类型（slow-2g / 2g / 3g / 4g）、估计带宽和往返（只有 Chromium 系有），
/// 之后它报了几次变化、页面收到几次"断网"（offline）。
/// </summary>
public sealed record ViewerNetworkTelemetry(string? EffectiveType = null, int? DownlinkKbps = null, int? RttMs = null, int? Changes = null, int? Offline = null);

public sealed record ViewerDesktopTelemetry(int? PauseCount = null, int? PausedMs = null, IReadOnlyList<string>? PauseReasons = null,
    int? LockScreenSeconds = null, int? SecurePromptSeconds = null);

public sealed record ViewerStartupTelemetry(int? RequestToFirstFrameMs, int? ConnectToFirstFrameMs,
    string? FirstFrameLine, IReadOnlyList<ViewerFastAttemptTelemetry> Attempts);

/// <summary>
/// 控制端一次拉快速线路的经过。0.8.22 起还有：从开始拉流起到交回 answer（AnswerMs）、ICE 连上（IceMs）、DTLS 也握完（ConnectedMs）、
/// 收到第一个画面包（FirstPacketMs，每 250 ms 看一次统计，精度就是这么多）各用了多久；
/// 到出第一帧（没出就是到失败 / 取消）为止收到的画面包、丢的包、字节、要过几次重发（NACK）、几次关键帧（PLI + FIR）、
/// 解出几帧、到 SFU 的往返（毫秒）。弱网上用来分清慢在握手、在第一个包、还是在补包。
/// </summary>
public sealed record ViewerFastAttemptTelemetry(int Attempt, string Outcome, int TotalMs,
    int? PublisherWaitMs, int? PullToFirstFrameMs, int? GatherMs = null, string? LocalCandidateType = null,
    string? RemoteCandidateType = null, string? FailureReason = null,
    int? AnswerMs = null, int? IceMs = null, int? ConnectedMs = null, int? FirstPacketMs = null,
    int? Packets = null, int? PacketsLost = null, int? Bytes = null, int? Nacks = null, int? Plis = null,
    int? FramesDecoded = null, int? RttMs = null);

public sealed record ViewerPlaybackTelemetry(int? FastFramesDecoded, int? FastFramesDropped, int? FastNackRequests,
    int? FastRetransmittedPackets, TelemetryStat? FastDecodeMs, TelemetryStat? RelayDecodeQueue, int? RelaySkippedUntilKey);

// ---- 连接记录（2026-12-05 加，0.8.20）：弱网时被控端连不上 / 掉线的经过 ----

/// <summary>被控端攒在本地、连上服务器后补报的连接记录（PUT /api/remote/agent/connection-log，一次最多 200 条，旧的在前）。</summary>
public sealed record AgentConnectionLogReport(IReadOnlyList<AgentConnectionEvent> Events);

/// <summary>
/// 一条连接记录。Kind："connect"（一次连服务器的尝试，含自动重连的每一次）、"disconnect"（连着的断了）、"update"（一次下载安装包）。
/// Outcome：connect 是 "ok" / "failed"；disconnect 是 "serverClosed"（服务器关的）/ "error"（网络出错、超时）/ "local"（自己停的）；update 是 "ok" / "failed" / "cancelled"。
/// Stage（失败卡在哪一步）：connect 是 "dns" / "tcp" / "tls" / "proxy" / "negotiate" / "websocket" / "handshake"；update 是 "manifest" / "download" / "verify"。
/// Error（分类）："timeout" / "refused" / "reset" / "unreachable" / "dns" / "tls" / "proxy" / "http401" / "http403" / "http404" / "http5xx" / "httpOther" / "cancelled" / "other"。
/// Code：具体的码（SocketError 的名字、HTTP 状态号、异常类型名），最多 40 个字符，只有字母数字和 _ . -。
/// DurationMs：connect 是这次尝试用了多久；disconnect 是断之前连了多久；update 是下载用了多久。
/// Bytes / TotalBytes：update 收到了多少 / 应该多少。Transport："bundled"（自带 TLS）/ "system"（系统 TLS）。Attempt：断开后第几次重连（0 = 不是重连）。
/// Count / LastAt：连着好几次一模一样的连接失败（同一步、同一原因、同一个码）合成一条，At 是第一次、LastAt 是最后一次、Count 是一共几次
/// （长时间断线时不至于被重复的失败挤掉开头那条断开原因）；单独一次时都是空。
/// 不含 IP 地址和报错原文。
/// </summary>
public sealed record AgentConnectionEvent(string Kind, DateTimeOffset At, string Outcome, string? Stage = null, string? Error = null, string? Code = null,
    int? DurationMs = null, long? Bytes = null, long? TotalBytes = null, string? Transport = null, int? Attempt = null,
    int? Count = null, DateTimeOffset? LastAt = null);
