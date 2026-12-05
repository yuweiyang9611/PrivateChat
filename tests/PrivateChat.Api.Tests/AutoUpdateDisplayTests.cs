using PrivateChat.Agent;
using PrivateChat.Agent.Telemetry;
using PrivateChat.Agent.Ui;

namespace PrivateChat.Api.Tests;

/// <summary>自动升级时被控端自己弹的"正在更新"小窗口：什么时候弹、弹什么字。</summary>
public class AutoUpdateDisplayTests
{
    private const long Mb = 1024 * 1024;

    private sealed class Feed
    {
        public long Now;
        public readonly List<UpdateDisplay> Shown = [];
        public readonly UpdateCheckTrace Trace;

        public Feed() => Trace = new UpdateCheckTrace("auto", "0.8.20", null, null, new AutoUpdateDisplay(Shown.Add, () => Now));
    }

    [Fact]
    public void Download_progress_is_formatted_like_the_window_shows_it()
    {
        var d = new UpdateDisplay("0.8.21", UpdateDisplayStage.Downloading, 56_518_246, 65_431_142, 340 * 1024);
        var lines = UpdateDisplayText.Lines(d);
        Assert.Equal("新版本 0.8.21", lines.Title);
        Assert.Equal("已下载 53.9 / 62.4 MB（86%）· 340 KB/s", lines.Main);
        Assert.Equal("下载完会自动换上新版本，远程协助会断开几秒", lines.Detail);
        Assert.Equal(86, UpdateDisplayText.Percent(d));
        Assert.Equal("正在下载新版本 0.8.21（86%）", UpdateDisplayText.Tooltip(d));

        Assert.Equal("已下载 53.9 / 62.4 MB（86%）", UpdateDisplayText.Lines(d with { BytesPerSecond = null }).Main);
        Assert.Equal("正在开始下载…", UpdateDisplayText.Lines(d with { Bytes = 0, BytesPerSecond = null }).Main);
        Assert.Equal("已下载 0.5 / 0.8 KB（62%）· 512 B/s", UpdateDisplayText.Lines(d with { Bytes = 512, Total = 820, BytesPerSecond = 512 }).Main);
    }

    [Theory]
    [InlineData(800L, "800 B/s")]
    [InlineData(340L * 1024, "340 KB/s")]
    [InlineData(3 * Mb / 2, "1.5 MB/s")]
    public void Speeds_pick_a_readable_unit(long bytesPerSecond, string expected)
        => Assert.Equal(expected, UpdateDisplayText.Speed(bytesPerSecond));

