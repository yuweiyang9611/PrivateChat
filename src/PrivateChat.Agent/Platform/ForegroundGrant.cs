using System.ComponentModel;
using System.Runtime.InteropServices;

namespace PrivateChat.Agent.Platform;

/// <summary>
/// 让装好的服务在用户桌面上开的界面进程（--helper）能把设备码窗口放到最前面。
/// Windows 只让"拿着前台"的进程（刚被人点过的那个）换前台；界面进程是服务开的，没被人点过，
/// 自己 SetForegroundWindow 只会让任务栏按钮闪（2026-11-27 虚拟机第五轮：没提权装、首次运行装，设备码窗口都压在后面）。
/// 所以由拿着前台的那一方（刚点了「安装」的安装窗口、发起安装的程序）用 AllowSetForegroundWindow 把这个权利让给它：
/// 只让给这个会话里、跑的是装好的那份程序（Program Files 下）、由服务进程开的进程（<see cref="ForegroundGrantRules.Targets"/>），
/// 不用 ASFW_ANY，也不模拟键鼠、不挂别人的输入队列。
/// 让出的权利一有人按键或点鼠标就作废，所以电脑前的人在干别的时不会被抢走焦点。
/// </summary>
internal static class ForegroundGrant
{

    /// <summary>把换前台的权利让给装好的程序在这个会话里的进程。出什么错都只是记一笔（窗口在后面也不影响装好）。返回让了几个。</summary>
    internal static int GrantToInstalled(string programExe)
    {
        try
        {
            var self = Environment.ProcessId;
            // 进程号、父进程、会话、启动时间都从一份系统快照里拿：没提权的托盘打不开 SYSTEM 的服务进程，也要能看服务什么时候启动的
            var processes = ProcessList.Snapshot();
            if (processes.FirstOrDefault(p => p.Pid == self) is not { } me) return 0;
            var servicePid = ServiceControl.ProcessId(Service.ServicePaths.ServiceName);
            var serviceCreated = servicePid is { } pid ? processes.FirstOrDefault(p => p.Pid == pid)?.Created : null;
            if (serviceCreated is null)
            {
                AgentLog.Info("查不到服务进程，不让换前台的权利");
                return 0;
            }
            var prefix = Path.GetFileNameWithoutExtension(programExe);
            var candidates = processes.Where(p => p.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).Select(p =>
            {
                string? image = null;
                if (p.Session == me.Session && p.Parent == servicePid)
                    try { image = ProcessList.Inspect(p.Pid)?.Image; }
                    catch (Win32Exception) { }
                return new ForegroundGrantRules.Candidate(p.Pid, p.Session, image, p.Parent, p.Created);
            }).ToList();
            var granted = 0;
            foreach (var target in ForegroundGrantRules.Targets(candidates, me.Session, self, programExe, servicePid, serviceCreated))
                if (AllowSetForegroundWindow((uint)target)) granted++;
            return granted;
        }
        catch (Exception ex)
        {
            AgentLog.Warn($"没能让设备码窗口到前面（{ex.GetType().Name}：{ex.Message}）");
            return 0;
        }
    }

    internal static bool IsForeground(nint hwnd) => GetForegroundWindow() == hwnd;

    /// <summary>试着把窗口放到前台。没被让过权利时 Windows 不答应，只让任务栏按钮闪，不会抢走焦点。</summary>
    internal static bool TrySet(nint hwnd) => SetForegroundWindow(hwnd);

    [DllImport("user32.dll", SetLastError = true)] private static extern bool AllowSetForegroundWindow(uint processId);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
}
