using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using PrivateChat.Agent.Platform;

namespace PrivateChat.Agent.Service;

/// <summary>
/// 服务的自动升级：服务自己没法在运行中换掉自己的 exe 再"重启自己"，所以交给一个小进程：
/// 1. 服务下载、核对好新版本（服务数据目录里的 update，只有 SYSTEM 和管理员能写），起 --apply-update（会话 0、SYSTEM、不在任何作业里），然后自己退出；
/// 2. --apply-update 等服务进程退出 → 把 Program Files 里的 exe 改名成 .old、新的放进去 → 启动服务 → 等新服务报"起来了"（<see cref="ServicePaths.ReadyEvent"/>），最多 60 秒；
/// 3. 新服务起不来：停掉它、换回旧的、再启动，并记下这个版本失败过（update-failed.json），6 小时内不再试它。
/// --apply-update 用的是旧版本的 exe（它自己就是 .old 那个文件）：新版本坏了也换得回来。
/// </summary>
internal static class ServiceUpdate
{
    private static readonly TimeSpan ReadyTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan SkipFailedFor = TimeSpan.FromHours(6);
    private static string FailedPath => Path.Combine(ServicePaths.DataDir, "update-failed.json");

    /// <summary>服务里：起 --apply-update，之后服务该退出了（AgentService 收到 Restarting）。这个版本最近换失败过就抛异常（过一会儿再说）。</summary>
    public static void Begin(string staged, string version, string fromVersion)
    {
        if (RecentlyFailed(version) is { } when)
            throw new InvalidOperationException($"新版本 {version} 在 {when:HH:mm} 换过一次没起来，{SkipFailedFor.TotalHours:0} 小时内不再试");
        CheckSigned(staged, version, fromVersion);
        var start = new ProcessStartInfo(ServicePaths.ProgramExe) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Environment.SystemDirectory };
        foreach (var arg in new[] { "--apply-update", staged, version, fromVersion, Environment.ProcessId.ToString() }) start.ArgumentList.Add(arg);
        foreach (var (name, value) in ServicePaths.SystemChildEnvironment()) start.Environment[name] = value;
        using var process = Process.Start(start) ?? throw new InvalidOperationException("换版本的进程起不来");
        AgentLog.Info($"新版本 {version} 交给换版本的进程 {process.Id}，服务退出");
    }

    /// <summary>
    /// 服务以 SYSTEM 运行，只装我们签过名的版本（<see cref="ReleaseSignature.VerifyUpdate"/>）：签名里的版本号要和清单的一样，而且比现在的新
    /// （服务器被人拿下也不能塞别的程序进来、也不能拿签过名的旧版本冒充新版本）。这里没有测试开关。
    /// </summary>
    private static void CheckSigned(string staged, string version, string fromVersion)
    {
        var signed = ReleaseSignature.VerifyUpdate(staged, version, fromVersion);
        AgentLog.Info($"新版本的发布签名有效：{signed}");
    }

    /// <summary>
    /// 新服务起来了：告诉在等的 --apply-update。返回有没有在等的（true = 这次启动就是 --apply-update 换好文件后起的；
    /// 换回旧版本时起的也是 true，要不要说"已更新"由 <see cref="ServiceRestartNotice"/> 再看版本）。
    /// </summary>
    public static bool SignalReady()
    {
        try
        {
            if (!EventWaitHandle.TryOpenExisting(ServicePaths.ReadyEvent, out var ready)) return false;
            using (ready) ready.Set();
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or WaitHandleCannotBeOpenedException or IOException)
        {
            AgentLog.Warn("更新使用的系统名称无法打开。");
            return false;
        }
    }

    /// <summary>--apply-update 新文件 新版本号 旧版本号 服务进程号。返回 0 = 换好了，1 = 换回了旧的。</summary>
    public static int Apply(string staged, string version, string fromVersion, int servicePid)
    {
        AgentLog.Init(ServicePaths.LogDir, console: false, fileName: "update.log");
        AgentLog.Info($"换版本：{fromVersion} → {version}");
        PreloadReferences();
        var target = ServicePaths.ProgramExe;
        var old = target + ".old";
        try
        {
            WaitForExit(servicePid, TimeSpan.FromSeconds(60));
            if (ServiceControl.State(ServicePaths.ServiceName) is { } state && state != ServiceControl.Stopped)
                ServiceControl.Stop(ServicePaths.ServiceName, TimeSpan.FromSeconds(30));
        }
        catch (Exception ex)
        {
            AgentLog.Error("等旧服务退出时出错", ex);
        }

        try
        {
            CheckSigned(staged, version, fromVersion);
        }
        catch (Exception ex)
        {
            AgentLog.Error("新版本没有有效的发布签名，不换", ex);
            TryStart();
            return 1;
        }
        using var ready = UpdateReadiness.Open(() =>
        {
            var acl = new System.Security.AccessControl.EventWaitHandleSecurity();
            acl.SetSecurityDescriptorSddlForm("O:SYG:SYD:P(A;;GA;;;SY)(A;;GA;;;BA)");
            var handle = EventWaitHandleAcl.Create(false, EventResetMode.ManualReset, ServicePaths.ReadyEvent, out var created, acl);
            return (handle, created);
        }, () => RecordFailure(version), TryStart, ex => AgentLog.Error("没能准备更新，重新启动原来的服务", ex));
        if (ready is null) return 1;
        try
        {
            if (File.Exists(old)) File.Delete(old);
        }
        catch (Exception)
        {
            old = $"{target}.{DateTime.Now.Ticks}.old";
        }
        try
        {
            File.Move(target, old); // 正在运行的 exe（就是这个进程自己）可以改名，不能覆盖
            // 拷过去，不是挪过去：挪过去的文件带着 update 目录的权限（只有 SYSTEM 和管理员能读），登录用户的界面进程就起不来——
            // .NET 单文件程序要读自己的 exe 才能解包，读不了就以 0x800080A0 退出（2026-11-26 在虚拟机里升级后托盘没了）。
            // 拷出来的是新文件，权限跟 Program Files 走，和安装时一样
            File.Copy(staged, target);
            try { File.Delete(staged); }
            catch (Exception) { }
        }
        catch (Exception ex)
        {
            AgentLog.Error("换文件失败，启动原来的服务", ex);
            try
            {
                if (File.Exists(old))
                {
                    if (File.Exists(target)) File.Delete(target); // 拷了一半的
                    File.Move(old, target);
                }
            }
            catch (Exception restore)
            {
                AgentLog.Error("换回原来的文件失败", restore);
            }
            TryStart();
            return 1;
        }

        var clock = Stopwatch.StartNew();
        var started = StartAndWait(ready);
        if (started == ReadyResult.Ready)
        {
            AgentLog.Info($"新版本 {version} 起来了（{clock.Elapsed.TotalSeconds:0.0} 秒）");
            try { File.Delete(FailedPath); }
            catch (Exception) { }
            return 0;
        }

        AgentLog.Warn(started switch
        {
            ReadyResult.Stopped => $"新版本 {version} 启动后 {clock.Elapsed.TotalSeconds:0.0} 秒就停了，没报起来，换回 {fromVersion}",
            ReadyResult.StartFailed => $"新版本 {version} 启动不了，换回 {fromVersion}",
            _ => $"新版本 {version} {ReadyTimeout.TotalSeconds:0} 秒没报起来，换回 {fromVersion}",
        });
        try
        {
            ServiceControl.Stop(ServicePaths.ServiceName, TimeSpan.FromSeconds(30));
            var bad = target + ".bad";
            if (File.Exists(bad)) File.Delete(bad);
            File.Move(target, bad);
            File.Move(old, target);
            RecordFailure(version);
        }
        catch (Exception ex)
        {
            AgentLog.Error("换回旧版本失败", ex);
        }
        TryStart();
        return 1;
    }

    private static void RecordFailure(string version)
    {
        using (var file = new FileStream(FailedPath + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(file, new FailedUpdate(version, DateTimeOffset.Now));
            file.Flush(true);
        }
        SafeDirectory.Replace(FailedPath + ".tmp", FailedPath);
    }

    private enum ReadyResult { Ready, Stopped, StartFailed, TimedOut }

    private static ReadyResult StartAndWait(EventWaitHandle ready)
    {
        try
        {
            ServiceControl.Start(ServicePaths.ServiceName);
        }
        catch (Exception ex)
        {
            AgentLog.Error("启动新服务失败", ex);
            return ReadyResult.StartFailed;
        }
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < ReadyTimeout)
        {
            if (ready.WaitOne(500)) return ReadyResult.Ready;
            if (ServiceControl.State(ServicePaths.ServiceName) is null or ServiceControl.Stopped) return ready.WaitOne(0) ? ReadyResult.Ready : ReadyResult.Stopped;
        }
        return ReadyResult.TimedOut;
    }

    /// <summary>
    /// 换版本的进程跑的就是马上要被改名成 .old 的那个 exe。单文件程序之后第一次用到的程序集要按原来的路径去读，改了名就找不到
    /// （0.8.12.2 在虚拟机里换回旧版本时就是这样：ServiceControl.Stop 要用的 System.Threading.Thread 装不进来，没换回去）。
    /// 所以改名之前先把 Agent 和 Agent.Core 直接引用的程序集都装进来。
    /// </summary>
    private static void PreloadReferences()
    {
        var references = typeof(ServiceUpdate).Assembly.GetReferencedAssemblies()
            .Concat(typeof(HandoverException).Assembly.GetReferencedAssemblies())
            .DistinctBy(name => name.FullName, StringComparer.OrdinalIgnoreCase);
        foreach (var name in references)
        {
            try { System.Reflection.Assembly.Load(name); }
            catch (Exception ex) { AgentLog.Warn($"预先装入 {name.Name} 失败：{ex.Message}"); }
        }
    }

    private static void TryStart()
    {
        try { ServiceControl.Start(ServicePaths.ServiceName); }
        catch (Exception ex) { AgentLog.Error("启动服务失败", ex); }
    }

    private static DateTimeOffset? RecentlyFailed(string version)
    {
        try
        {
            if (!File.Exists(FailedPath)) return null;
            var failed = FailedUpdate.Parse(File.ReadAllText(FailedPath));
            if (failed.Version != version) return null;
            var at = failed.At;
            return DateTimeOffset.Now - at < SkipFailedFor ? at : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static void WaitForExit(int pid, TimeSpan timeout)
    {
        var handle = Native.OpenProcess(Native.SYNCHRONIZE, false, (uint)pid);
        if (handle == IntPtr.Zero) return; // 已经没了
        try
        {
            Native.WaitForSingleObject(handle, (int)timeout.TotalMilliseconds);
        }
        finally
        {
            Native.CloseHandle(handle);
        }
    }

    private static class Native
    {
        public const uint SYNCHRONIZE = 0x00100000;

        [DllImport("kernel32.dll", SetLastError = true)] public static extern IntPtr OpenProcess(uint access, bool inherit, uint processId);
        [DllImport("kernel32.dll")] public static extern int WaitForSingleObject(IntPtr handle, int milliseconds);
        [DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr handle);
    }
}
