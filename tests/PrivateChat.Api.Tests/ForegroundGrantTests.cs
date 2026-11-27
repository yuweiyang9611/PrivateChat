using PrivateChat.Agent.Platform;
using Xunit;

namespace PrivateChat.Api.Tests;

public class ForegroundGrantTests
{
    private const string Installed = @"C:\Program Files\PrivateChat\Agent\PrivateChat.Agent.exe";

    /// <summary>2026-11-27 虚拟机第五轮：换前台的权利只让给这个会话里跑着装好那份程序的进程（服务开的界面进程），不让给别的。</summary>
    [Fact]
    public void Only_the_installed_program_in_the_same_session_gets_the_foreground()
    {
        ForegroundGrantRules.Candidate[] candidates =
        [
            new(10, 1, Installed),                                     // 界面进程（--helper）
            new(11, 1, Installed.ToUpperInvariant()),                  // 路径大小写不同也算
            new(12, 0, Installed),                                     // 服务本身在会话 0
            new(13, 2, Installed),                                     // 别的账户的会话
            new(14, 1, @"C:\Users\someone\Downloads\PrivateChat.Agent.exe"), // 下载下来的那份（发起安装的自己或别的）
            new(15, 1, null),                                          // 看不了路径
            new(16, null, Installed),                                  // 看不了会话
            new(20, 1, Installed),                                     // 自己
            new(10, 1, Installed),                                     // 快照里重复
        ];
        Assert.Equal([10, 11], ForegroundGrantRules.Targets(candidates, session: 1, self: 20, Installed));
        Assert.Empty(ForegroundGrantRules.Targets([], 1, 20, Installed));
    }

    [Fact]
    public void The_device_code_window_stops_retrying_after_about_twenty_seconds()
    {
        var total = ForegroundGrantRules.RetryMilliseconds * ForegroundGrantRules.MaxRetries;
        Assert.InRange(total, 15_000, 30_000);
    }
}
