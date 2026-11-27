using PrivateChat.Agent.Platform;
using Xunit;

namespace PrivateChat.Api.Tests;

public class ForegroundGrantTests
{
    private const string Installed = @"C:\Program Files\PrivateChat\Agent\PrivateChat.Agent.exe";
    private const int Service = 900;
    private const long ServiceStarted = 1_000;

    /// <summary>2026-11-27 虚拟机第五轮：换前台的权利只让给这个会话里跑着装好那份程序、由服务开的进程（界面进程），不让给别的。</summary>
    [Fact]
    public void Only_the_installed_program_started_by_the_service_in_the_same_session_gets_the_foreground()
    {
        ForegroundGrantRules.Candidate[] candidates =
        [
            new(10, 1, Installed, Service, 2_000),                                     // 界面进程（--helper）
            new(11, 1, Installed.ToUpperInvariant(), Service, 2_000),                  // 路径大小写不同也算
            new(Service, 0, Installed, 4, 1_000),                                      // 服务本身在会话 0
            new(13, 2, Installed, Service, 2_000),                                     // 别的账户的会话
            new(14, 1, @"C:\Users\someone\Downloads\PrivateChat.Agent.exe", Service, 2_000), // 下载下来的那份
            new(15, 1, null, Service, 2_000),                                          // 看不了路径
            new(16, null, Installed, Service, 2_000),                                  // 看不了会话
            new(20, 1, Installed, Service, 2_000),                                     // 自己
            new(10, 1, Installed, Service, 2_000),                                     // 快照里重复
        ];
        Assert.Equal([10, 11], ForegroundGrantRules.Targets(candidates, session: 1, self: 20, Installed, Service, ServiceStarted));
        Assert.Empty(ForegroundGrantRules.Targets([], 1, 20, Installed, Service, ServiceStarted));
    }

    /// <summary>复查：普通用户自己双击 Program Files 里那份程序，路径、会话都对，但父进程不是服务，不让。</summary>
    [Fact]
    public void A_copy_the_person_started_themselves_does_not_get_the_foreground()
    {
        ForegroundGrantRules.Candidate[] candidates =
        [
            new(30, 1, Installed, 5_000, 2_000),  // 资源管理器开的
            new(31, 1, Installed, null, 2_000),   // 查不到父进程
            new(32, 1, Installed, Service, null), // 查不到启动时间
        ];
        Assert.Empty(ForegroundGrantRules.Targets(candidates, 1, 20, Installed, Service, ServiceStarted));
    }

    /// <summary>父进程号被重用：原来开它的进程退出了、服务后来拿到同一个号。服务比它晚启动，不算服务开的。</summary>
    [Fact]
    public void A_process_older_than_the_service_does_not_count_as_started_by_it()
    {
        ForegroundGrantRules.Candidate[] candidates =
        [
            new(40, 1, Installed, Service, 500),            // 比服务早
            new(41, 1, Installed, Service, ServiceStarted), // 同一刻也不算
            new(42, 1, Installed, Service, 1_001),          // 比服务晚：算
        ];
        Assert.Equal([42], ForegroundGrantRules.Targets(candidates, 1, 20, Installed, Service, ServiceStarted));
    }

    /// <summary>查不到服务进程（没装、没在跑、看不到它的启动时间）：谁都不让。</summary>
    [Fact]
    public void Nobody_gets_the_foreground_when_the_service_process_is_unknown()
    {
        ForegroundGrantRules.Candidate[] candidates = [new(10, 1, Installed, Service, 2_000)];
        Assert.Empty(ForegroundGrantRules.Targets(candidates, 1, 20, Installed, servicePid: null, serviceCreated: ServiceStarted));
        Assert.Empty(ForegroundGrantRules.Targets(candidates, 1, 20, Installed, Service, serviceCreated: null));
    }

    /// <summary>界面进程那边：一直没到前面就试满 MaxRetries 次（约 20 秒）停下；到了前面、窗口藏起来马上停。</summary>
    [Fact]
    public void The_device_code_window_stops_retrying_when_in_front_hidden_or_after_the_last_try()
    {
        var tries = 0;
        while (ForegroundGrantRules.KeepTrying(visible: true, foreground: false, ++tries)) { }
        Assert.Equal(ForegroundGrantRules.MaxRetries + 1, tries);
        Assert.InRange(ForegroundGrantRules.RetryMilliseconds * ForegroundGrantRules.MaxRetries, 15_000, 30_000);

        Assert.False(ForegroundGrantRules.KeepTrying(visible: true, foreground: true, 1));
        Assert.False(ForegroundGrantRules.KeepTrying(visible: false, foreground: false, 1));
        Assert.True(ForegroundGrantRules.KeepTrying(visible: true, foreground: false, ForegroundGrantRules.MaxRetries));
    }
}
