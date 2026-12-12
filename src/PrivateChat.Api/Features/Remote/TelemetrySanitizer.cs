using System.Text;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Api.Features.Remote;

/// <summary>
/// 遥测进库之前清理一遍（被控端、浏览器发来的都不可信，管理员看到的就是清理完的这一份）：
/// - 字符串：控制字符换成空格（jsonb 不收 \u0000）、去掉落单的半个代理项、截短——说明（问题、出错）300 字，名字 200 字，版本号 32 字，
///   浏览器 / 系统 64 字（只该是"Chrome 131"这种短名字，整串 UA 带进来也截掉大半）。缺了的（null）补成空字符串。
/// - 列表：缺了补空列表、去掉空项；一般最多 32 项，问题 / 出错 / 线路问题最多 20 条。
/// - 数字：小数不是有限值的当 0，都不小于 0；尺寸、帧率、比例这些有明确范围的夹到范围内；小数留 3 位。
/// - 统计：Samples 为 0 时其余都是 0（合同里就这么约定的）。枚举不认识的值当 Auto。
/// 纯函数，单元测试直接调。
/// </summary>
public static class TelemetrySanitizer
{
    public const int MaxText = 300;
    public const int MaxName = 200;
    public const int MaxVersion = 32;
    public const int MaxBrowser = 64;
    public const int MaxItems = 32;
    public const int MaxMessages = 20;
    private const int MaxPixels = 16384;
    private const int MaxFps = 1000;
    private const double MaxValue = 1e9;
    private const long MaxBytes = 1L << 50;

    public static AgentTelemetrySnapshot Snapshot(AgentTelemetrySnapshot s) => new(
        Text(s.AgentVersion, MaxVersion),
        s.CollectedAt.ToUniversalTime(),
        Text(s.Fingerprint, MaxName),
        Os(s.Os),
        Cpu(s.Cpu),
        Bytes(s.MemoryBytes),
        Items(s.Gpus, Gpu),
        Items(s.Displays, Display),
        Items(s.Encoders, Encoder),
        Capture(s.Capture),
        s.RemoteDesktopSession,
        Texts(s.Problems, MaxMessages, MaxText));

    public static AgentSessionTelemetry AgentSession(AgentSessionTelemetry t) => new(
        Text(t.AgentVersion, MaxVersion), t.Final,
        Count(t.VideoSeconds), Count(t.RelaySeconds), Count(t.RealtimeSeconds),
        Text(t.Encoder, MaxName), t.QualityMode, Text(t.Capture, MaxName),
        Items(t.Settings, Setting),
        Items(t.Sizes, Size),
        Stat(t.SentFps), Stat(t.SentKbps), Stat(t.TargetKbps),
        Stat(t.CaptureMs), Stat(t.EncodeMs), Stat(t.CpuPercent), Stat(t.RttMs),
        Count(t.CpuBoundSeconds), Count(t.SecureDesktopSeconds),
        Count(t.AutoNetworkSteps), Count(t.AutoCpuSteps), Count(t.AutoCpuUndos),
        Count(t.KeyFramesRequested), Count(t.Stalls), Count(t.RelaySendDrops),
        Count(t.MaxFpsCaps), Range(t.MinMaxFps, MaxFps),
        Count(t.LineConnects), Count(t.LineFailures), Texts(t.LineProblems, MaxMessages, MaxText),
        StatOrNull(t.LossPermille), StatOrNull(t.ReceivedKbps), StatOrNull(t.JitterBufferMs), StatOrNull(t.ViewerFps),
        Texts(t.Errors, MaxMessages, MaxText),
        t.PublisherAttempts?.Where(a => a is { Attempt: > 0, Outcome: "connected" or "failed" or "cancelled" or "pending" })
            .TakeLast(8).Select(a => new PublisherAttemptTelemetry(
                a.Attempt, a.Outcome, a.Strategy is "all" or "relay" ? a.Strategy : "unknown", Duration(a.TotalMs),
                DurationOrNull(a.IceConfigMs), DurationOrNull(a.GatherMs), DurationOrNull(a.PublishMs), DurationOrNull(a.HandshakeMs),
                Candidate(a.LocalCandidateType), Candidate(a.RemoteCandidateType),
                a.Outcome == "failed" && a.FailureStage is "iceConfig" or "gather" or "publish" or "handshake" ? a.FailureStage : null,
                a.Outcome == "failed" ? Diagnostic(a.Error) : null)).ToArray(),
        t.Secure is { } secure ? new SecureDesktopSummary(Count(secure.UacSeeSeconds), Count(secure.UacOperateSeconds),
            Count(secure.LockSeconds), Count(secure.SasPresses), secure.UnlockedByRemote, secure.Relocked) : null,
        t.Desktop is { } d ? new AgentDesktopTelemetry(Seconds(d.NormalSeconds), Seconds(d.SecurePromptSeconds),
            Seconds(d.LockScreenSeconds), Seconds(d.SignInSeconds), Seconds(d.UnknownSeconds), Events(d.Transitions),
            Reasons(d.PauseReasons), Reasons(d.UnknownCauses, unknown: true), Events(d.CaptureDeniedCount),
            Diagnostic(d.LastCaptureProblem), Events(d.DisplayWakeAttempts), Events(d.InputDroppedCount)) : null,
        t.Connection is { } c ? new AgentConnectionTelemetry(c.AgentMode is "service" or "user" ? c.AgentMode : null,
            c.TlsMode is "managed" or "system" ? c.TlsMode : null, Events(c.WsReconnects), Seconds(c.AudioSeconds), Clamp(c.FirstFrameMs, 86_400_000),
            KeyExchange(c.Kex), Categories(c.WsCloses, WsClose)) : null,
        t.RelayRate is { } rate ? new AgentRelayRateTelemetry(Events(rate.Decreases), Events(rate.IdleHolds)) : null);

