using System.Net;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent.Session;

internal sealed class SessionTelemetryReporter(ServerApi api, Func<Guid> sessionId, SessionTelemetry telemetry,
    Func<SessionTelemetry, bool, AgentSessionTelemetry> buildReport, CancellationToken stopped)
{
    /// <summary>遥测：中途每隔这么久报一次到现在为止的汇总（服务器按会话覆盖）。</summary>
    private const int TelemetryCheckpointMs = 60_000;
    /// <summary>遥测：中途那几份每份最多等这么久。</summary>
    private const int TelemetryCheckpointTimeoutMs = 15_000;
    /// <summary>遥测：结束时那一份（含一次重试）最多等这么久，到点就算了——不拖住会话的收尾。</summary>
    private const int TelemetryFinalBudgetMs = 3000;
    /// <summary>每 60 秒报一次的那个循环（会话收尾时随会话取消；最后一份要等它收掉再报）。</summary>
    private Task _telemetryLoop = Task.CompletedTask;
    /// <summary>服务器不收（老版本服务器、这次会话已经不收了）：这次远程里不再报。</summary>
    private volatile bool _telemetryStopped;
    /// <summary>上次报出去的那份是汇总的第几笔（<see cref="SessionTelemetry.Revision"/>）：没变就不报。</summary>
    private int _telemetrySent = -1;
    private int _telemetryFailureLogged;
    private readonly Lock _finalGate = new();
    private Task? _finalReport;

    public void Start() => _telemetryLoop = Task.Run(TelemetryLoopAsync);

    public Task ReportFinalAsync()
    {
        lock (_finalGate) return _finalReport ??= Task.Run(SendFinalAsync);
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
    private async Task ReportCheckpointAsync(CancellationToken ct)
    {
        if (_telemetryStopped) return;
        var revision = telemetry.Revision;
        if (revision == _telemetrySent) return;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TelemetryCheckpointTimeoutMs);
            await SendTelemetryAsync(buildReport(telemetry, false), timeout.Token);
            _telemetrySent = revision;
        }
        catch (Exception ex)
        {
            // 会话在收尾（取消了）不算失败
            if (!ct.IsCancellationRequested) TelemetryFailed(ex);
        }
    }

    /// <summary>
    /// 会话收尾时的最后一份（Final）：先等中途那份收掉（它随会话取消了；不等的话它要是晚到服务器，会把最后这份盖掉），
    /// 再报；网络出错（不是服务器明确拒绝）隔一下重试一次。一共最多 <see cref="TelemetryFinalBudgetMs"/>，到点就算了。不抛异常。
    /// </summary>
    private async Task SendFinalAsync()
    {
        try
        {
            using var budget = new CancellationTokenSource(TelemetryFinalBudgetMs);
            await _telemetryLoop.WaitAsync(budget.Token);
            if (_telemetryStopped) return;
            var report = buildReport(telemetry, true);
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    await SendTelemetryAsync(report, budget.Token);
                    return;
                }
                catch (Exception ex) when (attempt == 1 && !budget.IsCancellationRequested && ex is not ServerException { Status: < HttpStatusCode.InternalServerError })
                {
                    await Task.Delay(200, budget.Token);
                }
            }
        }
        catch (Exception ex)
        {
            TelemetryFailed(ex);
        }
    }

    /// <summary>报一份。服务器不收（老版本服务器、这次会话已经不收了）时这次远程里不再报；网络、服务器出错照常抛。</summary>
    private async Task SendTelemetryAsync(AgentSessionTelemetry report, CancellationToken ct)
    {
        if (await api.PutSessionTelemetryAsync(sessionId(), report, ct)) return;
        _telemetryStopped = true;
        AgentLog.Info("服务器不收这次远程的遥测（服务器是老版本，或者这次会话已经不收了），这次远程里不再报");
    }

    /// <summary>报遥测失败：每次远程只记一条日志（服务器连不上时每分钟一条没有意思），不影响会话。</summary>
    private void TelemetryFailed(Exception ex)
    {
        if (Interlocked.Exchange(ref _telemetryFailureLogged, 1) != 0) return;
        AgentLog.Warn($"上报这次远程的遥测失败（这次远程里再失败不再记）：{(ex is OperationCanceledException ? "超时" : ex.Message)}");
    }
}
