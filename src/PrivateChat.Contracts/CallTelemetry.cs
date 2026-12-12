namespace PrivateChat.Contracts.Calls;

/// <summary>
/// 网页上报的通话重连遥测（PUT /api/calls/{id}/telemetry?participantId=，整份覆盖）：这台设备从第一次加入到现在的累计，
/// 重新加入换了参与者行也照样带着前面的。只有固定代码和数字，不带地址、候选、设备名。
/// 代码的取值和网页 web/src/features/calls/telemetry.ts 一一对应，两边一起改。
/// </summary>
/// <param name="Seconds">第一次加入到现在的秒数。</param>
/// <param name="Rebuilds">重建（重新加入 + 重新发布）的总次数；Events 只留最近的若干条。</param>
/// <param name="Reasons">各原因代码的总次数。</param>
/// <param name="Events">最近的重建，旧的在前。</param>
/// <param name="PullRetries">订阅拉不到（对方的轨道还没就绪）、重试的总次数。</param>
/// <param name="Leave">怎么离开的（<see cref="CallTelemetryCodes.LeaveModes"/>）；还在通话里为空。</param>
public sealed record CallTelemetryReport(
    int Seconds,
    int Rebuilds,
    Dictionary<string, int>? Reasons,
    IReadOnlyList<CallRebuildEvent>? Events,
    int PullRetries,
    string? Leave);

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
    int PullRetries);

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
    };
}
