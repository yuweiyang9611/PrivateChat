using PrivateChat.Agent;

namespace PrivateChat.Api.Tests;

public class UpdateProgressTests
{
    [Fact]
    public void Only_the_first_body_byte_finishes_connecting()
    {
        var meter = new UpdateTransferMeter(12_000);
        meter.Received(0, 400);
        Assert.Equal(new UpdateProgress(UpdateStage.Connecting, 0, 12_000, ElapsedMs: 530, Downloaded: 0), meter.Sample(530));

        meter.Received(2000, 800);
        var first = meter.Sample(850);
        Assert.Equal(new UpdateProgress(UpdateStage.Downloading, 2000, 12_000, FirstByteMs: 800, TransferMs: 50, ElapsedMs: 850, Downloaded: 2000), first);
    }

    [Fact]
    public void Resumed_bytes_count_toward_the_total_but_not_toward_the_speed()
    {
        var meter = new UpdateTransferMeter(12_000, storedBytes: 5_000);
        var waiting = meter.Sample(100);
        Assert.Equal((UpdateStage.Connecting, 0L, 5_000L), (waiting.Stage, waiting.BytesReceived, waiting.DownloadedBytes));

        meter.Received(1_000, 200);
        meter.Received(1_000, 700);
        var downloading = meter.Sample(700);
        Assert.Equal((UpdateStage.Downloading, 2_000L, 7_000L, 2_000L), (downloading.Stage, downloading.BytesReceived, downloading.DownloadedBytes, downloading.BytesPerSecond));

        // 断了重连：回到 Connecting，已有的照报；"已等待"从这次连接算
        meter.Attempt(7_000, 5_000);
        var reconnecting = meter.Sample(6_000);
        Assert.Equal((UpdateStage.Connecting, 2_000L, 7_000L, 1_000L), (reconnecting.Stage, reconnecting.BytesReceived, reconnecting.DownloadedBytes, reconnecting.ElapsedMs));

        // 服务器整份重发：本机已有的从 0 算，网络收到的照样累计
        meter.StartOver();
        meter.Received(500, 6_100);
        var again = meter.Sample(6_100);
        Assert.Equal((UpdateStage.Downloading, 2_500L, 500L), (again.Stage, again.BytesReceived, again.DownloadedBytes));
    }

    [Fact]
    public void Progress_from_an_older_service_without_downloaded_falls_back_to_received()
    {
        Assert.Equal(1_234, new UpdateProgress(UpdateStage.Downloading, 1_234, 9_999).DownloadedBytes);
    }

    [Fact]
    public void Recent_speed_counts_only_new_bytes_and_falls_to_zero_when_the_server_stalls()
    {
        var meter = new UpdateTransferMeter(12_000);
        meter.Received(2000, 800);
        meter.Received(1000, 1100);
        Assert.Null(meter.Sample(1299).BytesPerSecond);
        Assert.Equal(2000, meter.Sample(1300).BytesPerSecond);

        meter.Received(200, 1500);
        Assert.Equal(400, meter.Sample(1800).BytesPerSecond);
        var stalled = meter.Sample(2800);
        Assert.Equal(0, stalled.BytesPerSecond);
        Assert.Equal(3200, stalled.BytesReceived);
        Assert.Equal(800, stalled.FirstByteMs);
        Assert.Equal(2000, stalled.TransferMs);
    }
}
