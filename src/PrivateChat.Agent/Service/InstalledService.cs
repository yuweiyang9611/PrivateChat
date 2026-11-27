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

    internal void Stop(Action? beforeDisable = null)
    {
        if (Busy(updaterOnly: true)) throw new IOException("服务正在自动更新，请等更新完成后再试。");
        if (Registered)
        {
            beforeDisable?.Invoke();
            ServiceControl.SetStartType(Name, 4); // SERVICE_DISABLED，挡住恢复重启和其他启动请求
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
        var locatorType = Type.GetTypeFromProgID("WbemScripting.SWbemLocator", throwOnError: true)!;
        dynamic locator = Activator.CreateInstance(locatorType)!;
        dynamic wmi = locator.ConnectServer(".", @"root\cimv2", null, null, null, null, 128);
        wmi.Security_.Privileges.AddAsString("SeDebugPrivilege", true);
        foreach (dynamic process in wmi.ExecQuery("SELECT ExecutablePath,CommandLine,ProcessId FROM Win32_Process WHERE Name LIKE 'PrivateChat.Agent%'"))
        {
            if ((uint)process.ProcessId == Environment.ProcessId) continue;
            // GetOwnerSid 是 WMI 实例方法；先看账号，普通用户启动的同名进程不参与等待。
            string? sid;
            try
            {
                dynamic owner = process.ExecMethod_("GetOwnerSid");
                sid = (uint)owner.ReturnValue == 0 ? (string?)owner.Sid : null;
            }
            catch (System.Runtime.InteropServices.COMException ex) when ((uint)ex.HResult == 0x80041002) { continue; }
            if (InstallProcessRules.Busy(sid, InstalledMode, updaterOnly)) return true;

            string? InstalledMode()
            {
                string? exe = process.ExecutablePath;
                if (exe is null) throw new IOException("有远程协助进程的状态查不到，请稍后再试。");
                if (!string.Equals(Path.GetDirectoryName(exe), ServicePaths.ProgramDir, StringComparison.OrdinalIgnoreCase)) return null;
                string args = process.CommandLine ?? throw new IOException("查不到已安装程序的启动方式。");
                return Regex.Match(args, """^\s*(?:"[^"]*"|\S+)\s+(--[\w-]+)""").Groups[1].Value;
            }
        }
        return false;
    }
}
