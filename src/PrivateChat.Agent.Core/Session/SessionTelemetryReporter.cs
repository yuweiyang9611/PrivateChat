using PrivateChat.Agent.Telemetry;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent.Session;

internal sealed class SessionTelemetryReporter(Func<Guid, AgentSessionTelemetry, CancellationToken, Task<bool>> put, Guid sessionId, SessionTelemetry telemetry,
    Func<SessionTelemetry, bool, AgentSessionTelemetry> buildReport, Action<Guid, AgentSessionTelemetry> saveFinal, CancellationToken stopped)
{
    /// <summary>遥测：中途每隔这么久报一次到现在为止的汇总（服务器按会话覆盖）。</summary>
    private const int TelemetryCheckpointMs = 60_000;
    /// <summary>遥测：中途那几份每份最多等这么久。</summary>
    private const int TelemetryCheckpointTimeoutMs = 15_000;
    /// <summary>本地快照和写盘与其他清理并行，磁盘异常也不能无限期拖住退出。</summary>
    private const int TelemetryFinalBudgetMs = 3000;
    /// <summary>服务器不收（老版本服务器、这次会话已经不收了）：这次远程里不再报。</summary>
    private volatile bool _telemetryStopped;
    /// <summary>上次报出去的那份是汇总的第几笔（<see cref="SessionTelemetry.Revision"/>）：没变就不报。</summary>
    private int _telemetrySent = -1;
    private int _telemetryFailureLogged;
    private readonly Lock _finalGate = new();
    private Task? _finalReport;

    public void Start() => _ = Task.Run(TelemetryLoopAsync);

    public Task ReportFinalAsync()
    {
        lock (_finalGate) return _finalReport ??= ReportOnceAsync();
    }

    /// <summary>每 60 秒把到现在为止的汇总报一次（会话收尾时随会话取消，最后那份由 <see cref="ReportFinalAsync"/> 报）。</summary>
    private async Task TelemetryLoopAsync()
    {
        var ct = stopped;
        try
        {
            while (!_telemetryStopped && !ct.IsCancellationRequested)
            {
                await Task.Delay(TelemetryCheckpointMs, ct);
                await ReportCheckpointAsync(ct);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            TelemetryFailed(ex);
        }
    }

    /// <summary>中途的一份：上次报过之后什么都没变（控制端一直没连着）就不报；失败了等下一分钟。</summary>
    internal async Task ReportCheckpointAsync(CancellationToken ct)
    {
        if (_telemetryStopped || ct.IsCancellationRequested || SessionTelemetry.Disabled) return;
        var revision = telemetry.Revision;
        if (revision == _telemetrySent) return;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TelemetryCheckpointTimeoutMs);
            _telemetryStopped = !await put(sessionId, buildReport(telemetry, false), timeout.Token);
            _telemetrySent = revision;
        }
        catch (ServerException ex) when (SessionFinalJournal.Permanent(ex.Status))
        {
            _telemetryStopped = true;
        }
        catch (Exception ex)
        {
            // 会话在收尾（取消了）不算失败
            if (!ct.IsCancellationRequested) TelemetryFailed(ex);
        }
    }

    // 中途请求已随会话取消，服务器也不会用秒数不更多的中途报告覆盖 final。
    // 不能让等待 HTTP 取消吃完写盘的时间，尤其是马上要退出的工作进程。
    private async Task ReportOnceAsync()
    {
        try
        {
            await Task.Run(() =>
            {
                if (_telemetryStopped || SessionTelemetry.Disabled) return;
                var report = buildReport(telemetry, true);
                try
                {
                    if (!_telemetryStopped) saveFinal(sessionId, report);
                }
                catch (Exception ex)
                {
                    TelemetryFailed(ex);
                    _ = TryWithoutStorageAsync(report);
                }
            }).WaitAsync(TimeSpan.FromMilliseconds(TelemetryFinalBudgetMs));
        }
        catch (Exception ex)
        {
            TelemetryFailed(ex);
        }
    }

    // 磁盘满等情况仍趁会话的 HTTP 客户端没释放试一次，不拖延退出。
    private async Task TryWithoutStorageAsync(AgentSessionTelemetry report)
    {
        if (SessionTelemetry.Disabled || _telemetryStopped) return;
        try
        {
            using var timeout = new CancellationTokenSource(TelemetryFinalBudgetMs);
            await put(sessionId, SessionFinalPrivacy.ForStorage(report), timeout.Token);
        }
        catch (Exception ex) { TelemetryFailed(ex); }
    }

    /// <summary>报遥测失败：每次远程只记一条日志（服务器连不上时每分钟一条没有意思），不影响会话。</summary>
    private void TelemetryFailed(Exception ex)
    {
        if (Interlocked.Exchange(ref _telemetryFailureLogged, 1) != 0) return;
        AgentLog.Warn($"上报这次远程的遥测失败（这次远程里再失败不再记）：{ex.GetType().Name}");
    }
}