    [Fact]
    public void Each_stage_has_its_own_line_and_only_failed_and_done_close_by_themselves()
    {
        var verifying = new UpdateDisplay("0.8.21", UpdateDisplayStage.Verifying, 100, 100);
        var installing = new UpdateDisplay("0.8.21", UpdateDisplayStage.Installing);
        var failed = new UpdateDisplay("0.8.21", UpdateDisplayStage.Failed, Failure: UpdateDisplayText.FailureReason("network"));
        var done = new UpdateDisplay("0.8.21", UpdateDisplayStage.Done);

        Assert.Equal("正在核对安装包…", UpdateDisplayText.Lines(verifying).Main);
        Assert.Equal("正在换上新版本，马上重新连接…", UpdateDisplayText.Lines(installing).Main);
        Assert.Equal("更新没有完成：网络断了，稍后会自动再试", UpdateDisplayText.Lines(failed).Main);
        Assert.Equal("已更新到 0.8.21", UpdateDisplayText.Lines(done).Main);

        Assert.Null(UpdateDisplayText.Percent(verifying));
        Assert.Equal("正在核对新版本 0.8.21", UpdateDisplayText.Tooltip(verifying));
        Assert.Equal("正在换上新版本 0.8.21", UpdateDisplayText.Tooltip(installing));
        Assert.Null(UpdateDisplayText.Tooltip(failed));
        Assert.Null(UpdateDisplayText.Tooltip(done));

        Assert.Null(UpdateDisplayText.AutoCloseSeconds(UpdateDisplayStage.Downloading));
        Assert.Null(UpdateDisplayText.AutoCloseSeconds(UpdateDisplayStage.Installing));
        Assert.Equal(20, UpdateDisplayText.AutoCloseSeconds(UpdateDisplayStage.Failed));
        Assert.Equal(8, UpdateDisplayText.AutoCloseSeconds(UpdateDisplayStage.Done));

        // 下载完正赶上有人远程：不说"没有完成"，说下好了、远程结束后自动换上
        var waiting = new UpdateDisplay("0.8.21", UpdateDisplayStage.Waiting);
        Assert.Equal("新版本已经下载好了", UpdateDisplayText.Lines(waiting).Main);
        Assert.Equal("远程协助结束后会自动换上，换的时候断开几秒", UpdateDisplayText.Lines(waiting).Detail);
        Assert.Equal("新版本 0.8.21 已下载好，远程结束后自动换上", UpdateDisplayText.Tooltip(waiting));
        Assert.Equal(20, UpdateDisplayText.AutoCloseSeconds(UpdateDisplayStage.Waiting));
        Assert.Null(UpdateDisplayText.Percent(waiting));
    }

    [Theory]
    [InlineData("network", "网络断了，稍后会自动再试")]
    [InlineData("timeout", "下载太慢、超时了，稍后会自动再试")]
    [InlineData("integrity", "下载到的安装包不对，稍后会自动再试")]
    [InlineData("signature", "下载到的安装包不对，稍后会自动再试")]
    [InlineData("storage", "安装包存不下（硬盘可能满了），稍后会自动再试")]
    [InlineData("permission", "没有权限下载或保存新版本，稍后会自动再试")]
    [InlineData("launch", "没能换上新版本，还在用原来的版本，稍后会自动再试")]
    [InlineData("unknown", "出了点意外，稍后会自动再试")]
    public void Failure_reasons_follow_the_admin_error_categories(string code, string expected)
        => Assert.Equal(expected, UpdateDisplayText.FailureReason(code));

    [Fact]
    public void A_full_automatic_update_shows_download_verify_and_install_with_throttled_progress()
    {
        var feed = new Feed();
        feed.Trace.State("checking");
        feed.Trace.Found("0.8.21");
        feed.Trace.Report(new(UpdateStage.Connecting, 0, 100 * Mb));
        feed.Now = 500;
        feed.Trace.Report(new(UpdateStage.Downloading, 10 * Mb, 100 * Mb, Mb));
        feed.Now = 700; // 离上一次才 200 毫秒：不报
        feed.Trace.Report(new(UpdateStage.Downloading, 12 * Mb, 100 * Mb, Mb));
        feed.Now = 1000;
        feed.Trace.Report(new(UpdateStage.Downloading, 20 * Mb, 100 * Mb, Mb));
        feed.Now = 1100; // 阶段变了马上报
        feed.Trace.Report(new(UpdateStage.Verifying, 100 * Mb, 100 * Mb));
        feed.Trace.Report(new(UpdateStage.Verified, 100 * Mb, 100 * Mb));
        feed.Trace.Installing();

        Assert.Equal(
            [UpdateDisplayStage.Downloading, UpdateDisplayStage.Downloading, UpdateDisplayStage.Downloading, UpdateDisplayStage.Verifying, UpdateDisplayStage.Installing],
            feed.Shown.Select(s => s.Stage));
        Assert.Equal([0, 10 * Mb, 20 * Mb], feed.Shown.Take(3).Select(s => s.Bytes));
        Assert.All(feed.Shown, s => Assert.Equal("0.8.21", s.Version));
        Assert.Equal((100 * Mb, (long?)Mb), (feed.Shown[2].Total, feed.Shown[2].BytesPerSecond));
    }

