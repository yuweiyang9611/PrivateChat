using PrivateChat.Agent.Session;

namespace PrivateChat.Agent.Realtime;

internal sealed class PublisherOpening(SessionTelemetry.PublisherAttempt? telemetry)
{
    private readonly CancellationTokenSource _cancellation = new();
    private int _owners = 1; // OpenRealtimeAsync 持有到 finally，即使后台任务还没开始。
    public CancellationToken Token => _cancellation.Token;
    public SessionTelemetry.PublisherAttempt? Telemetry => telemetry;
    public volatile Func<(string? Local, string? Remote)>? CandidateTypes;

    public void Finish(SessionTelemetry.PublisherOutcome outcome, string? error = null)
        => telemetry?.Finish(outcome, CandidateTypes?.Invoke() ?? default, error);

    // 持线路锁摘下这次尝试。锁外取消时，即使回调同步进了 worker 的 finally，两边也都用完才释放 CTS。
    public static PublisherOpening? DetachForCancellation(ref PublisherOpening? current)
    {
        var opening = current;
        current = null;
        if (opening is not null)
        {
            Interlocked.Increment(ref opening._owners);
            opening.Finish(SessionTelemetry.PublisherOutcome.Cancelled);
        }
        return opening;
    }

    public void CancelDetached()
    {
        try { _cancellation.Cancel(); }
        finally { Release(); }
    }

    public void Release()
    {
        if (Interlocked.Decrement(ref _owners) == 0) _cancellation.Dispose();
    }
}
