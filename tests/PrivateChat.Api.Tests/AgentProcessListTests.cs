using System.Diagnostics;
using PrivateChat.Agent.Platform;
using Xunit;

namespace PrivateChat.Api.Tests;

public class AgentProcessListTests
{
    /// <summary>
    /// 2026-11-28 虚拟机第七轮：卸载停完服务、等它开的进程退出时报"有远程协助进程的状态查不到"。
    /// 刚退出、句柄还被别人拿着的进程：打得开、账户读得出，程序路径读不出来（Windows 给错误 31）。这种要算"已经没了"。
    /// </summary>
    [Fact]
    public void A_process_that_has_exited_but_is_still_held_open_counts_as_gone()
    {
        if (!OperatingSystem.IsWindows()) return; // 服务器上的测试容器是 Linux
        using var child = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"), "/c exit 3")
            { UseShellExecute = false, CreateNoWindow = true })!;
        // 拿着这个句柄：进程对象还在，进程号不会被重用
        child.WaitForExit();
        Assert.Equal(3, child.ExitCode);
        Assert.Null(ProcessList.Inspect(child.Id));

        // 还在跑的照常读得出来
        var self = ProcessList.Inspect(Environment.ProcessId);
        Assert.NotNull(self);
        Assert.Equal(Environment.ProcessPath, self.Value.Image, ignoreCase: true);
        Assert.NotNull(self.Value.OwnerSid);
    }
}
