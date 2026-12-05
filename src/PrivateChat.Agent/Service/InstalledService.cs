using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using PrivateChat.Agent.Platform;

namespace PrivateChat.Agent.Service;

/// <summary>安装期间停止服务，保留原启动类型。0.8.13 的升级进程不在服务作业里，所以也单独检查。</summary>
internal sealed class InstalledService
{
    private const string Name = ServicePaths.ServiceName;
    internal static string Command => $"{SessionLauncher.Quote(ServicePaths.ProgramExe)} --service";
    public string? Image { get; init; }
    public uint Start { get; init; }
    public string[]? EnvironmentValues { get; init; }
    public ServiceControl.Recovery? Recovery { get; init; }
    public bool Registered { get; init; }
    public bool WasRunning { get; init; }

    internal static InstalledService Capture()
    {
        var state = ServiceControl.State(Name);
        using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{Name}");
        if (key is null && state is null) return new();
        if (key is null || state is null || key.GetValue("Start") is not int start)
            throw new IOException("查不到原来服务的状态，请稍后再试。");
        return new() { Registered = true, WasRunning = state != ServiceControl.Stopped, Start = (uint)start,
            Image = key.GetValue("ImagePath", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? throw new IOException("查不到服务程序路径"),
            EnvironmentValues = key.GetValue("Environment") as string[], Recovery = ServiceControl.ReadRecovery(Name) };
    }

    /// <summary>
    /// 装好的系统服务是哪一版（只用来显示、决定要不要问"升级吗"）：先看程序文件末尾签名里写的版本号（只读末尾几十字节、不核对，
    /// 普通用户也能读，Program Files 里给了 BU 读和执行），读不了再看「设置 → 应用」登记的版本（服务每次启动时会更新它）。
    /// 打开文件时允许别人改名删除：服务的自动升级这时可能正要把这个 exe 改名换掉，不能因为这里开着就让它失败。
    /// 查不到、没装服务、出了任何错都返回 null（调用的地方当"看不出版本"，照旧说装成了系统服务）。
    /// </summary>
    internal static string? Version()
    {
        try
        {
            if (!File.Exists(ServicePaths.ProgramExe)) return null;
            try
            {
                using var file = new FileStream(ServicePaths.ProgramExe, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                return ReleaseSignature.PeekVersion(file);
            }
            catch (Exception ex)
            {
                AgentLog.Info($"读不出装好的程序签名里的版本（{ex.GetType().Name}），改看登记的版本");
            }
            using var key = Registry.LocalMachine.OpenSubKey(Installer.UninstallKey);
            return key?.GetValue("DisplayVersion") as string;
        }
        catch (Exception ex)
        {
            AgentLog.Info($"查不到装好的系统服务的版本（{ex.GetType().Name}）");
            return null;
        }
    }

    internal void Stop(Action? beforeStop = null)
    {
        if (Busy(updaterOnly: true)) throw new IOException("服务正在自动更新，请等更新完成后再试。");
        if (Registered)
        {
            beforeStop?.Invoke();
            if (!ServiceControl.Stop(Name, TimeSpan.FromSeconds(30))) throw new TimeoutException("服务没有及时停下来，请稍后再试。");
        }
        var timer = Stopwatch.StartNew();
        while (Busy(updaterOnly: false))
        {
            if (timer.Elapsed >= TimeSpan.FromSeconds(30)) throw new TimeoutException("原来的服务或它启动的程序还在运行，请稍后再试。");
            Thread.Sleep(250);
        }
    }

    internal void RestoreEnvironment()
    {
        using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{Name}", writable: true)
            ?? throw new IOException("原来的服务登记找不到了");
        if (EnvironmentValues is null) key.DeleteValue("Environment", throwOnMissingValue: false);
        else key.SetValue("Environment", EnvironmentValues, RegistryValueKind.MultiString);
        key.Flush();
    }

    internal void Resume()
    {
        ServiceControl.SetStartType(Name, Start, Image);
        if (!WasRunning) return;
        var state = ServiceControl.State(Name);
        var clock = Stopwatch.StartNew();
        while (state == 3 && clock.Elapsed < TimeSpan.FromSeconds(30))
        {
            Thread.Sleep(200);
            state = ServiceControl.State(Name);
        }
        if (state == ServiceControl.Stopped) ServiceControl.Start(Name);
        else if (state is not (2 or ServiceControl.Running)) throw new IOException("原服务还没有恢复运行，请稍后重试。");
    }

    // 通过系统进程清单也能看到旧版本启动的工作进程、界面、探测和换版本进程。
    // 从「设置 → 应用」卸载时，未提权的父进程仍在等待退出码，不能把它也当成服务子进程。
    private static bool Busy(bool updaterOnly)
    {
        foreach (var entry in ProcessList.Named("PrivateChat.Agent"))
        {
            if (entry.Pid == Environment.ProcessId) continue;
            (string? Image, string? CommandLine, string? OwnerSid)? details;
            try { details = ProcessList.InspectWithPrivilege(entry.Pid); }
            catch (System.ComponentModel.Win32Exception ex)
            {
                // 按需打开 SeDebugPrivilege 后还打不开：多半是被保护的进程，不是我们的；记一笔，不挡安装
                AgentLog.Warn($"看不了进程 {entry.Pid}（{entry.Name}）：{ex.Message}");
                continue;
            }
            if (details is not { } process) continue; // 刚退出
            // 先看账号，普通用户启动的同名进程不参与等待
            if (InstallProcessRules.Busy(process.OwnerSid, InstalledMode, updaterOnly)) return true;

            string? InstalledMode()
            {
                var exe = process.Image ?? throw new IOException("有远程协助进程的状态查不到，请稍后再试。");
                if (!string.Equals(Path.GetDirectoryName(exe), ServicePaths.ProgramDir, StringComparison.OrdinalIgnoreCase)) return null;
                var args = process.CommandLine ?? throw new IOException("查不到已安装程序的启动方式，请稍后再试。");
                return Regex.Match(args, """^\s*(?:"[^"]*"|\S+)\s+(--[\w-]+)""").Groups[1].Value;
            }
        }
        return false;
    }
}
