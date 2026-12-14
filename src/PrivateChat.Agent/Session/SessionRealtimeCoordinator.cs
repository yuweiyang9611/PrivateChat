using System.Diagnostics;
using PrivateChat.Agent.Realtime;
using PrivateChat.Agent.Video;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent.Session;

internal sealed class SessionRealtimeCoordinator(ServerApi api, Func<Guid> sessionId, Stopwatch clock,
    NetworkEstimator relay, SessionTelemetry? telemetry, CancellationToken stopped, Func<bool> peerConnected,
    Action<RemoteTransportState, int, string> sendTransport)
{
    /// <summary>
    /// 接通之后控制端这么久还没说收到画面：它那边没接上，回中继。
    /// 控制端自己只要画面包还在来就最多等 25 秒（弱网上第一个关键帧要补好几轮才齐，见网页 FirstFrameWatch），
    /// 再加上它拉流、交回 answer 的那几秒：这边要等得比它久，不然它就要出画面时被这边先掐掉（2026-12-05 实测首帧要 12 秒，原来只等 12 秒）。
    /// 控制端真接不上时它会先说（改回中继），这里只是它那边没了音讯时的兜底。
    /// </summary>
    private const int LineConfirmMs = 35_000;
    /// <summary>控制端这么久没有汇报接收情况：它那边多半收不到了，回中继。</summary>
    private const int LineSilenceMs = 10_000;
    /// <summary>快速线路的连接断开这么久没恢复：回中继。</summary>
    private const int LineDisconnectMs = 5_000;
    /// <summary>
    /// 快速线路上每条轨道至少隔这么久发一个包：Cloudflare 会回收 30 秒没有数据的轨道，
    /// 而屏幕不动时本来一帧都不发、没声音时也不发声音包。
    /// </summary>
    internal const int LineKeepAliveMs = 2_000;

    /// <summary>服务器能用快速线路、这台电脑也没关掉它：在 VideoConfig 里告诉控制端，由它决定用不用。</summary>
    private volatile bool _realtimeOffered;
    /** 已经问过服务器这次能不能走快速线路（不管问没问到）。 */
    private volatile bool _realtimeProbed;
    /** 等上面那个结果最晚等到什么时候（会话时钟的毫秒数）：到点了就先按"没有快速线路"发配置。 */
    private long _probeDeadline = long.MaxValue;
    private const int ProbeWaitMs = 2000;
    /// <summary>已经接通的快速线路；null 表示画面和声音只走中继。</summary>
    private volatile Line? _line;
    private readonly Lock _lineGate = new();
    private PublisherOpening? _openingLine;
    /// <summary>控制端不等 VideoConfig 就发来了快速线路请求，但这边 ProbeRealtimeAsync 还没回来：等探测结果出来立刻接手。</summary>
    private bool _realtimePending;
    private readonly PublisherIceRetry _iceRetry = new();
    /// <summary>探测确认服务器开了快速线路后在后台预取的 ICE 配置（有效 5 分钟，避免收到切线请求后再走一次往返）。</summary>
    private const long RealtimeIceCacheMs = 5 * 60_000;
    private (long At, Task<RemoteRealtimeInfo?> Task)? _realtimeIcePrefetch;
    private volatile bool _prefetchAfterFrame;
    // 服务端每个远程会话只保留一份发布登记。换 peer 时让已提交的请求结束后再提交新的。
    private readonly SemaphoreSlim _publishGate = new(1, 1);
    /// <summary>第几次接通（发给控制端，它据此知道要重新拉流）。</summary>
    private int _lineGeneration;
    private long _lastLineKeyAt = -10_000;
    private string _lastLinePath = "";

    internal sealed class Line(RealtimePublisher publisher, RealtimeRateController rate, long readyAt)
    {
        public RealtimePublisher Publisher { get; } = publisher;
        public RealtimeRateController Rate { get; } = rate;
        public long ReadyAt { get; } = readyAt;
        /// <summary>
        /// 控制端说它已经在这条线路上收到画面了。在这之前画面两条线路都发、声音只走中继（控制端从中继切过去的那一两秒不黑屏、不重音）；
        /// 之后画面和声音只走这条线路。
        /// </summary>
        public volatile bool Confirmed;
    }

    public Line? Current => _line;
    public bool Offered => _realtimeOffered;
    public bool WaitingForProbe => !_realtimeProbed && clock.ElapsedMilliseconds < Interlocked.Read(ref _probeDeadline);
    public event Action? ConfigChanged;
    public event Action? KeyFrameRequested;

    public void SetTransport(RemoteTransport transport)
    {
        if (transport == RemoteTransport.Realtime) StartRealtime();
        else
        {
            if (_line is not null) AgentLog.Info("控制端要求改回中继");
            StopRealtime(RemoteTransportState.Relay);
        }
    }

    public void ReceiverReport(ControlFrame.ReceiverReport r)
    {
        if (_line is { } reported)
        {
            // 先记下这次汇报，再算"接上了"：CheckRealtime 在另一个线程上看"接上之后多久没汇报"，
            // 顺序反过来的话，刚接上的那一瞬间会被它当成很久没汇报
            var slowed = reported.Rate.OnReceiverReport(r.LossPermille, r.ReceivedKbps, r.JitterBufferMs, r.RttMs, clock.ElapsedMilliseconds);
            if (!reported.Confirmed && r.Fps > 0)
            {
                reported.Confirmed = true;
                AgentLog.Info("控制端已经在快速线路上收到画面，画面和声音不再经中继");
            }
            // 遥测只记确认之后的汇报：之前它还没在这条线路上收到画面，帧率是 0，记进去像是卡住了
            if (reported.Confirmed) telemetry?.OnReceiverReport(r.LossPermille, r.ReceivedKbps, r.JitterBufferMs, r.Fps);
            if (slowed is not null) AgentLog.Info($"快速线路降码率：{slowed}");
            if (VerboseLine) AgentLog.Info($"快速线路汇报：丢包 {r.LossPermille / 10.0:0.#}%，收 {r.ReceivedKbps} kbps，缓冲 {r.JitterBufferMs} ms，{r.Fps} fps，往返 {r.RttMs} ms；发 {reported.Rate.SentKbps} kbps，目标 {reported.Rate.TargetKbps} kbps，重发 {reported.Publisher.Resent} 包");
        }
    }

    /// <summary>问一次服务器这次远程能不能走快速线路；能的话补发一次 VideoConfig 告诉控制端。</summary>
    public async Task ProbeRealtimeAsync(AgentSessionRequest request, CancellationToken ct)
    {
        Interlocked.Exchange(ref _probeDeadline, clock.ElapsedMilliseconds + ProbeWaitMs);
        if (Environment.GetEnvironmentVariable(SessionRunner.RealtimeSwitchVariable)?.Trim().ToLowerInvariant() is "off" or "0" or "false")
        {
            AgentLog.Info($"快速线路已用环境变量 {SessionRunner.RealtimeSwitchVariable} 关闭，画面只走中继");
            lock (_lineGate)
            {
                _realtimeProbed = true;
                if (_realtimePending && peerConnected() && !stopped.IsCancellationRequested)
                    sendTransport(RemoteTransportState.RealtimeFailed, _lineGeneration, "服务器没有开快速线路");
                _realtimePending = false;
            }
            return;
        }
        PublisherOpening? pendingAttempt = null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            // 只问有没有（采集线程在等这个结果）；确认开了之后立刻在后台复用同一连接预取 ICE 凭据
            var asked = clock.ElapsedMilliseconds;
            var offered = request.FastLineAvailable ?? (await api.GetRealtimeAsync(sessionId(), timeout.Token, withIce: false) is { Available: true });
            var source = request.FastLineAvailable.HasValue ? "会话请求已告知" : $"问了 {clock.ElapsedMilliseconds - asked} ms";
            AgentLog.Info($"服务器{(offered ? "开了" : "没开")}快速线路（{source}）");
            if (!offered) return;
            _realtimeOffered = true;
            // 采集线程等到了这个结果的话，第一份配置里就带着；没等到（超过 2 秒）才需要补发
            ConfigChanged?.Invoke();
            lock (_lineGate)
            {
                _realtimeProbed = true;
                _prefetchAfterFrame = request.StartLine == "relay" && !_realtimePending;
                if (!_prefetchAfterFrame) _realtimeIcePrefetch = (clock.ElapsedMilliseconds, PrefetchRealtimeIceAsync(ct));
                if (_realtimePending && peerConnected() && !stopped.IsCancellationRequested && _line is null && _openingLine is null)
                    _openingLine = pendingAttempt = new PublisherOpening(telemetry?.BeginPublisherAttempt());
                _realtimePending = false;
            }
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested) AgentLog.Warn($"问不到服务器有没有快速线路，这次只走中继：{ex.Message}");
        }
        finally
        {
            lock (_lineGate)
            {
                _realtimeProbed = true;
                if (!_realtimeOffered && _realtimePending && peerConnected() && !stopped.IsCancellationRequested)
                    sendTransport(RemoteTransportState.RealtimeFailed, _lineGeneration, "服务器没有开快速线路");
                _realtimePending = false;
            }
        }
        if (pendingAttempt is not null)
        {
            AgentLog.Info("控制端要走快速线路，开始接通");
            _ = Task.Run(() => OpenRealtimeAsync(pendingAttempt));
        }
    }

    // 标准线路先送出画面，再准备手动切线所需的 ICE 信息。
    public void FrameSent()
    {
        if (!_prefetchAfterFrame) return;
        lock (_lineGate)
        {
            if (!_prefetchAfterFrame || stopped.IsCancellationRequested) return;
            _prefetchAfterFrame = false;
            _realtimeIcePrefetch = (clock.ElapsedMilliseconds, Task.Run(() => PrefetchRealtimeIceAsync(stopped)));
        }
    }

    private async Task<RemoteRealtimeInfo?> PrefetchRealtimeIceAsync(CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            return await api.GetRealtimeAsync(sessionId(), timeout.Token, withIce: true);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private async Task<RemoteRealtimeInfo?> GetRealtimeInfoAsync(CancellationToken ct)
    {
        (long At, Task<RemoteRealtimeInfo?> Task)? prefetched;
        lock (_lineGate) prefetched = _realtimeIcePrefetch;
        if (prefetched is { } cached && clock.ElapsedMilliseconds - cached.At < RealtimeIceCacheMs)
        {
            var info = await cached.Task.WaitAsync(ct);
            if (info is { Available: true }) return info;
        }
        var fresh = await api.GetRealtimeAsync(sessionId(), ct);
        if (fresh is { Available: true })
        {
            lock (_lineGate) _realtimeIcePrefetch = (clock.ElapsedMilliseconds, Task.FromResult<RemoteRealtimeInfo?>(fresh));
        }
        return fresh;
    }

    private void StartRealtime()
    {
        PublisherOpening attempt;
        lock (_lineGate)
        {
            if (!peerConnected() || stopped.IsCancellationRequested) return;
            if (_line is not null)
            {
                // 已经接通了（控制端可能没收到上一条通知）：再说一遍
                sendTransport(RemoteTransportState.Realtime, _lineGeneration, "");
                return;
            }
            if (_openingLine is not null) return;
            if (!_realtimeProbed)
            {
                _realtimePending = true;
                return;
            }
            if (!_realtimeOffered)
            {
                sendTransport(RemoteTransportState.RealtimeFailed, _lineGeneration, "服务器没有开快速线路");
                telemetry?.OnLineFailed("服务器没有开快速线路");
                return;
            }
            _realtimePending = false;
            _prefetchAfterFrame = false;
            _openingLine = attempt = new PublisherOpening(telemetry?.BeginPublisherAttempt());
        }
        AgentLog.Info("控制端要走快速线路，开始接通");
        _ = Task.Run(() => OpenRealtimeAsync(attempt));
    }

    private async Task OpenRealtimeAsync(PublisherOpening attempt)
    {
        RealtimePublisher? publisher = null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopped);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(attempt.Token, deadline.Token);
        IReadOnlyList<RemoteIceServer> servers = [];
        var stage = "ICE 配置";
        const string connecting = "ICE/DTLS 接通";
        try
        {
            timeout.Token.ThrowIfCancellationRequested();
            attempt.Telemetry?.Enter(SessionTelemetry.PublisherStage.IceConfig);
            var info = await GetRealtimeInfoAsync(timeout.Token);
            if (info is not { Available: true }) throw new PublisherStartupException("服务器没有开快速线路");
            servers = info.IceServers;
            bool relayOnly;
            lock (_lineGate)
            {
                if (_openingLine != attempt) return;
                relayOnly = _iceRetry.TakeRelayOnly(servers, info.PreferRelay);
                attempt.Telemetry?.Enter(SessionTelemetry.PublisherStage.Gather, relayOnly);
            }
            stage = "收集本地候选";
            if (VerboseLine) LibraryLog.EnableIfAsked();
            publisher = new RealtimePublisher(servers, relayOnly, error =>
            {
                var problem = $"快速线路保活发送失败：{error}";
                AgentLog.Warn(problem);
                telemetry?.OnLineProblem(problem);
            });
            if (attempt.Telemetry is not null) attempt.CandidateTypes = publisher.GetNominatedCandidateTypes;
            if (TestDropRate() is > 0 and var drop) publisher.DropForTest = _ => Random.Shared.NextDouble() < drop;
            if (TestLoseEveryMs() is > 0 and var every)
            {
                // 只在采集线程上调（发画面的那把锁里），不用再加锁
                var next = clock.ElapsedMilliseconds + every;
                publisher.LoseForTest = sequence =>
                {
                    var now = clock.ElapsedMilliseconds;
                    if (now < next) return false;
                    next = now + every;
                    AgentLog.Info($"快速线路：测试，故意丢掉一个画面包（序号 {sequence}），不补发");
                    return true;
                };
            }
            if (VerboseLine)
            {
                publisher.Trace = message => AgentLog.Info($"快速线路：{message}");
                publisher.TraceFrames = Environment.GetEnvironmentVariable("PRIVATECHAT_AGENT_REALTIME_FRAMES") == "1";
            }
            var offer = await publisher.CreateOfferAsync(timeout.Token);
            stage = "SFU 发布";
            attempt.Telemetry?.Enter(SessionTelemetry.PublisherStage.Publish);
            await _publishGate.WaitAsync(timeout.Token);
            RemoteRealtimePublishResponse answer;
            try
            {
                Task<RemoteRealtimePublishResponse> publish;
                lock (_lineGate)
                {
                    if (_openingLine != attempt) return;
                    timeout.Token.ThrowIfCancellationRequested();
                    // 请求已经交给服务器以后，即便换了 peer 也等这次登记返回；本次总时限和会话关闭仍会终止等待。
                    publish = api.PublishRealtimeAsync(sessionId(), new RemoteRealtimePublishRequest(offer, publisher.Tracks), deadline.Token);
                }
                answer = await publish;
            }
            finally { _publishGate.Release(); }
            timeout.Token.ThrowIfCancellationRequested();
            stage = "应用 SFU 应答";
            attempt.Telemetry?.Enter(SessionTelemetry.PublisherStage.Handshake);
            publisher.SetAnswer(answer.Answer);
            stage = connecting;
            await publisher.WaitConnectedAsync(PublisherIceRetry.ConnectTimeout(relayOnly, servers), timeout.Token);

            // 码率从中继那边估到的起步（至少是起步码率），之后按这条线路自己的情况调
            var rate = new RealtimeRateController(VideoBitrateDefaults.MinKbps, relay.MaxKbps, Math.Max(VideoBitrateDefaults.StartKbps, relay.TargetKbps));
            var line = new Line(publisher, rate, clock.ElapsedMilliseconds);
            lock (_lineGate)
            {
                if (_openingLine != attempt || !peerConnected() || stopped.IsCancellationRequested) return;
                publisher.KeyFrameRequested += OnLineKeyRequest;
                publisher.ReceptionReported += r =>
                {
                    if (r.Video) line.Rate.OnUpstreamLoss(r.FractionLost, clock.ElapsedMilliseconds);
                };
                publisher.StateChanged += state => OnLineState(line, state);
                attempt.Finish(SessionTelemetry.PublisherOutcome.Connected);
                _openingLine = null;
                _iceRetry.Connected(relayOnly); // 记住是不是只走 TURN 才接通：断了重连按它先试
                _lineGeneration = (_lineGeneration + 1) & 0xFF;
                _line = line;
                sendTransport(RemoteTransportState.Realtime, _lineGeneration, "");
            }
            publisher = null; // 归 _line 管了
            AgentLog.Info("快速线路已接通（经 Cloudflare Realtime），等控制端接上");
            telemetry?.OnLineConnected();
            // 登记事件之前连接可能已经断了
            if (line.Publisher.State is RealtimeLinkState.Failed or RealtimeLinkState.Closed) FailRealtime(line, "连接断开");
        }
        catch (Exception ex)
        {
            string reason;
            lock (_lineGate)
            {
                if (_openingLine != attempt || stopped.IsCancellationRequested) return;
                _openingLine = null;
                _realtimeIcePrefetch = null;
                var timedOut = ex is TimeoutException || ex is OperationCanceledException && deadline.IsCancellationRequested;
                if (stage == connecting && timedOut && publisher?.IceChecksPending == true) _iceRetry.IceTimedOut(servers);
                var detail = ex switch
                {
                    PublisherStartupException => ex.Message,
                    TimeoutException when stage == connecting => ex.Message, // WaitConnectedAsync 自己生成的状态枚举
                    _ when timedOut => "超时",
                    ServerException se => $"HTTP {(int)se.Status}",
                    _ => ex.GetType().Name,
                };
                reason = $"{stage}：{detail}";
                if (publisher is not null) reason += $"；{publisher.CandidateSummary}";
                attempt.Finish(SessionTelemetry.PublisherOutcome.Failed, reason);
                sendTransport(RemoteTransportState.RealtimeFailed, _lineGeneration, reason);
            }
            AgentLog.Warn($"快速线路没接通，画面继续走中继：{reason}");
            telemetry?.OnLineFailed($"没接通：{reason}");
        }
        finally
        {
            lock (_lineGate)
            {
                if (_openingLine == attempt)
                {
                    attempt.Finish(SessionTelemetry.PublisherOutcome.Cancelled);
                    _openingLine = null;
                }
            }
            attempt.Release();
            publisher?.Dispose();
        }
    }

    /// <summary>排查用：PRIVATECHAT_AGENT_REALTIME=verbose 时把控制端每秒的汇报都记进日志。</summary>
    internal static readonly bool VerboseLine = Environment.GetEnvironmentVariable(SessionRunner.RealtimeSwitchVariable)?.Trim().ToLowerInvariant() == "verbose";

    private static double TestDropRate()
        => Environment.GetEnvironmentVariable("PRIVATECHAT_AGENT_TEST") == "1"
            && double.TryParse(Environment.GetEnvironmentVariable(SessionRunner.TestRtpDropVariable), System.Globalization.CultureInfo.InvariantCulture, out var rate) ? rate : 0;

    private static long TestLoseEveryMs()
        => Environment.GetEnvironmentVariable("PRIVATECHAT_AGENT_TEST") == "1"
            && double.TryParse(Environment.GetEnvironmentVariable(SessionRunner.TestRtpLoseVariable), System.Globalization.CultureInfo.InvariantCulture, out var seconds) && seconds > 0
            ? (long)(seconds * 1000) : 0;

    /// <summary>
    /// 不走快速线路了，画面和声音回到中继（采集线程发现线路变了会从关键帧开始）。
    /// only 不为空时只在当前线路就是它时才停；state 不为空时告诉控制端。
    /// 返回这次是不是真摘下了一条线路（在 _lineGate 里定的：几个地方同时来停同一条线路，只有一个拿到 true）。
    /// </summary>
    public bool StopRealtime(RemoteTransportState? state, string reason = "", Line? only = null)
    {
        Line? line;
        PublisherOpening? opening;
        lock (_lineGate)
        {
            if (only is not null && !ReferenceEquals(_line, only)) return false;
            opening = PublisherOpening.DetachForCancellation(ref _openingLine);
            _realtimePending = false;
            _iceRetry.Reset();
            line = _line;
            _line = null;
            if (state is { } s) sendTransport(s, _lineGeneration, reason);
        }
        try { opening?.CancelDetached(); }
        catch (AggregateException ex) { AgentLog.Error("取消快速线路时回调出错", ex); }
        // 关连接要一点时间，而且可能就是在它自己的回调里走到这儿的：换个线程关
        if (line is not null) _ = Task.Run(line.Publisher.Dispose);
        return line is not null;
    }

    private void FailRealtime(Line line, string reason)
    {
        // 同一次断开可能几处同时发现（连接状态回调、断开 5 秒的计时、统计线程的检查、刚接通时的那次检查）：
        // 只有真把这条线路摘下来的那一处记日志、算一次失败
        if (!StopRealtime(RemoteTransportState.RealtimeFailed, reason, line)) return;
        AgentLog.Warn($"快速线路不能用了，画面改回中继：{reason}");
        telemetry?.OnLineFailed(reason);
    }

    private void OnLineState(Line line, RealtimeLinkState state)
    {
        switch (state)
        {
            case RealtimeLinkState.Failed or RealtimeLinkState.Closed:
                FailRealtime(line, "连接断开");
                break;
            case RealtimeLinkState.Disconnected:
                // 网络抖一下可能自己恢复：等几秒还没好再回中继
                _ = Task.Delay(LineDisconnectMs, stopped).ContinueWith(_ =>
                {
                    if (line.Publisher.State != RealtimeLinkState.Connected) FailRealtime(line, "连接断开超过 5 秒");
                }, TaskContinuationOptions.OnlyOnRanToCompletion);
                break;
        }
    }

    private void OnLineKeyRequest()
    {
        // 对面会连着要好几次：半秒内只出一个关键帧
        var now = clock.ElapsedMilliseconds;
        if (now - Interlocked.Read(ref _lastLineKeyAt) < 500) return;
        Interlocked.Exchange(ref _lastLineKeyAt, now);
        KeyFrameRequested?.Invoke();
        telemetry?.OnKeyFrameRequested();
    }

    /// <summary>每半秒看一次快速线路还好不好：控制端一直没接上、或者很久没回报了，就回中继。</summary>
    public void CheckRealtime()
    {
        if (_line is not { } line) return;
        var now = clock.ElapsedMilliseconds;
        line.Rate.SetUpstreamRtt(line.Publisher.RoundTripMs);
        if (VerboseLine && line.Publisher.Path is var path && path != _lastLinePath)
        {
            _lastLinePath = path;
            AgentLog.Info($"快速线路：走的地址 {path}");
        }
        if (!line.Confirmed && now - line.ReadyAt > LineConfirmMs) FailRealtime(line, "控制端没有接上快速线路");
        else if (line.Confirmed && now - Math.Max(line.Rate.LastReportAt, line.ReadyAt) > LineSilenceMs) FailRealtime(line, "控制端很久没有回报接收情况");
    }
}