    public static ViewerSessionTelemetry Viewer(ViewerSessionTelemetry v) => new(
        v.Final, Text(v.Browser, MaxBrowser), Text(v.Platform, MaxBrowser),
        Range(v.ScreenWidth, MaxPixels), Range(v.ScreenHeight, MaxPixels), Number(v.DevicePixelRatio, 16), Range(v.HardwareConcurrency, 4096),
        Count(v.Seconds), Count(v.RelaySeconds), Count(v.RealtimeSeconds),
        Stat(v.DecodedFps),
        Count(v.Freezes), Count(v.LongestFreezeMs), Count(v.FreezeMsTotal),
        Count(v.KeyFrameRequests), Count(v.MaxFpsCaps), Range(v.MinMaxFps, MaxFps),
        Count(v.RealtimeReconnects), Texts(v.LineProblems, MaxMessages, MaxText),
        StatOrNull(v.JitterBufferMs), StatOrNull(v.LossPermille),
        Texts(v.Errors, MaxMessages, MaxText),
        v.Startup is { } start ? new ViewerStartupTelemetry(
            DurationOrNull(start.RequestToFirstFrameMs), DurationOrNull(start.ConnectToFirstFrameMs),
            start.FirstFrameLine is "relay" or "realtime" ? start.FirstFrameLine : null,
            (start.Attempts ?? []).Where(a => a is { Attempt: > 0, Outcome: "firstFrame" or "failed" or "cancelled" or "pending" })
                .TakeLast(8).Select(a => new ViewerFastAttemptTelemetry(a.Attempt, a.Outcome, Duration(a.TotalMs),
                    DurationOrNull(a.PublisherWaitMs), DurationOrNull(a.PullToFirstFrameMs), Clamp(a.GatherMs, 86_400_000),
                    Candidate(a.LocalCandidateType), Candidate(a.RemoteCandidateType), a.Outcome == "failed" ? Diagnostic(a.FailureReason) : null,
                    DurationOrNull(a.AnswerMs), DurationOrNull(a.IceMs), DurationOrNull(a.ConnectedMs), DurationOrNull(a.FirstPacketMs),
                    NonnegativeOrNull(a.Packets), NonnegativeOrNull(a.PacketsLost), NonnegativeOrNull(a.Bytes), NonnegativeOrNull(a.Nacks),
                    NonnegativeOrNull(a.Plis), NonnegativeOrNull(a.FramesDecoded), Clamp(a.RttMs, 60_000))).ToArray()) : null,
        v.Playback is { } p ? new ViewerPlaybackTelemetry(
            NonnegativeOrNull(p.FastFramesDecoded), NonnegativeOrNull(p.FastFramesDropped), NonnegativeOrNull(p.FastNackRequests),
            NonnegativeOrNull(p.FastRetransmittedPackets), p.FastDecodeMs is { Samples: > 0 } ? Stat(p.FastDecodeMs) : null,
            p.RelayDecodeQueue is { Samples: > 0 } ? Stat(p.RelayDecodeQueue) : null, NonnegativeOrNull(p.RelaySkippedUntilKey)) : null,
        v.Desktop is { } d ? new ViewerDesktopTelemetry(Events(d.PauseCount), Clamp(d.PausedMs, 604_800_000), Reasons(d.PauseReasons),
            Seconds(d.LockScreenSeconds), Seconds(d.SecurePromptSeconds)) : null, Events(v.RelayReconnects), Seconds(v.AudioSeconds),
        KeyExchange(v.Kex),
        v.Lines is { } l ? new ViewerLinesTelemetry(l.Initial is "relay" or "realtime" ? l.Initial : null,
            Events(l.ToRealtime), Events(l.ToRelay), Events(l.OverlayToRelay),
            l.FastSegmentMs is { Samples: > 0 } ? Stat(l.FastSegmentMs) : null, Categories(l.RelayCloses, RelayClose)) : null,
        v.Network is { } n ? new ViewerNetworkTelemetry(n.EffectiveType is "slow-2g" or "2g" or "3g" or "4g" ? n.EffectiveType : null,
            Clamp(n.DownlinkKbps, 10_000_000), Clamp(n.RttMs, 60_000), Events(n.Changes), Events(n.Offline)) : null,
        // 可见秒数不该比总秒数多（不信浏览器，夹一下）；页面加载次数、静默次数照计数收
        v.VisibleSeconds is { } visible ? Math.Min(Range(visible, 604_800), Count(v.Seconds)) : null, Clamp(v.PageLoads, 100_000),
        v.Quiet is { } q ? new ViewerQuietTelemetry(Events(q.Count), Clamp(q.LongestMs, 604_800_000)) : null,
        // 重载原因各是页面加载次数的一部分，同一个上限
        v.ReloadReasons is { } r ? new ViewerReloadReasons(Clamp(r.Update, 100_000), Clamp(r.StaleChunk, 100_000),
            Clamp(r.Reauth, 100_000), Clamp(r.Other, 100_000)) : null);

