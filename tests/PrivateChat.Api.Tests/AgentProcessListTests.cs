using System.ComponentModel;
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

    [Fact]
    public void InspectWithPrivilege_only_enables_debug_privilege_when_access_is_denied_or_owner_missing()
    {
        if (!OperatingSystem.IsWindows()) return;

        // 首次直接读到完整信息：不碰 SeDebugPrivilege
        var enableCalls = 0;
        var ok = ProcessList.InspectWithPrivilege(10,
            _ => ("agent.exe", "agent.exe", "S-1-5-21-1"),
            () => { enableCalls++; return true; });
        Assert.Equal(("agent.exe", "agent.exe", "S-1-5-21-1"), ok);
        Assert.Equal(0, enableCalls);

        // 遇到 ERROR_ACCESS_DENIED (5)：按需启用并重试一次
        var attempts = 0;
        var deniedThenOk = ProcessList.InspectWithPrivilege(20, _ =>
        {
            if (++attempts == 1) throw new Win32Exception(5);
            return ("agent.exe", "agent.exe --service", "S-1-5-18");
        }, () => { enableCalls++; return true; });
        Assert.Equal(("agent.exe", "agent.exe --service", "S-1-5-18"), deniedThenOk);
        Assert.Equal(2, attempts);
        Assert.Equal(1, enableCalls);

        // 打得开句柄但读不出令牌（OwnerSid == null）：按需启用并重试一次
        attempts = 0;
        enableCalls = 0;
        var noOwnerThenOk = ProcessList.InspectWithPrivilege(30, _ =>
            ++attempts == 1
                ? ("agent.exe", "agent.exe --service", null)
                : ("agent.exe", "agent.exe --service", "S-1-5-18"),
            () => { enableCalls++; return true; });
        Assert.Equal(("agent.exe", "agent.exe --service", "S-1-5-18"), noOwnerThenOk);
        Assert.Equal(2, attempts);
        Assert.Equal(1, enableCalls);

        // 非 5 的 Win32 错误：不启用 SeDebugPrivilege，直接透传
        enableCalls = 0;
        var ex = Assert.Throws<Win32Exception>(() =>
        {
            if (OperatingSystem.IsWindows())
                ProcessList.InspectWithPrivilege(40, _ => throw new Win32Exception(31), () => { enableCalls++; return true; });
        });
        Assert.Equal(31, ex.NativeErrorCode);
        Assert.Equal(0, enableCalls);

        // 启用失败（或已尝试过返回 false）：不重复调用 inspect
        attempts = 0;
        enableCalls = 0;
        Assert.Throws<Win32Exception>(() =>
        {
            if (OperatingSystem.IsWindows())
                ProcessList.InspectWithPrivilege(50, _ =>
                {
                    attempts++;
                    throw new Win32Exception(5);
                }, () => { enableCalls++; return false; });
        });
        Assert.Equal(1, attempts);
        Assert.Equal(1, enableCalls);
    }
}
