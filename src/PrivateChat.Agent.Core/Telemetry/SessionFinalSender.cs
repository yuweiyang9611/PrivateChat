using PrivateChat.Agent.Session;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent.Telemetry;

/// <summary>一条 Hub 连接固定一份登记信息。连上、重连、会话收尾时立即检查，HTTP 单独断网时每分钟再试。</summary>
internal sealed class SessionFinalSender(SessionFinalJournal journal, SessionFinalTarget target,
    Func<Guid, AgentSessionTelemetry, CancellationToken, Task<bool>> put, CancellationToken stopping) : IDisposable
{
    private readonly Lock _gate = new();
    private CancellationTokenSource? _online;
    private SemaphoreSlim? _wake;
    internal Task Drained { get; private set; } = Task.CompletedTask;
    private bool _disposed;

    internal void Connected()
    {
        lock (_gate)
        {
            if (_disposed || stopping.IsCancellationRequested || SessionTelemetry.Disabled) return;
            if (_online is null)
            {
                _online = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                var ct = _online.Token;
                var wake = _wake = new SemaphoreSlim(0, 1);
                // 刚掉线的那一轮可能还在退出，等它放开跨进程发送锁后再处理这次上线。
                var previous = Drained;
                Drained = Task.Run(async () =>
                {
                    await previous;
                    await RunAsync(wake, ct);
                });
            }
            Wake();
        }
    }

    internal void Wake()
    {
        lock (_gate)
        {
            if (_wake is { CurrentCount: 0 } wake) wake.Release();
        }
    }

    internal void Disconnected()
    {
        lock (_gate)
        {
            _wake = null;
            if (_online is { } online)
            {
                _online = null;
                _ = CancelAsync(online);
            }
        }
    }

    private static async Task CancelAsync(CancellationTokenSource online)
    {
        using (online) await online.CancelAsync();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            Disconnected();
        }
    }

    private async Task RunAsync(SemaphoreSlim wake, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await wake.WaitAsync(TimeSpan.FromMinutes(1), ct);
                if (ct.IsCancellationRequested || SessionTelemetry.Disabled) continue;
                try
                {
                    await journal.DrainAsync(target, put, ct);
                }
                catch (Exception ex)
                {
                    if (ct.IsCancellationRequested) return;
                    AgentLog.Warn($"远程结束汇总留待下次补报（{ex.GetType().Name}）");
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }
}