    // ---- 连接记录（AgentConnectionLogReport，0.8.20 起）----

    public const int MaxConnectionEvents = 200;
    public static readonly TimeSpan ConnectionEventMaxAge = TimeSpan.FromDays(30);
    public static readonly TimeSpan ConnectionEventMaxAhead = TimeSpan.FromDays(1);
    private const int MaxConnectionDurationMs = 604_800_000; // 7 天
    private const long MaxConnectionBytes = 2L << 30;       // 2 GB
    private const int MaxConnectionAttempt = 10_000;
    private const int MaxConnectionCount = 1_000_000;

    /// <summary>每种 Kind 认得的 Outcome 和 Stage（照合同里 AgentConnectionEvent 的注释）。disconnect 没有 Stage。</summary>
    private static readonly Dictionary<string, (HashSet<string> Outcomes, HashSet<string> Stages)> ConnectionKinds = new(StringComparer.Ordinal)
    {
        ["connect"] = (["ok", "failed"], ["dns", "tcp", "tls", "proxy", "negotiate", "websocket", "handshake"]),
        ["disconnect"] = (["serverClosed", "error", "local"], []),
        ["update"] = (["ok", "failed", "cancelled"], ["manifest", "download", "verify"]),
    };
    private static readonly HashSet<string> ConnectionErrors = new(StringComparer.Ordinal)
    {
        "timeout", "refused", "reset", "unreachable", "dns", "tls", "proxy",
        "http401", "http403", "http404", "http5xx", "httpOther", "cancelled", "other",
    };