    [Fact]
    public void Nothing_pops_up_when_there_is_no_new_version_or_a_remote_session_is_running()
    {
        var current = new Feed();
        current.Trace.State("checking");
        current.Trace.Found("0.8.20");
        current.Trace.State("current");
        Assert.Empty(current.Shown);

        var busy = new Feed();
        busy.Trace.State("checking");
        busy.Trace.Found("0.8.21");
        busy.Trace.State("busy");
        Assert.Empty(busy.Shown);

        // 查版本清单就失败了（比如断网）：没有要升级的版本，不弹
        var offline = new Feed();
        offline.Trace.State("checking");
        offline.Trace.Failed(new HttpRequestException("synthetic"));
        Assert.Empty(offline.Shown);
    }

    [Fact]
    public void A_cached_installer_goes_straight_to_installing()
    {
        var feed = new Feed();
        feed.Trace.Found("0.8.21");
        feed.Trace.Report(new(UpdateStage.CheckingCache, 0, 100));
        feed.Trace.Report(new(UpdateStage.CacheHit, 0, 100, VerifyMs: 40));
        Assert.Empty(feed.Shown);
        feed.Trace.Installing();
        Assert.Equal(UpdateDisplayStage.Installing, Assert.Single(feed.Shown).Stage);
    }

    [Fact]
    public void A_failure_after_the_window_is_up_says_why_once()
    {
        var feed = new Feed();
        feed.Trace.Found("0.8.21");
        feed.Trace.Report(new(UpdateStage.Downloading, 30, 100, 10));
        var failure = new HttpRequestException("synthetic");
        feed.Trace.Failed(failure);
        feed.Trace.Failed(failure);

        var failed = feed.Shown[^1];
        Assert.Equal(2, feed.Shown.Count);
        Assert.Equal((UpdateDisplayStage.Failed, "网络断了，稍后会自动再试"), (failed.Stage, failed.Failure));
    }

    [Fact]
    public void Swapping_in_the_new_version_can_still_fail_after_installing_was_shown()
    {
        var feed = new Feed();
        feed.Trace.Found("0.8.21");
        feed.Trace.Report(new(UpdateStage.CacheHit, 0, 100));
        feed.Trace.Installing();
        feed.Trace.Failed(new InvalidOperationException("新版本 30 秒没有就绪"));
        Assert.Equal([UpdateDisplayStage.Installing, UpdateDisplayStage.Failed], feed.Shown.Select(s => s.Stage));
        Assert.Equal(UpdateDisplayText.FailureReason("launch"), feed.Shown[^1].Failure);
    }

    [Fact]
    public void A_session_that_starts_during_the_download_closes_the_window_with_a_reason()
    {
        // 下载时没人远程，下载完正赶上有人远程：这次不换（安装包已经下好了），窗口不能停在"正在核对"
        var feed = new Feed();
        feed.Trace.Found("0.8.21");
        feed.Trace.Report(new(UpdateStage.Downloading, 100, 100, 10));
        feed.Trace.Report(new(UpdateStage.Verified, 100, 100));
        feed.Trace.State("busy");
        Assert.Equal((UpdateDisplayStage.Waiting, null), (feed.Shown[^1].Stage, feed.Shown[^1].Failure));
        Assert.Equal("新版本已经下载好了", UpdateDisplayText.Lines(feed.Shown[^1]).Main);
    }

    [Fact]
    public void A_broken_window_never_breaks_the_update()
    {
        var display = new AutoUpdateDisplay(_ => throw new InvalidOperationException("synthetic"));
        var trace = new UpdateCheckTrace("auto", "0.8.20", null, null, display);
        trace.Found("0.8.21");
        trace.Report(new(UpdateStage.Downloading, 1, 100));
        trace.Installing();
        trace.Failed(new IOException("synthetic"));
    }
}
