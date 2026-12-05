using PrivateChat.Agent.Platform;
using PrivateChat.Agent.Session;
using PrivateChat.Agent.Telemetry;

namespace PrivateChat.Agent.Service;

/// <summary>
/// 服务（PrivateChat.Agent.exe --service，SCM 起的，LocalSystem，会话 0）：就是普通模式的 <see cref="AgentService"/>，换掉几样（<see cref="AgentHooks"/>）：
/// 界面交给控制台会话里的界面进程（<see cref="HelperBridgeUi"/> + <see cref="HelperSupervisor"/>），远程在 SYSTEM 工作进程里跑（<see cref="WorkerSessionHost"/>），
/// 硬件探测在控制台会话里做、显示器用界面进程报的，新版本交给 --apply-update 换（<see cref="ServiceUpdate"/>）。
/// </summary>
internal static class AgentServiceHost
{
    /// <summary>
    /// 开发 / 自动化测试时用的跑法（--service-dev，和 --headless 一样的参数：--server、--data-dir、--name、--consent、--source pattern、--dry-input）：
    /// 不经 SCM、不装服务，同样的服务流程和子进程，只是子进程都以当前用户普通地起（<see cref="SessionLauncher.CurrentUserOnly"/>）、继承标准输出，
    /// 界面进程用无界面的 HeadlessUi（设备码、状态写到数据目录，同意由 --consent 决定）。只在 PRIVATECHAT_AGENT_TEST=1 时能用。
    /// 另外只有这里有的：--test-elevated right（TestElevated）= 主显示器的右半边当作管理员权限的窗口，测服务模式挡键鼠的规矩；
    /// --test-desktop 文件（TestDesktop）= 假的输入桌面（工作进程每次都读这个 JSON 文件，见 FileDesktopProbe），测锁屏、UAC 时的暂停。
    /// </summary>
    public sealed record DevOptions(string DataDir, string Server, string Name, string Consent, bool UsePattern, string? DryInputPath, string? TestElevated = null,
        string? TestDesktop = null, PrivateChat.Contracts.Remote.SecureDesktopLevel Ceiling = SecureDesktopSettings.Default, int HoldFreshMs = 0, bool BusyPattern = false,
        HandoverEndpoint? Handover = null, bool Fixture = false);

    public static int Run()
    {
        // 日志文件要等安装记录处理完（可能要恢复数据目录）才打开：之前的先攒着，出错退出时连同原因写进事件日志
        AgentLog.HoldUntilInit();
        ServiceHost.Crashed = ex => EventLogWriter.Write(BootText($"PrivateChat 远程协助服务出错退出：{ex.Message}"), EventLogWriter.Error);
        return ServiceHost.Run(ServicePaths.ServiceName, (changes, ct) =>
            RunCore(ServicePaths.DataDir, ServicePaths.LogDir, Environment.MachineName, dev: null, changes, ct));
    }

    /// <summary>事件日志里的说明：日志文件还没打开时，把之前攒下的几行也附上（service.log 里看不到它们）。</summary>
    private static string BootText(string summary) => AgentLog.FileOpen ? $"{summary}{Environment.NewLine}详细情况在 {Path.Combine(ServicePaths.LogDir, "service.log")}。"
        : $"{summary}{Environment.NewLine}这时 service.log 还没打开，之前的记录：{Environment.NewLine}{AgentLog.EarlyText()}";

#if DEBUG
    public static int RunDev(DevOptions dev)
    {
        if (!SessionWorker.TestSeamsAllowed()) return InstallerExit.Usage;
        if (dev.Handover is not null && SessionWorker.TestSeamsAllowed()
            && Environment.GetEnvironmentVariable("PRIVATECHAT_AGENT_TEST_SWITCH_FAIL") == "before-payload") return InstallerExit.HandoverFailed;
        SessionLauncher.CurrentUserOnly = true;
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        AgentLog.Init(dev.DataDir, console: true, fileName: "service.log");
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };
        var changes = System.Threading.Channels.Channel.CreateUnbounded<ServiceHost.SessionChange>();
        try
        {
            return RunCore(dev.DataDir, dev.DataDir, dev.Name, dev, changes.Reader, cts.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            return 0;
        }
    }

#endif