    /// <summary>
    /// 被控端补报的连接记录，进库之前清理：
    /// - 多于 <see cref="MaxConnectionEvents"/> 条的（合同里说了最多 200 条，多了是被控端的毛病）只留最后（最新的）200 条，照样收；
    /// - Kind / Outcome / Stage / Error 不在合同列的范围里的（包括 disconnect 带了 Stage）整条不要；At 在 30 天前、或者比服务器的时间晚 1 天以上的整条不要；
    /// - Code 不是 1–40 个字母数字和 _ . - 的当空，Transport 不是 bundled / system 的当空；
    /// - 数字夹到范围内：DurationMs 0–7 天，Bytes / TotalBytes 0–2 GB，Attempt 0–10000，Count（合成的次数）2–1000000；
    /// - Count 不到 2 的当单独一次（Count、LastAt 都当空）；LastAt 早于 At、或者比服务器的时间晚 1 天以上的当空。
    /// 顺序不变（旧的在前）。
    /// </summary>
    public static List<AgentConnectionEvent> ConnectionLog(AgentConnectionLogReport report, DateTimeOffset now)
    {
        var events = report.Events ?? [];
        var result = new List<AgentConnectionEvent>(Math.Min(events.Count, MaxConnectionEvents));
        foreach (var e in events.Skip(Math.Max(0, events.Count - MaxConnectionEvents)))
        {
            if (e?.Kind is null || !ConnectionKinds.TryGetValue(e.Kind, out var kind)) continue;
            if (e.Outcome is null || !kind.Outcomes.Contains(e.Outcome)) continue;
            if (e.Stage is not null && !kind.Stages.Contains(e.Stage)) continue;
            if (e.Error is not null && !ConnectionErrors.Contains(e.Error)) continue;
            var at = e.At.ToUniversalTime();
            var repeated = e.Count is > 1;
            if (at < now - ConnectionEventMaxAge || at > now + ConnectionEventMaxAhead) continue;
            result.Add(new AgentConnectionEvent(e.Kind, at, e.Outcome, e.Stage, e.Error, ConnectionCode(e.Code),
                Clamp(e.DurationMs, MaxConnectionDurationMs),
                e.Bytes is { } bytes ? Math.Clamp(bytes, 0, MaxConnectionBytes) : null,
                e.TotalBytes is { } total ? Math.Clamp(total, 0, MaxConnectionBytes) : null,
                e.Transport is "bundled" or "system" ? e.Transport : null,
                Clamp(e.Attempt, MaxConnectionAttempt),
                repeated ? Math.Min(e.Count!.Value, MaxConnectionCount) : null,
                repeated && e.LastAt is { } last && last.ToUniversalTime() >= at && last.ToUniversalTime() <= now + ConnectionEventMaxAhead ? last.ToUniversalTime() : null));
        }
        return result;
    }

