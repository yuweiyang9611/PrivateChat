using System.Net.WebSockets;
using System.Text.Json;
using PrivateChat.Agent.Session;
using PrivateChat.Agent.Video;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent.Telemetry;

/// <summary>落盘和读回都只认计数、固定类别。异常说明、驱动给的名字和服务端原文不能成为离线记录。</summary>
internal static class SessionFinalPrivacy
{
    internal static AgentSessionTelemetry ForStorage(AgentSessionTelemetry report)
    {
        if (report is not { Final: true, Settings.Count: <= SessionTelemetry.MaxUses, Sizes.Count: <= SessionTelemetry.MaxUses, SentFps: not null,
                SentKbps: not null, TargetKbps: not null, CaptureMs: not null, EncodeMs: not null,
                CpuPercent: not null, RttMs: not null }
            || report.Settings.Any(s => s is null || !Enum.IsDefined(s.Mode)) || report.Sizes.Any(s => s is null))
            throw new JsonException();

        return report with
        {
            AgentVersion = report.AgentVersion is { Length: > 0 and <= 32 } version && Version.TryParse(version, out var parsed)
                ? parsed.ToString() : "",
            Encoder = report.Encoder switch
            {
                "Microsoft H.264（软件）" => report.Encoder,
                { } name when name.EndsWith(EncoderChoice.HardwareSuffix, StringComparison.Ordinal) => "H.264（硬件）",
                _ => "",
            },
            Capture = report.Capture switch
            {
                "测试画面" or "GDI" or "GDI（Windows 安全界面上）" or "GDI（探测还没验证过这块显示器的桌面复制）" => report.Capture,
                { } name when name.StartsWith("GDI（桌面复制不能用", StringComparison.Ordinal) => "GDI（桌面复制不能用）",
                { } name when name.StartsWith("桌面复制", StringComparison.Ordinal) => "桌面复制",
                _ => "",
            },
            Errors = Problems(report.Errors),
            LineProblems = Problems(report.LineProblems),
            PublisherAttempts = report.PublisherAttempts?.Where(a => a is { Outcome: "connected" or "failed" or "pending" or "cancelled" })
                .TakeLast(8).Select(a => a with
                {
                    Strategy = a.Strategy is "all" or "relay" ? a.Strategy : "unknown",
                    FailureStage = a.FailureStage is "iceConfig" or "gather" or "publish" or "handshake" ? a.FailureStage : null,
                    LocalCandidateType = Candidate(a.LocalCandidateType),
                    RemoteCandidateType = Candidate(a.RemoteCandidateType),
                    Error = Problem(a.Error),
                }).ToArray(),
            Desktop = report.Desktop is { } d ? d with
            {
                LastCaptureProblem = Problem(d.LastCaptureProblem),
                PauseReasons = Categories(d.PauseReasons, name => Enum.IsDefined(typeof(RemoteDesktopReason), name)),
                UnknownCauses = Categories(d.UnknownCauses, TelemetryPrivacy.IsUnknownCause),
            } : null,
            Connection = report.Connection is { } c ? c with
            {
                AgentMode = c.AgentMode is "user" or "service" ? c.AgentMode : null,
                TlsMode = c.TlsMode is "system" or "managed" ? c.TlsMode : null,
                Kex = c.Kex is "none" or "X25519MLKEM768" or "X25519Kyber768Draft00" or "X25519" or "P-256" or "P-384" or "P-521" ? c.Kex : null,
                WsCloses = Categories(c.WsCloses, WsClose),
            } : null,
        };
    }

    private static string? Candidate(string? value) => value is "host" or "srflx" or "prflx" or "relay" ? value : null;

    // 保留能定位故障的类别，不复制后面的异常、服务器正文、路径、候选地址等。
    private static readonly string[] ProblemCategories =
    [
        "采集 / 编码出错", "声音采集出错", "声音线程出错", "截屏改用 GDI", "截屏改用桌面复制",
        "去特权后桌面复制不能用", "去特权后硬件编码不能用", "硬件编码器占用桌面，改用软件编码器",
        "硬件编码器没用上", "硬件编码器", "本地画指针出错", "系统没在锁屏，桌面复制却一直被拒",
        "数据通道连接失败", "数据通道断开", "数据通道 90 秒都没连上，会话结束", "远程会话出错",
        "desktop-watch 出错", "键鼠排队一直满着", "键鼠线程出错", "桌面暂停（认不出来）",
        "服务器没有开快速线路", "快速线路保活发送失败", "没接通", "ICE 配置", "收集本地候选", "ICE/DTLS 接通",
    ];

    private static string? Problem(string? note) => string.IsNullOrEmpty(note) ? null :
        ProblemCategories.FirstOrDefault(name => note.StartsWith(name, StringComparison.Ordinal)) ?? "<已脱敏>";

    private static string[] Problems(IReadOnlyList<string>? notes) =>
        notes?.Take(SessionTelemetry.MaxNotes).Select(Problem).OfType<string>().Distinct().ToArray() ?? [];

    private static bool WsClose(string name) =>
        (name.StartsWith("closed:", StringComparison.Ordinal) && name.Length is > 7 and <= 12 && name[7..].All(char.IsAsciiDigit))
        || (name.StartsWith("error:", StringComparison.Ordinal) && (Enum.IsDefined(typeof(WebSocketError), name[6..])
            || name[6..] is "IOException" or "WebSocketException" or "OperationCanceledException" or "ObjectDisposedException"));

    private static string[]? Categories(IReadOnlyList<string>? notes, Func<string, bool> known) =>
        notes?.Where(n => n is { Length: > 0 and <= SessionTelemetry.MaxNoteLength }).Select(n =>
        {
            // SessionTelemetry.Notes 的重复计数只允许十进制数字。
            var index = n.LastIndexOf('（');
            if (index > 0 && n.EndsWith(" 次）", StringComparison.Ordinal) && n.Length - index is > 4 and <= 14
                && n[(index + 1)..^3].All(char.IsAsciiDigit) && known(n[..index])) return n;
            return known(n) ? n : null;
        }).OfType<string>().Take(SessionTelemetry.MaxNotes).ToArray();
}
