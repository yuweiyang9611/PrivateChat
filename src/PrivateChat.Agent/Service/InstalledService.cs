using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using PrivateChat.Agent.Platform;

namespace PrivateChat.Agent.Service;

/// <summary>安装期间暂时禁止 SCM 启动服务。0.8.13 的升级进程不在服务作业里，所以也单独检查。</summary>
internal sealed class InstalledService
{
    private const string Name = ServicePaths.ServiceName;
    internal static string Command => $"{SessionLauncher.Quote(ServicePaths.ProgramExe)} --service";
    internal string? Image { get; }
    private readonly uint _start;
    private readonly string[]? _environment;
    internal bool Registered { get; }
    internal bool WasRunning { get; }
    internal bool Disabled { get; private set; }

    internal InstalledService()
    {
        var state = ServiceControl.State(Name);
        using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{Name}");
        if (key is null && state is null) return;
        if (key is null || state is null || key.GetValue("Start") is not int start)
            throw new IOException("查不到原来服务的状态，请稍后再试。");
        Registered = true;
        WasRunning = state != ServiceControl.Stopped;
        _start = (uint)start;
        Image = key.GetValue("ImagePath", null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
        _environment = key.GetValue("Environment") as string[];
    }

    internal void Stop()
    {
        if (Busy(updaterOnly: true)) throw new IOException("服务正在自动更新，请等更新完成后再试。");
        if (Registered)
        {
            ServiceControl.SetStartType(Name, 4); // SERVICE_DISABLED，挡住恢复重启和其他启动请求
            Disabled = true;
            if (!ServiceControl.Stop(Name, TimeSpan.FromSeconds(30))) throw new TimeoutException("服务没有及时停下来，请稍后再试。");
        }
        var timer = Stopwatch.StartNew();
        while (Busy(updaterOnly: false))
        {
            if (timer.Elapsed >= TimeSpan.FromSeconds(30)) throw new TimeoutException("原来的服务或它启动的程序还在运行，请稍后再试。");
            Thread.Sleep(250);
        }
    }

    internal void Resume(bool mayStart, bool restoreConfiguration = false)
    {
        if (!Disabled) return;
        var state = ServiceControl.State(Name);
        if (!mayStart && WasRunning && state != ServiceControl.Running)
            throw new IOException("服务还没有恢复：数据目录尚未核对，请重新运行安装程序。");
        if (restoreConfiguration)
        {
            using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{Name}", writable: true)
                ?? throw new IOException("原来的服务登记找不到了");
            if (_environment is null) key.DeleteValue("Environment", throwOnMissingValue: false);
            else key.SetValue("Environment", _environment, RegistryValueKind.MultiString);
        }
        ServiceControl.SetStartType(Name, _start, restoreConfiguration ? Image : null);
        if (mayStart && WasRunning && state == ServiceControl.Stopped) ServiceControl.Start(Name);
    }

    // 通过系统进程清单也能看到旧版本启动的工作进程、界面、探测和换版本进程。
    // 从「设置 → 应用」卸载时，未提权的父进程仍在等待退出码，不能把它也当成服务子进程。
    private static bool Busy(bool updaterOnly)
    {
        var locatorType = Type.GetTypeFromProgID("WbemScripting.SWbemLocator", throwOnError: true)!;
        dynamic locator = Activator.CreateInstance(locatorType)!;
        dynamic wmi = locator.ConnectServer(".", @"root\cimv2");
        wmi.Security_.Privileges.AddAsString("SeDebugPrivilege", true);
        foreach (dynamic process in wmi.ExecQuery("SELECT ExecutablePath,CommandLine,ProcessId FROM Win32_Process WHERE Name LIKE 'PrivateChat.Agent%'"))
        {
            if ((uint)process.ProcessId == Environment.ProcessId) continue;
            string? exe = process.ExecutablePath;
            if (exe is null) throw new IOException("有远程协助进程的状态查不到，请稍后再试。");
            if (!string.Equals(Path.GetDirectoryName(exe), ServicePaths.ProgramDir, StringComparison.OrdinalIgnoreCase)) continue;
            string args = process.CommandLine ?? throw new IOException("查不到已安装程序的启动方式。");
            var mode = Regex.Match(args, """^\s*(?:"[^"]*"|\S+)\s+(--[\w-]+)""").Groups[1].Value;
            if (updaterOnly ? mode == "--apply-update" : mode is not ("--install" or "--uninstall" or "--configure")) return true;
        }
        return false;
    }
}