    private static async Task<int> RunCore(string dataDir, string logDir, string name, DevOptions? dev,
        System.Threading.Channels.ChannelReader<ServiceHost.SessionChange> changes, CancellationToken ct)
    {
        {
            if (await HandoverImport.BeforeStartAsync(dev, dataDir, ct) is { } exit)
            {
                // 按安装记录这次不接着跑（上次安装、卸载没做完，或者交接没成）：日志文件没打开，原因写进事件日志
                if (dev is null)
                    EventLogWriter.Write(BootText($"PrivateChat 远程协助服务这次没有接着运行（{InstallerExit.Message(exit)}，退出码 {exit}）。" +
                        "多半是上次安装或卸载没有做完：请以管理员身份重新运行一次安装程序或卸载。"), exit == InstallerExit.Ok ? EventLogWriter.Information : EventLogWriter.Warning);
                return exit;
            }
            if (dev is null) AgentLog.Init(logDir, console: false, fileName: "service.log");
            AgentLog.Info($"PrivateChat Agent {AgentService.Version} 服务启动{(dev is null ? "" : "（开发模式，不是真的服务）")}，数据目录 {dataDir}");
            // 改之前登记的版本：下面看这次是不是刚升级上来
            var previousVersion = dev is null ? Installer.RecordVersion(AgentService.Version, Environment.ProcessPath!) : null;
            if (dev is null) ServiceFixups.Apply();
            var settings = new SecureDesktopSettings(dev);
            var bridge = new HelperBridgeUi { DataDir = dataDir };
            // 开发模式：服务看锁屏也按工作进程看的那份假的（测试文件，或者只用测试画面时一律没锁），不看开发用的电脑自己锁没锁
            if (dev is not null) SessionLockNotice.LockFlag = ConsoleState.For(dev.TestDesktop, dev.UsePattern).LockState;
            var helpers = new HelperSupervisor(bridge, dev is null ? [] : ["--headless-ui", dataDir, "--consent", dev.Consent]);
            AgentService? agent = null;
            var telemetry = new TelemetryEnvironment(
                output => SessionProbeProcess.Start(output, ServicePaths.SystemChildEnvironment()),
                ConsoleLocked,
                () => HardwareInfo.Fingerprint(bridge.Screens.Select(s => (s.DeviceName ?? "", s.IsPrimary))));
            var hooks = new AgentHooks(
                LocalCeiling: settings.Read,
                Features: () => WorkerSessionHost.SasAvailable() ? ["sas"] : [],
                SessionFactory: (request, server) => new WorkerSessionHost(request,
                    () => new WorkerStart(request, server, agent!.ValidatedOutputs(), agent.ValidatedEncoders(), dev?.UsePattern ?? false, dev?.BusyPattern ?? false, dev?.DryInputPath, dev?.TestElevated,
                        TestDesktopPath: dev?.TestDesktop, TestHoldFreshMs: dev?.HoldFreshMs ?? 0, Owner: dev is null ? InstallTransaction.OwnerForService() : null, Approved: agent.SessionLogin),
                    bridge, logDir, SecureDesktopGrant.ForSession(request, settings.Read()) with { CanSendSas = WorkerSessionHost.SasAvailable() },
                    agent!.SessionConsole, login => agent.AskNewLoginAsync(request, login),
                    // 别的账户登录在电脑前时先问（服务自己也看着：问着的时候一帧都不批）；开发模式和工作进程一样不看
                    owner: dev is null ? InstallTransaction.OwnerForService() : null, approvedLogin: agent.SessionLogin, consoleIdentity: Identity),
                Telemetry: telemetry,
                Screens: () => bridge.Screens,
                ApplyUpdate: ServiceUpdate.Begin,
                DeviceChanged: ServiceDeviceMarker.Publisher(dev is not null),
                AskBeforeActive: login => SwitchDecision.AskBeforeActive(dev is null ? InstallTransaction.OwnerForService() : agent!.OwnerSid, login?.Sid),
                ConsoleIdentity: Identity,
                RecordConnection: (config, server, accepted) => HandoverImport.RecordConnection(config, server, dev, accepted));
            ConsoleLogin Identity(uint session)
            {
#if DEBUG
                if (dev is not null && SessionWorker.TestSeamsAllowed())
                    return new(Environment.GetEnvironmentVariable("PRIVATECHAT_AGENT_TEST_CONSOLE_SID") ?? agent!.OwnerSid, DateTime.UnixEpoch);
#endif
                return new(ConsoleSession.UserSid(session), ConsoleSession.Info(session).LogonTime);
            }
            agent = new AgentService(new AgentOptions(dataDir, name, UsePattern: false, DryInputPath: null, Headless: true), bridge, hooks);
            bridge.SecureDesktopChanged(settings.Read());
            bridge.DisplayChanged += agent.DisplayChanged;
            // 托盘"检查更新…"：人点了就是要升级，不再确认；推迟的规矩（正在远程等）和签名核对照旧
            bridge.CheckUpdate = (progress, ct) => agent.CheckForUpdateAsync((_, _, _) => Task.FromResult(true), ct, progress);
            // 开发模式没有安装程序：没设置过就直接用 --server（像 --headless 那样）
            if (dev is { Server.Length: > 0 } && !AgentConfig.Load(dataDir).HasServer) _ = bridge.AdminSetup(dev.Server);
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            agent.RestartRequested += stop.Cancel; // 新版本由 --apply-update 换上、重启服务：这个进程结束
            // --apply-update 刚把这个版本换上（换回旧版本的不算）：界面进程连上后告诉电脑前的人"已更新到 X"（记在 bridge 里，连上时补发）
            if (ServiceRestartNotice.JustUpdated(ServiceUpdate.SignalReady(), previousVersion, AgentService.Version))
            {
                AgentLog.Info($"刚从 {previousVersion} 升级到 {AgentService.Version}，界面进程连上后告诉电脑前的人");
                bridge.ShowUpdate(new UpdateDisplay(AgentService.Version, UpdateDisplayStage.Done));
            }
            agent.NotifyDeviceChanged(agent.PairedDeviceId);
            var run = agent.RunAsync(stop.Token);
            // 界面进程最后才停：结束远程时还要它锁屏、留话
            using var helperStop = new CancellationTokenSource();
            var ui = helpers.RunAsync(changes, helperStop.Token);
            _ = RelockAtStart.RunAsync(bridge, dataDir, dev?.TestDesktop, dev?.UsePattern ?? false, stop.Token);
            var admin = dev is null ? new AdminPipe(bridge, () => bridge.State, settings, agent.LocalCeilingChangedAsync).RunAsync(stop.Token) : Task.CompletedTask;
            try
            {
                await run;
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            await stop.CancelAsync();
            // 服务停止（SCM 停、升级）时正在跑的远程也走完收尾（锁回去、留话），再停界面进程
            await agent.ShutdownSessionAsync();
            await helperStop.CancelAsync();
            try { await Task.WhenAll(ui, admin); }
            catch (OperationCanceledException) { }
            AgentLog.Info("服务停止");
            return 0;
        }
    }

    /// <summary>控制台会话锁着屏、或者在安全桌面上（服务自己在会话 0，看的是控制台会话的锁屏标志）。</summary>
    private static bool ConsoleLocked()
    {
        var session = ConsoleSession.ActiveId();
        return session == ConsoleSession.None || ConsoleSession.Lock(session) != ConsoleSession.LockState.Unlocked;
    }
}
