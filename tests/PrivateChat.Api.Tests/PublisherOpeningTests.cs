using PrivateChat.Agent.Realtime;
using PrivateChat.Agent.Session;

namespace PrivateChat.Api.Tests;

public class PublisherOpeningTests
{
    [Fact]
    public void Synchronous_cancellation_cannot_report_failure_for_the_stopped_or_replacement_attempt()
    {
        var telemetry = new SessionTelemetry("test");
        var old = new PublisherOpening(telemetry.BeginPublisherAttempt()) { CandidateTypes = () => ("host", "srflx") };
        PublisherOpening? current = old;
        var callbacks = 0;
        using var registration = old.Token.Register(() =>
        {
            callbacks++;
            Assert.NotSame(old, current);
            old.Release(); // 同步完成 OpenRealtimeAsync 的 finally
            Assert.True(old.Token.IsCancellationRequested); // Cancel 返回前 CTS 仍然有效
        });

        var stopped = PublisherOpening.DetachForCancellation(ref current);
        Assert.Null(current);
        Assert.Null(PublisherOpening.DetachForCancellation(ref current));
        current = new PublisherOpening(telemetry.BeginPublisherAttempt());
        stopped!.CancelDetached();
        Assert.Equal(1, callbacks);
        Assert.False(current.Token.IsCancellationRequested);
        var attempts = telemetry.Build(false).PublisherAttempts!;
        Assert.Equal(["cancelled", "pending"], attempts.Select(a => a.Outcome));
        Assert.Equal(("host", "srflx"), (attempts[0].LocalCandidateType, attempts[0].RemoteCandidateType));
        current.Release();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Token_lives_until_both_worker_and_stop_are_done(bool workerFirst)
    {
        var worker = new PublisherOpening(null);
        PublisherOpening? current = worker;
        var stopped = PublisherOpening.DetachForCancellation(ref current)!;
        if (workerFirst) worker.Release(); // 摘下线路后、调 Cancel 之前就跑完了
        stopped.CancelDetached();
        if (!workerFirst)
        {
            Assert.True(worker.Token.IsCancellationRequested); // 先收到了取消，后台任务才被调度
            worker.Release();
        }
        Assert.Throws<ObjectDisposedException>(() => worker.Token);
    }
}
