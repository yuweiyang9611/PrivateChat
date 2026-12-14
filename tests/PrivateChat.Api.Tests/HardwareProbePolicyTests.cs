using PrivateChat.Agent.Telemetry;
using PrivateChat.Agent.Video;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Api.Tests;

public class HardwareProbePolicyTests
{
    private static readonly TelemetryDisplay ConsoleScreen = new(@"\\.\DISPLAY1", 1920, 1080, 120, 125, true, "AMD");

    [Theory]
    [InlineData("探测进程退出码 0x40010004，什么结果都没写出来", true)]
    [InlineData("探测进程退出码 0xC000013A（停在：桌面复制）", true)]
    [InlineData("探测进程退出码 0xC0000005（停在：桌面复制）", false)]
    [InlineData("探测进程退出码 2", false)]
    [InlineData("探测超时", false)]
    public void Probe_interruption_policy_also_recognizes_previous_cache_messages(string problem, bool interrupted)
        => Assert.Equal(interrupted, HardwareProbePolicy.Interrupted(["另一个探测问题", problem]));

    [Fact]
    public void Transitional_screen_reports_retain_the_last_known_console_topology()
    {
        TelemetryDisplay[] known = [ConsoleScreen];
        Assert.Same(known, HardwareProbePolicy.ConsoleDisplays([], known));
        Assert.Same(known, HardwareProbePolicy.ConsoleDisplays([new(0, new(0, 0, 0, 0), true, ConsoleScreen.DeviceName)], known));
        Assert.Same(known, HardwareProbePolicy.ConsoleDisplays([new(0, new(0, 0, 1024, 768), true, null)], known));
        Assert.Same(known, HardwareProbePolicy.ConsoleDisplays([new(0, new(0, 0, 1024, 768), true, "WinDisc")], known));
        Assert.Empty(HardwareProbePolicy.ConsoleDisplays([], []));
    }

    [Fact]
    public void Service_uses_console_bounds_and_retains_probe_metadata_only_for_the_same_output()
    {
        ScreenInfo[] screens = [
            new(0, new(0, 0, 2560, 1440), false, @"\\.\display1"),
            new(1, new(2560, 0, 1920, 1200), true, @"\\.\DISPLAY2"),
        ];
        var refreshed = HardwareProbePolicy.ConsoleDisplays(screens, [ConsoleScreen]);
        Assert.Equal(ConsoleScreen with { Width = 2560, Height = 1440, Primary = false }, refreshed[0]);
        Assert.Equal(new TelemetryDisplay(@"\\.\DISPLAY2", 1920, 1200, 0, 0, true, null), refreshed[1]);
    }
}
