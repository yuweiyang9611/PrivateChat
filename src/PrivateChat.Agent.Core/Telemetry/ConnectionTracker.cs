using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent.Telemetry;

/// <summary>
/// 一条到服务器的长连接（/hubs/agent）的经过，记进 <see cref="ConnectionJournal"/>：
/// 每次连（第一次 Start、SignalR 自动重连的每一次）成没成、用了多久，连着的什么时候断的、连了多久、为什么断。
/// 每个 HubConnection 一个。SignalR 的回调在不同线程上来，都在一把锁里；记不上只写日志，绝不往连接那边抛。
///
/// 自动重连的每一次失败只能从重连策略里看到：SignalR 每次问"下次隔多久"（<see cref="RetryDecided"/>）时带着上一次失败的原因。
/// 自己停的（取消、令牌被吊销、要换版本）先调 <see cref="StoppingLocally"/>：之后 SignalR 再报的断开、重连都不算。
/// </summary>
internal sealed class ConnectionTracker(ConnectionJournal journal, string transport, Func<long>? monotonicMilliseconds = null,
    Func<DateTimeOffset>? now = null)
{
    private readonly Lock _gate = new();
    private long? _connectedAt;
    private long _attemptStartedAt;
    private int _attempt;
    private bool _stopping;

    private long Now => monotonicMilliseconds?.Invoke() ?? Environment.TickCount64;
    private DateTimeOffset Clock => now?.Invoke() ?? DateTimeOffset.UtcNow;

    /// <summary>第一次 Start 开始了。</summary>
    public void Starting() => Locked(() => _attemptStartedAt = Now);

    /// <summary>第一次 Start 成功。</summary>
    public void Started() => Locked(() =>
    {
        if (_stopping) return;
        var at = Now;
        Record("connect", "ok", durationMs: Since(_attemptStartedAt, at), attempt: 0);
        _connectedAt = at;
    });

    /// <summary>第一次 Start 失败。<paramref name="cancelledByUs"/>：是我们自己取消的。</summary>
    public void StartFailed(Exception ex, bool cancelledByUs) => Locked(() =>
    {
        if (_stopping) return;
        Record("connect", "failed", ConnectionClassifier.Classify(ex, cancelledByUs), Since(_attemptStartedAt, Now), attempt: 0);
    });

    /// <summary>
    /// 重连策略被问"下次隔多久"：<paramref name="previousRetryCount"/> 大于 0 时，第 previousRetryCount 次重连刚失败了（原因是 <paramref name="reason"/>）。
    /// <paramref name="delay"/> 是策略的回答，null 就是不再重连了。
    /// </summary>
    public void RetryDecided(int previousRetryCount, Exception? reason, TimeSpan? delay) => Locked(() =>
    {
        if (_stopping) return;
        var at = Now;
        if (previousRetryCount > 0)
        {
            var failure = reason is null ? new ConnectionFailure(null, "other", null) : ConnectionClassifier.Classify(reason);
            Record("connect", "failed", failure, Since(_attemptStartedAt, at), previousRetryCount);
        }
        if (delay is { } wait)
        {
            _attempt = previousRetryCount + 1;
            _attemptStartedAt = at + (long)wait.TotalMilliseconds;
        }
        else _attempt = 0;
    });

    /// <summary>连着的断了，SignalR 开始自动重连（Reconnecting）。</summary>
    public void Lost(Exception? ex) => Disconnected(ex);

    /// <summary>自动重连上了（Reconnected）。</summary>
    public void Reconnected() => Locked(() =>
    {
        if (_stopping) return;
        var at = Now;
        Record("connect", "ok", durationMs: Since(_attemptStartedAt, at), attempt: Math.Max(_attempt, 1));
        _connectedAt = at;
        _attempt = 0;
    });

    /// <summary>连接彻底关了（Closed）：连着的时候直接关的才记（重连放弃时断开已经记过了）。</summary>
    public void Closed(Exception? ex) => Disconnected(ex);

    /// <summary>我们自己要停这条连接了：连着的话记一条 local，之后 SignalR 报的都不算。</summary>
    public void StoppingLocally() => Locked(() =>
    {
        if (_stopping) return;
        _stopping = true;
        if (_connectedAt is { } since)
        {
            _connectedAt = null;
            Record("disconnect", "local", durationMs: Since(since, Now));
        }
    });

    private void Disconnected(Exception? ex) => Locked(() =>
    {
        if (_stopping || _connectedAt is not { } since) return;
        _connectedAt = null;
        var duration = Since(since, Now);
        // 服务器发了关闭消息（带错误时 SignalR 抛 HubException）也算服务器关的；别的异常是网络出错、超时
        if (ex is null) Record("disconnect", "serverClosed", durationMs: duration);
        else if (ex.GetType().Name == "HubException") Record("disconnect", "serverClosed", new ConnectionFailure(null, "other", "HubException"), duration);
        else Record("disconnect", "error", ConnectionClassifier.Classify(ex) with { Stage = null }, duration);
    });

    private void Locked(Action action)
    {
        try
        {
            lock (_gate) action();
        }
        catch (Exception ex)
        {
            AgentLog.Warn($"连接记录没记上：{ex.GetType().Name} {ex.Message}");
        }
    }

    private static int Since(long start, long end) => (int)Math.Clamp(end - start, 0, int.MaxValue);

    private void Record(string kind, string outcome, ConnectionFailure? failure = null, int? durationMs = null, int? attempt = null)
        => journal.Record(new AgentConnectionEvent(kind, Clock, outcome, failure?.Stage, failure?.Error, failure?.Code,
            durationMs, Transport: transport, Attempt: attempt));
}