    /// <summary>连接记录里的 Code（SocketError 的名字、HTTP 状态号、异常类型名）：1–40 个字母、数字、_ . -，别的当空。</summary>
    public static string? ConnectionCode(string? code) =>
        code is { Length: > 0 and <= 40 } && code.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '.' or '-') ? code : null;

    /// <summary>被控端数据通道怎么断的："closed:1001"（对面关的，关闭码）、"error:ConnectionClosedPrematurely"（出错的种类）。</summary>
    private static readonly System.Text.RegularExpressions.Regex WsClose = new(@"^(closed:\d{1,5}|error:[A-Za-z]{1,40})$");
    /// <summary>控制端中继连接的关闭码："1006"，不是正常关闭的后面写"非正常"。</summary>
    private static readonly System.Text.RegularExpressions.Regex RelayClose = new(@"^\d{1,5}( 非正常)?$");
    private static readonly System.Text.RegularExpressions.Regex CountSuffix = new(@"^(?<text>.+)（(?<n>\d{1,9}) 次）$");
    private static readonly System.Text.RegularExpressions.Regex Overflow = new(@"^另有 \d{1,9} 次别的问题$");

    /// <summary>只收认得的类别（可以带"（N 次）"），加上满了之后的"另有 N 次别的问题"；最多 <see cref="MaxMessages"/> 条。</summary>
    private static List<string>? Categories(IReadOnlyList<string>? list, System.Text.RegularExpressions.Regex allowed)
    {
        if (list is null) return null;
        return list.Where(item => item is not null && item.Length <= 80
                && (Overflow.IsMatch(item) || allowed.IsMatch(CountSuffix.Match(item) is { Success: true } m ? m.Groups["text"].Value : item)))
            .Take(MaxMessages).ToList();
    }

    /// <summary>密钥交换的组名（如 X25519MLKEM768）或 "none"：只收字母、数字、下划线、连字符，最多 40 个。</summary>
    private static string? KeyExchange(string? name) =>
        name is { Length: > 0 and <= 40 } && name.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-') ? name : null;

    private static int? Clamp(int? value, int max) => value.HasValue ? Range(value.Value, max) : null;
    private static int? Seconds(int? value) => Clamp(value, 604_800);
    private static int? Events(int? value) => Clamp(value, 100_000_000);
    private static string? Diagnostic(string? message)
    {
        if (message is null) return null;
        var clean = Text(TelemetryPrivacy.ScrubDiagnostic(message), MaxText);
        return clean.Length > 0 ? clean : null;
    }

    private static List<string>? Reasons(IReadOnlyList<string>? list, bool unknown = false)
    {
        if (list is null) return null;
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var item in list)
        {
            var name = Text(item, MaxText);
            var count = 1;
            var suffix = name.LastIndexOf('（');
            if (suffix >= 0 && name.EndsWith(" 次）", StringComparison.Ordinal))
            {
                if (!int.TryParse(name.AsSpan(suffix + 1, name.Length - suffix - 4), out count) || count < 1) continue;
                name = name[..suffix];
            }
            if (unknown ? !TelemetryPrivacy.IsUnknownCause(name) : !PauseReasonNames.Contains(name)) continue;
            if (result.Count < MaxMessages || result.ContainsKey(name))
                result[name] = (int)Math.Min(100_000_000, (long)result.GetValueOrDefault(name) + count);
        }
        return [.. result.Select(r => r.Value == 1 ? r.Key : $"{r.Key}（{r.Value} 次）")];
    }

    private static readonly HashSet<string> PauseReasonNames = [.. Enum.GetNames<RemoteDesktopReason>().Where(n => n != "None")];
    private static string? Candidate(string? kind) => kind is "host" or "srflx" or "prflx" or "relay" ? kind : null;
    private static int Duration(int milliseconds) => Math.Clamp(milliseconds, 0, 86_400_000);
    private static int? DurationOrNull(int? milliseconds) => milliseconds is >= 0 ? Duration(milliseconds.Value) : null;
    private static int? NonnegativeOrNull(int? count) => count is >= 0 ? count : null;

    // ---- 各个部分 ----

    private static TelemetryOs Os(TelemetryOs? o) => o is null
        ? new TelemetryOs("", "", 0, 0, "", false)
        : new TelemetryOs(Text(o.ProductName, MaxName), Text(o.DisplayVersion, MaxVersion), Count(o.Build), Count(o.Revision), Text(o.Edition, MaxName), o.Is64Bit);

    private static TelemetryCpu Cpu(TelemetryCpu? c) => c is null
        ? new TelemetryCpu("", 0, 0, 0)
        : new TelemetryCpu(Text(c.Name, MaxName), Range(c.Cores, 4096), Range(c.Threads, 4096), Range(c.BaseMhz, 100_000));

    private static TelemetryGpu Gpu(TelemetryGpu g) => new(
        Text(g.Name, MaxName), Count(g.VendorId), Count(g.DeviceId), Text(g.DriverVersion, MaxName), Bytes(g.DedicatedMemoryBytes), g.Software,
        Texts(g.Outputs, MaxItems, MaxName));

    private static TelemetryDisplay Display(TelemetryDisplay d) => new(
        Text(d.DeviceName, MaxName), Range(d.Width, MaxPixels), Range(d.Height, MaxPixels), Range(d.RefreshHz, MaxFps), Range(d.DpiScalePercent, 1000), d.Primary,
        TextOrNull(d.Adapter, MaxName));

    private static TelemetryEncoder Encoder(TelemetryEncoder e) => new(
        Text(e.Name, MaxName), e.Hardware, Count(e.VendorId), e.Activated, e.Async,
        Texts(e.RateControlModes, MaxItems, MaxName),
        e.QualityMode, e.PerFrameQp, e.LowLatency, e.Accepts1080p, e.Accepts4k,
        e.Test is { } t ? EncodeTest(t) : null,
        TextOrNull(e.Error, MaxText));

    private static TelemetryEncodeTest EncodeTest(TelemetryEncodeTest t) => new(
        Range(t.Width, MaxPixels), Range(t.Height, MaxPixels), Range(t.Frames, 100_000), Range(t.FramesOut, 100_000),
        Number(t.FirstFrameMs), Number(t.AvgMs), Number(t.P90Ms), Count(t.Bytes), TextOrNull(t.Error, MaxText));

    private static TelemetryCapture Capture(TelemetryCapture? c) => c is null
        ? new TelemetryCapture([], null, null, null)
        : new TelemetryCapture(Items(c.Duplication, Duplication), NumberOrNull(c.GdiNativeMs), NumberOrNull(c.GdiScaledMs), TextOrNull(c.Error, MaxText));

    private static TelemetryDuplication Duplication(TelemetryDuplication d) => new(
        Text(d.Output, MaxName), TextOrNull(d.Adapter, MaxName), d.Ok, NumberOrNull(d.FirstFrameMs), TextOrNull(d.Error, MaxText),
        NumberOrNull(d.FrameMs), NumberOrNull(d.FrameP90Ms), TextOrNull(d.FrameSize, MaxVersion));

    private static TelemetrySettingsUse Setting(TelemetrySettingsUse s) => new(
        Enum.IsDefined(s.Mode) ? s.Mode : RemoteVideoMode.Auto,
        Range(s.MaxWidth, MaxPixels), Range(s.MaxHeight, MaxPixels), Range(s.Fps, MaxFps), Range(s.MaxKbps, 1_000_000), Count(s.Seconds));

    private static TelemetrySizeUse Size(TelemetrySizeUse s) => new(Range(s.Width, MaxPixels), Range(s.Height, MaxPixels), Count(s.Seconds));

    private static readonly TelemetryStat EmptyStat = new(0, 0, 0, 0, 0, 0, 0);

    internal static TelemetryStat Stat(TelemetryStat? s) => s is null || s.Samples <= 0
        ? EmptyStat
        : new TelemetryStat(s.Samples, Number(s.Mean), Number(s.Min), Number(s.P10), Number(s.P50), Number(s.P90), Number(s.Max));

    private static TelemetryStat? StatOrNull(TelemetryStat? s) => s is null ? null : Stat(s);

    // ---- 基本类型 ----

    /// <summary>列表：缺了当空的，去掉 null 项，最多 MaxItems 项，每项再清理。</summary>
    private static List<TOut> Items<TIn, TOut>(IReadOnlyList<TIn>? items, Func<TIn, TOut> clean) where TIn : class
        => [.. (items ?? []).Where(x => x is not null).Take(MaxItems).Select(clean)];

    /// <summary>字符串列表：每条清理、去掉清理完是空的，最多 maxItems 条。</summary>
    public static List<string> Texts(IReadOnlyList<string>? items, int maxItems, int maxLength)
        => [.. (items ?? []).Select(x => Text(x, maxLength)).Where(x => x.Length > 0).Take(maxItems)];

    public static string? TextOrNull(string? s, int max) => s is null ? null : Text(s, max);

    /// <summary>控制字符换成空格、去掉落单的半个代理项、截到 max 个字符（不把一对代理项截开）、去掉首尾空白。</summary>
    public static string Text(string? s, int max)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var sb = new StringBuilder(Math.Min(s.Length, max));
        for (var i = 0; i < s.Length && sb.Length < max; i++)
        {
            var c = s[i];
            if (char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
            {
                if (sb.Length + 2 > max) break;
                sb.Append(c).Append(s[++i]);
            }
            else if (char.IsSurrogate(c)) continue;
            else sb.Append(char.IsControl(c) ? ' ' : c);
        }
        return sb.ToString().Trim();
    }

    /// <summary>计数、秒数、毫秒数、编号：不小于 0。</summary>
    public static int Count(int v) => Math.Max(0, v);

    public static int Range(int v, int max) => Math.Clamp(v, 0, max);

    public static long Bytes(long v) => Math.Clamp(v, 0, MaxBytes);

    /// <summary>小数：不是有限值的当 0，夹到 0..max，留 3 位。</summary>
    public static double Number(double v, double max = MaxValue) => double.IsFinite(v) ? Math.Round(Math.Clamp(v, 0, max), 3) : 0;

    public static double? NumberOrNull(double? v) => v is { } x ? Number(x) : null;
}
