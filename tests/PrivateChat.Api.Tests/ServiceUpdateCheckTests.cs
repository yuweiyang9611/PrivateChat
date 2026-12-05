using System.Text.Json.Nodes;
using PrivateChat.Agent;
using PrivateChat.Agent.Service;

namespace PrivateChat.Api.Tests;

public class ServiceUpdateCheckTests
{
    [Fact]
    public async Task Reply_carries_the_check_message_and_progress_is_forwarded_in_order()
    {
        var relay = new ServiceUpdateCheck();
        var seen = new List<UpdateProgress>();
        var reply = await relay.RunAsync((progress, _) =>
        {
            progress.Report(new UpdateProgress(UpdateStage.Connecting, 0, 100));
            progress.Report(new UpdateProgress(UpdateStage.Downloading, 50, 100));
            progress.Report(new UpdateProgress(UpdateStage.Verified, 100, 100));
            return Task.FromResult("已更新到 9.9.9，正在重新打开。");
        }, seen.Add);

        Assert.Equal("已更新到 9.9.9，正在重新打开。", ServiceUpdateCheck.ReadReply(reply));
        Assert.Equal([UpdateStage.Connecting, UpdateStage.Downloading, UpdateStage.Verified], seen.Select(p => p.Stage));
    }

    [Fact]
    public async Task Only_one_check_runs_at_a_time_and_cancel_stops_only_that_one()
    {
        var relay = new ServiceUpdateCheck();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        async Task<string> Slow(IProgress<UpdateProgress> _, CancellationToken ct)
        {
            Interlocked.Increment(ref calls);
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return "不该走到这里";
        }

        var first = relay.RunAsync(Slow, _ => { });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = await relay.RunAsync(Slow, _ => { });
        Assert.Equal("正在检查或安装更新，请稍后再试。", ServiceUpdateCheck.ReadReply(second));
        Assert.Equal(1, calls);

        relay.CancelRunning();
        Assert.Equal("已取消检查更新。", ServiceUpdateCheck.ReadReply(await first.WaitAsync(TimeSpan.FromSeconds(5))));

        // 停下之后可以再查；没有在跑的时候取消什么都不做
        relay.CancelRunning();
        var again = await relay.RunAsync((_, _) => Task.FromResult("当前已是最新版本（9.9.9）。"), _ => { });
        Assert.Equal("当前已是最新版本（9.9.9）。", ServiceUpdateCheck.ReadReply(again));
    }

    [Fact]
    public async Task Failures_come_back_as_a_reason_the_tray_shows()
    {
        var relay = new ServiceUpdateCheck();
        var failed = await relay.RunAsync((_, _) => throw new InvalidOperationException("新版本 9.9.9 在 10:00 换过一次没起来，6 小时内不再试"), _ => { });
        var ex = Assert.Throws<ServiceUpdateFailedException>(() => ServiceUpdateCheck.ReadReply(failed));
        Assert.Equal("新版本 9.9.9 在 10:00 换过一次没起来，6 小时内不再试", ex.Message);

        // 不是托盘取消的（服务正在停）：算没完成，不算"已取消"
        var stopping = await relay.RunAsync((_, _) => throw new OperationCanceledException(), _ => { });
        Assert.Equal("服务正在停止，请稍后再试。", Assert.Throws<ServiceUpdateFailedException>(() => ServiceUpdateCheck.ReadReply(stopping)).Message);

        var notReady = await relay.RunAsync(null, _ => { });
        Assert.Throws<ServiceUpdateFailedException>(() => ServiceUpdateCheck.ReadReply(notReady));
    }

    [Fact]
    public async Task A_broken_progress_sink_does_not_break_the_update()
    {
        var relay = new ServiceUpdateCheck();
        var reply = await relay.RunAsync((progress, _) =>
        {
            progress.Report(new UpdateProgress(UpdateStage.Downloading, 1, 2));
            return Task.FromResult("好了");
        }, _ => throw new IOException("管道断了"));
        Assert.Equal("好了", ServiceUpdateCheck.ReadReply(reply));
    }

    [Fact]
    public void Progress_survives_the_pipe_and_bad_bodies_are_ignored()
    {
        var progress = new UpdateProgress(UpdateStage.Downloading, 12_345, 62_000_000, BytesPerSecond: 800_000, FirstByteMs: 120, TransferMs: 900, ElapsedMs: 1_020);
        var body = ServiceUpdateCheck.ProgressBody(progress);
        body["cmd"] = ServiceUpdateCheck.Progress; // 发出去时管道会加上
        var received = JsonNode.Parse(body.ToJsonString())!.AsObject();
        Assert.Equal(progress, ServiceUpdateCheck.ReadProgress(received));

        Assert.Null(ServiceUpdateCheck.ReadProgress(new JsonObject { ["cmd"] = ServiceUpdateCheck.Progress }));
        Assert.Null(ServiceUpdateCheck.ReadProgress(new JsonObject { ["progress"] = new JsonObject { ["stage"] = "NoSuchStage" } }));
    }

    [Fact]
    public void A_reply_without_a_result_is_an_error()
    {
        Assert.Throws<InvalidDataException>(() => ServiceUpdateCheck.ReadReply([]));
    }
}
