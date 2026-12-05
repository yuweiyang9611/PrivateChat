using System.Text.Json.Nodes;
using PrivateChat.Agent;
using PrivateChat.Agent.Service;

namespace PrivateChat.Api.Tests;

public class UpdateDisplayRelayTests
{
    private static UpdateDisplay? ThroughPipe(UpdateDisplay display)
    {
        var body = UpdateDisplayMessage.Body(display);
        body["cmd"] = UpdateDisplayMessage.Command; // 发出去时管道会加上
        return UpdateDisplayMessage.Read(JsonNode.Parse(body.ToJsonString())!.AsObject());
    }

    [Fact]
    public void Displays_survive_the_pipe()
    {
        var downloading = new UpdateDisplay("0.8.21", UpdateDisplayStage.Downloading, 12_345, 62_000_000, 800_000);
        var failed = new UpdateDisplay("0.8.21", UpdateDisplayStage.Failed, Failure: "新版本 0.8.21 在 10:00 换过一次没起来，6 小时内不再试");
        var done = new UpdateDisplay("0.8.21", UpdateDisplayStage.Done);
        Assert.Equal(downloading, ThroughPipe(downloading));
        Assert.Equal(failed, ThroughPipe(failed));
        Assert.Equal(done, ThroughPipe(done));

        // 阶段按名字发（两头是同一个 exe，但日志里看得懂）
        Assert.Equal("Downloading", UpdateDisplayMessage.Body(downloading)["display"]!["stage"]!.GetValue<string>());
    }

    [Fact]
    public void Bad_messages_are_ignored()
    {
        JsonObject With(JsonNode? display) => new() { ["cmd"] = UpdateDisplayMessage.Command, ["display"] = display };

        Assert.Null(UpdateDisplayMessage.Read(new JsonObject { ["cmd"] = UpdateDisplayMessage.Command }));
        Assert.Null(UpdateDisplayMessage.Read(With("0.8.21")));
        Assert.Null(UpdateDisplayMessage.Read(With(new JsonObject { ["version"] = "0.8.21", ["stage"] = "NoSuchStage" })));
        Assert.Null(UpdateDisplayMessage.Read(With(new JsonObject { ["version"] = "0.8.21", ["stage"] = 99 })));
        Assert.Null(UpdateDisplayMessage.Read(With(new JsonObject { ["version"] = "0.8.21", ["stage"] = "Downloading", ["bytes"] = -1 })));
        Assert.Null(UpdateDisplayMessage.Read(With(new JsonObject { ["version"] = "0.8.21", ["stage"] = "Downloading", ["total"] = -1 })));
        Assert.Null(UpdateDisplayMessage.Read(With(new JsonObject { ["version"] = "0.8.21", ["stage"] = "Downloading", ["bytesPerSecond"] = -1 })));
        Assert.Null(UpdateDisplayMessage.Read(With(new JsonObject { ["version"] = "不是版本号", ["stage"] = "Done" })));
        Assert.Null(UpdateDisplayMessage.Read(With(new JsonObject { ["stage"] = "Done" })));
        Assert.Null(UpdateDisplayMessage.Read(With(new JsonObject { ["version"] = 5, ["stage"] = "Done" })));
    }

    [Fact]
    public void Progress_is_replayed_to_a_reconnecting_helper_while_it_is_fresh()
    {
        var replay = new UpdateDisplayReplay();
        Assert.Null(replay.ForReplay(0));

        var first = new UpdateDisplay("0.8.21", UpdateDisplayStage.Downloading, 10, 100);
        var later = first with { Bytes = 50 };
        replay.Record(first, 1_000);
        replay.Record(later, 2_000);
        replay.Delivered(later); // 还在进行的：发到过也照样补发
        Assert.Same(later, replay.ForReplay(2_000 + (long)UpdateDisplayReplay.ProgressFresh.TotalMilliseconds));

        // 很久没有新的一条了（比如下好了正赶上开始远程，推迟安装）：不再补发，也不留着
        Assert.Null(replay.ForReplay(2_001 + (long)UpdateDisplayReplay.ProgressFresh.TotalMilliseconds));
        Assert.Null(replay.ForReplay(2_000));
    }

    [Fact]
    public void A_finished_update_is_shown_once()
    {
        var replay = new UpdateDisplayReplay();
        var done = new UpdateDisplay("0.8.21", UpdateDisplayStage.Done);
        replay.Record(done, 0);

        // 服务刚换上新版本时界面进程还没连上：连上时补发，发到了就不再给（之后再登录不会冒出来）
        Assert.Same(done, replay.ForReplay(5_000));
        Assert.Same(done, replay.ForReplay(6_000)); // 补发那次没发出去（管道断了）：下次连上再给
        replay.Delivered(done);
        Assert.Null(replay.ForReplay(7_000));

        // 没人登录：太久以前的结果不给
        var failed = new UpdateDisplay("0.8.22", UpdateDisplayStage.Failed, Failure: "下载中断");
        replay.Record(failed, 10_000);
        Assert.Null(replay.ForReplay(10_001 + (long)UpdateDisplayReplay.FinishedFresh.TotalMilliseconds));
    }

    [Fact]
    public void Delivering_an_older_display_does_not_drop_a_newer_one()
    {
        var replay = new UpdateDisplayReplay();
        var failed = new UpdateDisplay("0.8.21", UpdateDisplayStage.Failed, Failure: "下载中断");
        var retry = new UpdateDisplay("0.8.21", UpdateDisplayStage.Downloading, 1, 100);
        replay.Record(failed, 0);
        replay.Record(retry, 1_000);
        replay.Delivered(failed); // 发 Failed 的那次晚完成：已经在重下了
        Assert.Same(retry, replay.ForReplay(1_000));
    }

    [Theory]
    [InlineData(true, "0.8.20", "0.8.21", true)]   // --apply-update 刚换上新版本
    [InlineData(true, "0.8.20.0", "0.8.21", true)]
    [InlineData(false, "0.8.20", "0.8.21", false)] // 平常启动、重启电脑：没有在等的 --apply-update（登记的版本没改成过也不算）
    [InlineData(true, "0.8.21", "0.8.21", false)]  // 新版本没起来，换回旧版本：登记的还是它
    [InlineData(true, "0.8.21", "0.8.20", false)]  // 新版本已经登记了自己才倒下，换回旧版本
    [InlineData(true, null, "0.8.21", false)]      // 读不到登记的版本：不说
    [InlineData(true, "不是版本号", "0.8.21", false)]
    public void Only_a_start_right_after_an_update_to_this_version_is_announced(bool updaterWaiting, string? previous, string current, bool expected)
        => Assert.Equal(expected, ServiceRestartNotice.JustUpdated(updaterWaiting, previous, current));
}
