using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32;
using PrivateChat.Agent.Platform;

namespace PrivateChat.Agent.Service;

/// <summary>
/// 装成系统服务 / 卸载 / 重新设置（都要管理员；没提权的话以管理员身份重新起自己，电脑前的人点一次 UAC）：
///   --install [配置串]   拷到 Program Files、核对发布签名、建好只有 SYSTEM 和管理员能动的数据目录、打开 Ctrl+Alt+Del 的策略、
///                        装服务并启动、经管理管道把配置串交给服务（之后托盘会弹设备码）、登记到"设置 → 应用"里
///   --uninstall          停掉删掉服务、还原策略、删掉程序和数据
///   --configure          重新输入配置串（托盘"重新设置"起的）
/// 安全上要注意的（见 docs/DESIGN.md"远程协助：UAC、锁屏"）：
/// - 先拷进 Program Files 再核对那一份的签名：从"下载"文件夹运行时，点 UAC 的工夫里同一个用户的程序可以把那个 exe 换掉；
/// - ProgramData 数据只从核对过的旧目录带入，新目录在创建时就设置权限；
/// - 原来的 SoftwareSASGeneration 记在 install.json 里，卸载时还原（原来没设就删掉）。
/// </summary>
internal static partial class Installer
{
    private const string Title = "PrivateChat 远程协助";
    internal const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PrivateChatAgent";
    private const string Name = ServicePaths.ServiceName;

    public static int Run(string[] args)
    {
        var what = What(args);
        // 每种模式（包括提权后的交接窗口、恢复、本机设置）出什么错都记下来、弹窗说明，不会一声不响地退出
        InstallerFailure.InstallLastResort(what);
        // 父进程等提权结果期间也保持文件打开，安装窗口打开后一直使用同一份内容。
        try
        {
            var path = Environment.ProcessPath!;
            var share = string.Equals(path, ServicePaths.ProgramExe, StringComparison.OrdinalIgnoreCase) ? FileShare.Read | FileShare.Delete : FileShare.Read;
            using var source = args[0] == "--install" ? new FileStream(path, FileMode.Open, FileAccess.Read, share) : null;
            return Run(args, source);
        }
        catch (Exception ex)
        {
            Ui.FrontMessage.Show($"{what}没有完成：{InstallerFailure.Report(what, ex)}", Title);
            return ex is HandoverException error ? error.Code : InstallerExit.Failed;
        }
    }

    private static string What(string[] args) => args switch
    {
        ["--install", ..] => "安装",
        ["--uninstall", ..] => "卸载",
        ["--configure", ..] => "重新设置",
        ["--secure-desktop", ..] => "保存本机设置",
        ["--recover-install", ..] => "恢复上次的安装",
        _ => "操作",
    };

    private static int Run(string[] args, FileStream? source)
    {
        var command = args[0];
        var elevated = ServiceControl.IsElevatedAdministrator();
        if (args is ["--recover-install", var attempt] && Guid.TryParseExact(attempt, "N", out var id))
        {
            if (!elevated) return InstallerExit.NotElevated;
            using (var self = WindowsIdentity.GetCurrent())
                if (!self.IsSystem) return RecoverOnRequest(id);
            // 开机时服务起的（退回首次安装、删掉新装的服务登记以后，见 DeleteRegistration）：没有人看，不弹窗
            using var guard = SafeDirectory.TransactionLock(Guid.Empty);
            ProductRegistry.ResetUnsafe(AgentLog.Info);
            if (InstallTransaction.Read() is { } abandoned && (abandoned.DeletionPending || abandoned is { Handover: true, Service.Registered: false }) &&
                abandoned.Id == id && InstallTransaction.Outcome(id) != InstallerExit.Ok) RecoverPrevious(AgentLog.Info);
            return ServiceControl.Registered(Name) ? InstallerExit.HandoverFailed : InstallerExit.Ok;
        }
        if (args is ["--install", "--handover", ..])
        {
            if (!elevated) return InstallerExit.NotElevated;
            if (args is not [_, _, var pipe, var pid] || HandoverEndpoint.Parse(pipe, pid) is not { } endpoint) return InstallerExit.Usage;
            ApplicationConfiguration.Initialize();
            using var form = new HandoverForm(source!, endpoint);
            Application.Run(form);
            return form.ExitCode;
        }
        if (command == "--install" && args.Length > 1)
        {
            string? devDirectory = null;
#if DEBUG
            if (args is [_, _, "--switch-dev", var dir] && SessionWorker.TestSeamsAllowed()) devDirectory = Path.GetFullPath(dir);
#endif
            if ((args.Length != 2 && devDirectory is null) || args[1].StartsWith("--", StringComparison.Ordinal)) return InstallerExit.Usage;
            if (!elevated || devDirectory is not null) return SwitchFromCli(args[1], devDirectory);
        }
        if (!elevated)
        {
            try
            {
                var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas" };
                foreach (var arg in args) start.ArgumentList.Add(arg);
                using var child = Process.Start(start);
                if (child is null) return InstallerExit.Failed;
                child.WaitForExit();
                return child.ExitCode;
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                Ui.FrontMessage.Show("要管理员同意才能继续。", Title);
                return InstallerExit.Cancelled;
            }
            catch (Exception ex)
            {
                Ui.FrontMessage.Show($"没能以管理员身份启动：{ex.Message}", Title);
                return InstallerExit.Failed;
            }
        }
        ApplicationConfiguration.Initialize();
        switch (command)
        {
            case "--install":
                using (var form = new InstallForm(source!, args.Length > 1 ? args[1] : null))
                {
                    Application.Run(form);
                    return form.ExitCode;
                }
            case "--uninstall":
                // 问话和结果都用看得见的框（虚拟机第七轮："已卸载。"每次都压在别的窗口后面，没人看见的出错框让卸载进程一直挂着）
                if (Ui.FrontMessage.Show("卸载后要再用，请双击原来下载的远程协助程序，在网页上重新输一次设备码。网页上会多一台新电脑，旧的那台可以移除。继续卸载吗？", Title, MessageBoxButtons.OKCancel,
                    defaultButton: MessageBoxDefaultButton.Button2) != DialogResult.OK) return InstallerExit.Cancelled; // 默认、Esc、× 都是"取消"（第八轮）
                try
                {
                    var result = Uninstall();
                    Ui.FrontMessage.Show(result, Title);
                    return InstallerExit.Ok;
                }
                catch (Exception ex)
                {
                    Ui.FrontMessage.Show($"卸载没有完成：{InstallerFailure.Report("卸载", ex)}", Title);
                    return ex is HandoverException error ? error.Code : InstallerExit.Failed;
                }
            case "--secure-desktop":
                using (var form = new SecureDesktopForm())
                {
                    Application.Run(form);
                    return InstallerExit.Ok;
                }
            case "--configure":
                RecoverExpiredPreflight();
                using (var form = new ConfigureForm())
                {
                    Application.Run(form);
                    return form.ExitCode;
                }
            default:
                return InstallerExit.Usage;
        }
    }

    /// <summary>
    /// 安装的全过程（在后台线程上跑），每一步 progress 一句。setup：配置串（null = 服务已经设置过的话不改）。
    /// 返回装完原来的配对是不是还在（<see cref="HandoverApproval.KeptAfterInstall"/>，安装窗口最后那句按它说）。
    /// </summary>
    private static async Task<bool> InstallAsync(FileStream source, string? setup, Action<string> progress, CancellationToken ct, InstallerHandover? handover = null, HandoverApproval? directApproval = null, InstallTransaction? reservation = null)
    {
        if (setup is not null && !AgentConfig.TryParseSetup(setup, out _, out _, out _))
            throw new InvalidOperationException("配置串或服务器地址不对，请从网页「添加电脑」里复制");

        using var installLock = reservation is null ? SafeDirectory.TransactionLock(Guid.Empty, wait: false) : null;
        if (reservation is null) RecoverPrevious(progress);
        var previous = reservation?.Service ?? InstalledService.Capture();
        if (setup is not null && directApproval is not null)
        {
            using var admin = WindowsIdentity.GetCurrent();
            if (!AgentConfig.TryParseSetup(setup, out var url, out var client, out var secret)) throw new HandoverException();
            var payload = new HandoverPayload(1, "setup", url, client ?? "", secret ?? "", null, null, admin.User!.Value).Validate();
            handover = new InstallerHandover(payload, Guid.NewGuid(), directApproval);
        }
        var journal = reservation ?? Capture(previous, handover?.Id ?? Guid.NewGuid(), handover is not null, uninstall: false);
        if (previous.Registered && string.Equals(previous.Image, InstalledService.Command, StringComparison.OrdinalIgnoreCase))
            InstallData.CheckRollbackRoot(ServicePaths.Root, journal.OriginalIdentity ?? throw new DirectoryUntrustedException());
        var pairing = journal.Previous?.Config ?? InstallData.ReadConfig(previous.Image);
        CheckDirectApproval(pairing);
        handover?.CheckApproval(pairing, previous.Registered);
        if (handover is not null && ImportRules.AlreadySaved(pairing, handover.Payload)
            && (!previous.WasRunning || !ImportRules.SameServer(pairing!.ServerUrl, handover.Payload.ServerUrl)))
        {
            InstallTransaction.Finish(journal.Id, InstallerExit.OtherDevice, handover.Payload);
            throw new HandoverException(InstallerExit.OtherDevice);
        }
        source.Position = 0;
        VerifyVersion(source);
        ct.ThrowIfCancellationRequested();
        journal.Begin(handover?.Payload, handover is not null && ImportRules.AlreadySaved(pairing, handover.Payload));
        try
        {
            if (journal.UnsafeProgram is not null && string.Equals(previous.Image, InstalledService.Command, StringComparison.OrdinalIgnoreCase))
                BackupUnsafeImage(journal);
            if (journal.UnsafeProgram is null) await StageProgram();
            if (previous.Registered) ServiceControl.Secure(Name);
            previous.Stop(() => { journal.StopAttempted = true; journal.Save(); });
            if (journal.UnsafeProgram is { } unsafeDir)
            {
                if (journal.UnsafeImageSaved)
                {
                    // 原程序目录暂时不在时，开机仍有签过名的旧程序和原配对可用。
                    journal.ChangingService = true;
                    journal.Save();
                    ServiceControl.SetStartType(Name, previous.Start, $"{SessionLauncher.Quote(journal.UnsafeBackup)} --service");
                }
                SafeDirectory.Park(unsafeDir, destination: journal.ProgramAside);
                progress($"旧程序目录的权限不安全，已保留在 {journal.ProgramAside}。");
                await StageProgram();
            }
            var root = ServicePaths.Root;
            if (SafeDirectory.Identity(root) != journal.OriginalIdentity) throw new DirectoryUntrustedException();
            journal.Previous = journal.OriginalIdentity is null ? null : InstallData.ReadPrevious(root, previous.Image, journal.OriginalIdentity);
            journal.Installation = journal.OriginalIdentity is null ? null : InstallData.ReadInstallation(previous.Image, root, journal.OriginalIdentity);
            CheckDirectApproval(journal.Previous?.Config);
            handover?.CheckApproval(journal.Previous?.Config, previous.Registered);
            InstallData.Prepare(journal.Stage, identity => { journal.StageIdentity = identity; journal.Save(); });
            var installation = journal.Installation;
            var sasKnown = installation?.SasKnown ?? (!previous.Registered && (journal.RawSas is null || journal.Sas.HasValue));
            InstallData.WriteRecords(journal.Stage, journal.Previous, installation is null ? journal.Sas : installation.Original, sasKnown, false);
            if (previous.Registered && journal.OriginalIdentity is { } original)
                InstallData.CopyLogs(root, original, journal.Stage);
            ct.ThrowIfCancellationRequested();
            var exe = ServicePaths.ProgramExe;
            if (File.Exists(exe))
            {
                using var input = File.Open(exe, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                using var backup = SafeDirectory.CreateFile(journal.Backup, SafeDirectory.LogFileSecurity);
                journal.OriginalImage = SafeDirectory.Identity(input.SafeFileHandle);
                input.CopyTo(backup);
                backup.Flush(true);
            }
            if (journal.OriginalImage is not null)
                journal.BackupImage = SafeDirectory.Identity(journal.Backup) ?? throw new DirectoryUntrustedException();
            journal.NewImage = SafeDirectory.Identity(journal.Copy) ?? throw new DirectoryUntrustedException();
            journal.ChangingImage = true;
            journal.Save();
            SafeDirectory.Replace(journal.Copy, exe);
            VerifyVersion(exe);
            if (previous.Registered)
            {
                // 换目录前，SCM 先指向认识恢复记录的版本。原生库也不能从正在换名的目录加载。
                journal.ChangingService = true;
                journal.Save();
                SetInstallRuntime();
                ServiceControl.SetStartType(Name, previous.Start, InstalledService.Command);
            }
            journal.Aside = journal.PlannedAside;
            journal.Save();
            var aside = InstallData.Swap(journal.Stage, journal.Aside!, progress);
            if (SafeDirectory.Identity(root) != journal.StageIdentity ||
                (aside is null ? journal.OriginalIdentity is not null : SafeDirectory.Identity(aside) != journal.OriginalIdentity))
                throw new DirectoryUntrustedException();
            journal.Parked = aside is not null;
            journal.MachineSettings = true;
            journal.Save();
            progress("登记应用，设置远程 Ctrl+Alt+Del……");
            SasPolicy.Write(SasPolicy.Allowing(journal.Sas));
            RegisterApp();
            ct.ThrowIfCancellationRequested();
            journal.ChangingService = true;
            journal.Save();
            if (!previous.Registered)
                ServiceControl.Create(Name, "PrivateChat 远程协助", InstalledService.Command, autoStart: false, "家人远程协助这台电脑（PrivateChat）。");
            ServiceControl.Secure(Name);
            SetInstallRuntime();
            ServiceControl.Configure(Name, InstalledService.Command, previous.Recovery ?? ServiceControl.DefaultRecovery);
            journal.PublishedForStart = true;
            journal.Save();
            progress("启动系统服务……");
            if (handover is not null)
            {
                await handover.StartAsync(previous.Recovery ?? ServiceControl.DefaultRecovery, ct);
            }
            else
            {
                ServiceControl.Start(Name);
                var wait = Stopwatch.StartNew();
                while (ServiceControl.ProcessId(Name) is null)
                {
                    if (ServiceControl.State(Name) is null or ServiceControl.Stopped || wait.Elapsed >= TimeSpan.FromSeconds(30))
                        throw new HandoverException(InstallerExit.ServiceStartFailed);
                    await Task.Delay(100, ct);
                }
                var peer = await AdminPipe.ConnectAsync(TimeSpan.FromSeconds(30), ct);
                await using var channel = peer.Channel;
                await peer.CallAsync("status", [], TimeSpan.FromSeconds(10), ct);
                InstallTransaction.Finish(journal.Id, InstallerExit.Ok);
            }
        }
        catch (Exception ex)
        {
            var failure = ex switch
            {
                HandoverException error => error.Code,
                ReleaseSignatureException => InstallerExit.Signature,
                DirectoryUntrustedException => InstallerExit.DirectoryUntrusted,
                TimeoutException or OperationCanceledException or EndOfStreamException when handover is not null => InstallerExit.HandoverFailed,
                _ => InstallerExit.Failed,
            };
            // 与服务的最后一次写入串行。超时只是没等到回执，不能撤销已经提交的事务。
            var code = AbortUnlessCommitted(journal, failure, ex is HandoverException { Refused: true });
            if (code != InstallerExit.Ok)
            {
                Rollback(journal, progress);
                throw;
            }
            handover?.Recovered();
        }
        FinishCommitted(journal, progress);
        if (journal.Previous is null && (previous.Registered || journal.Parked)) progress("旧设置的来源无法确认，请在网页上重新添加这台电脑。");
        progress("装好了。");
        return HandoverApproval.KeptAfterInstall(journal.Previous?.Config, previous.Registered, handover?.Payload);

        static void SetInstallRuntime() => ServiceControl.SetEnvironment(Name,
            new Dictionary<string, string> { ["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] =
                Path.Combine(Environment.SystemDirectory, @"config\systemprofile\AppData\Local\.net") });

        void CheckDirectApproval(AgentConfig? previousConfig)
        {
            if (setup is not null && directApproval?.Covers(DescribeSetup(setup, previousConfig, previous.Registered)) != true)
                throw new IOException("原有配对或服务器刚刚发生了变化，请重新确认。");
        }

        async Task StageProgram()
        {
            var dir = ServicePaths.ProgramDir;
            EnsureProgramFolder(Path.GetDirectoryName(dir)!);
            EnsureProgramFolder(dir);
            InitLog(dir);
            progress("核对安装程序……");
            using (var copy = SafeDirectory.CreateFile(journal.Copy, SafeDirectory.ProgramFileSecurity))
            {
                source.Position = 0;
                await source.CopyToAsync(copy, ct);
                copy.Flush(true);
            }
            VerifyVersion(journal.Copy);
        }
    }

    private static void VerifyVersion(string file)
    {
        using var stream = File.OpenRead(file);
        VerifyVersion(stream);
    }

    internal static void VerifyVersion(Stream file)
    {
#if DEBUG
        if (SessionWorker.TestSeamsAllowed() && Environment.GetEnvironmentVariable("PRIVATECHAT_AGENT_UNSIGNED_INSTALL") == "1") return;
#endif
        var signed = ReleaseSignature.Verify(file);
        if (signed.Version != AgentService.Version)
            throw new ReleaseSignatureException("安装文件的签名版本和正在运行的程序不同，请重新下载。");
    }

    private static string? UnsafeProgramFolder(string parent, string dir) => SafeDirectory.ProgramDirectory(parent) switch
    {
        false => parent,
        true when SafeDirectory.ProgramDirectory(dir) == false => dir,
        _ => null,
    };

    private static bool EnsureProgramFolder(string path)
    {
        if (SafeDirectory.ProgramDirectory(path) == true) return false;
        SafeDirectory.Create(path, programFolder: true);
        if (SafeDirectory.ProgramDirectory(path) != true) throw new IOException("Program Files 里的程序目录权限不对。");
        return true;
    }

    private static void RemoveIfEmpty(string path)
    {
        if (Directory.Exists(path) && !Directory.EnumerateFileSystemEntries(path).Any()) Directory.Delete(path);
    }

    private static void InitLog(string directory)
    {
        AgentLog.CloseFile();
        try
        {
            var path = Path.Combine(directory, "install.log");
            // 旧日志只改名，绝不以管理员身份往旧文件里追加。日志同样在创建时设好所有者和权限。
            if (File.Exists(path)) File.Move(path, path + ".old", overwrite: true);
            using (SafeDirectory.CreateFile(path, SafeDirectory.LogFileSecurity)) { }
            AgentLog.Init(directory, console: false, fileName: "install.log");
        }
        catch (Exception ex) { AgentLog.Warn($"安装日志没法写入：{ex.Message}"); }
    }

    private static void RegisterApp()
    {
        using (var key = Registry.LocalMachine.CreateSubKey(UninstallKey))
        {
            key.SetValue("DisplayName", "PrivateChat 远程协助");
            key.SetValue("DisplayVersion", AgentService.Version);
            key.SetValue("Publisher", "PrivateChat");
            key.SetValue("DisplayIcon", ServicePaths.ProgramExe);
            key.SetValue("InstallLocation", ServicePaths.ProgramDir);
            key.SetValue("UninstallString", $"{SessionLauncher.Quote(ServicePaths.ProgramExe)} --uninstall");
            key.SetValue("NoModify", 1, RegistryValueKind.DWord);
            key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            key.SetValue("EstimatedSize", (int)(new FileInfo(ServicePaths.ProgramExe).Length / 1024), RegistryValueKind.DWord);
        }

    }

    /// <summary>
    /// 服务每次启动时调：「设置 → 应用」里显示的版本号和大小跟上现在的程序（自动升级换了版本后，不然一直是安装时的版本）。
    /// 放在新版本的服务里做，不放在换版本的进程（旧版本的代码）里：2026-11-26 虚拟机里放在后者时没改成，原因没查清。出错只记日志。
    /// 返回改之前登记的版本（读不到是 null）：服务拿它判断这次是不是刚升级上来（见 <see cref="ServiceRestartNotice"/>）。
    /// </summary>
    public static string? RecordVersion(string version, string exe)
    {
        string? previous = null;
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(UninstallKey, writable: true);
            previous = key?.GetValue("DisplayVersion") as string;
            if (key is null || previous == version) return previous;
            key.SetValue("DisplayVersion", version);
            key.SetValue("EstimatedSize", (int)(new FileInfo(exe).Length / 1024), RegistryValueKind.DWord);
            AgentLog.Info($"「设置 → 应用」里的版本号改成了 {version}");
        }
        catch (Exception ex)
        {
            AgentLog.Warn($"「设置 → 应用」里的版本号没改成：{ex.Message}");
        }
        return previous;
    }

    private static string Uninstall()
    {
        using var installLock = SafeDirectory.TransactionLock(Guid.Empty, wait: false);
        // 卸载也记日志（程序目录可信时记在它里面的 install.log；卸干净时跟着删掉，没卸成就留着）
        if (SafeDirectory.ProgramDirectory(ServicePaths.ProgramDir) == true) InitLog(ServicePaths.ProgramDir);
        AgentLog.Info($"卸载 {AgentService.Version} 开始");
        var messages = new List<string>();
        if (RecoverPrevious(messages.Add)) return string.Join(Environment.NewLine, messages.Append("已卸载。"));
        var journal = Capture(InstalledService.Capture(), Guid.NewGuid(), false, uninstall: true);
        journal.Begin();
        try
        {
            journal.Service.Stop(() => { journal.StopAttempted = true; journal.Save(); });
            journal.Deleting = true;
            journal.Save();
            if (journal.Service.Registered) DeleteRegistration(journal);
        }
        catch
        {
            if (!journal.DeletionPending)
            {
                journal.Deleting = false;
                journal.Save();
                AbortUnlessCommitted(journal, InstallerExit.Failed);
                Rollback(journal, messages.Add);
                throw;
            }
            throw new HandoverException(InstallerExit.RollbackIncomplete);
        }
        FinishUninstall(journal, messages.Add);
        return string.Join(Environment.NewLine, messages.Append("已卸载。"));
    }

    private static bool IsProgramFile(string path)
    {
        var name = Path.GetFileName(path);
        var exe = Path.GetFileName(ServicePaths.ProgramExe);
        if (name == exe || name == exe + ".old" || name == exe + ".bad" || name is "install.log" or "install.log.old") return true;
        if (name.EndsWith(".tmp", StringComparison.Ordinal)) return Guid.TryParseExact(name[..^4], "N", out _);
        if (!name.StartsWith(exe + ".", StringComparison.Ordinal) || !name.EndsWith(".old", StringComparison.Ordinal)) return false;
        var suffix = name[(exe.Length + 1)..^4];
        return long.TryParse(suffix, out _) || Guid.TryParseExact(suffix, "N", out _);
    }

    private static bool DeleteOrDefer(string path)
    {
        try { File.Delete(path); return false; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!Native.MoveFileExW(path, null, Native.MOVEFILE_DELAY_UNTIL_REBOOT)) throw;
            return true;
        }
    }

    internal const string PerUserNotice = "这台电脑上按用户运行的远程协助会被关掉，装好后在网页上是一台新设备，要重新输设备码（原来那台可以移除）。"
        + "想沿用原来的设备，请点「取消」，改从那份程序的托盘菜单里选「装成系统服务…」。";

    /// <summary>
    /// 有没有按用户运行的远程协助在跑（不是 SYSTEM 的、也不是装服务、卸载这些命令起的）。查不出来就当没有（只是少一句提醒）。
    /// </summary>
    private static bool PerUserAgentRunning()
    {
        try
        {
            foreach (var entry in ProcessList.Named("PrivateChat.Agent"))
            {
                if (entry.Pid == Environment.ProcessId) continue;
                (string? Image, string? CommandLine, string? OwnerSid)? details;
                try { details = ProcessList.Inspect(entry.Pid); }
                catch (Win32Exception) { continue; }
                if (details is not { } process || process.OwnerSid is null || process.OwnerSid == SafeDirectoryRules.System) continue;
                var mode = System.Text.RegularExpressions.Regex.Match(process.CommandLine ?? "", @"^\s*(?:""[^""]*""|\S+)\s+(--[\w-]+)").Groups[1].Value;
                if (mode is "" or "--autostart") return true;
            }
        }
        catch (Exception ex) { AgentLog.Warn($"没能看有没有按用户运行的远程协助：{ex.Message}"); }
        return false;
    }

    /// <summary>
    /// 安装时会带进新数据目录的原配置（和开始安装时 Capture 读的是同一份：<see cref="InstallData.ReadPrevious"/>，没做完的那笔就用它记下的），
    /// 确认窗口按它说原来的配对会怎样。以前只读 config.json：install.json 读不出来时窗口说"配对留着"，装完却是新设备。
    /// </summary>
    private static AgentConfig? CarriedConfig(InstallTransaction? unfinished, InstalledService service) =>
        unfinished is not null ? unfinished.Previous?.Config : InstallData.ReadPrevious(ServicePaths.Root, service.Image)?.Config;

    private static HandoverApproval DescribeSetup(string setup, AgentConfig? previous, bool registered)
    {
        if (!AgentConfig.TryParseSetup(setup, out var url, out var id, out var secret))
            throw new InvalidDataException("配置串或服务器地址不对。");
        var request = new HandoverPayload(1, "setup", url, id ?? "", secret ?? "", null, null, null).Validate();
        return HandoverApproval.Describe(previous, request, registered);
    }

    private sealed class InstallForm : Form
    {
        private readonly TextBox _setup = new() { Width = 520 };
        private readonly TextBox _log = new() { Multiline = true, ReadOnly = true, Height = 150, Width = 520, ScrollBars = ScrollBars.Vertical };
        private readonly Button _install = new() { Text = "安装", AutoSize = true };
        private bool _installing;
        private bool _focusInstall;
        public int ExitCode { get; private set; } = InstallerExit.Cancelled;

        public InstallForm(FileStream source, string? setup)
        {
            Text = $"{Title} · 安装";
            Font = new Font("Microsoft YaHei UI", 10.5f);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Padding = new Padding(20);
            var column = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false };
            column.Controls.Add(new Label
            {
                AutoSize = true,
                MaximumSize = new Size(520, 0),
                Text = "把远程协助装成系统服务：开机还没登录也在线。默认允许家人处理弹出的管理员确认（UAC；点同意的远程要电脑前的人勾选），" +
                       "用 PIN 或免同意名单远程时锁屏上也能操作。以后可以在右下角托盘菜单里改。\r\n\r\n" +
                       "在 PrivateChat 网页上打开「设备」→「添加电脑」，复制配置串粘贴到下面（升级已经配对的系统服务时可以留空）：",
            });
            var endpoint = new Label { AutoSize = true, MaximumSize = new Size(520, 0) };
            var cancel = new Button { AutoSize = true, Text = "取消" };
            HandoverApproval? approved = null;
            // 这台电脑上已经有按用户运行的那一份在跑：直接装会把它关掉、在网页上变成一台新设备（老的命令行安装就是这样）。点"安装"之前说清楚
            var perUserRunning = PerUserAgentRunning();
            void Preview()
            {
                approved = null;
                _install.Enabled = true;
                _install.Text = "安装";
                _focusInstall = false;
                if (_setup.Text.Trim().Length == 0)
                {
                    // 不填配置串 = 只换程序：原来配好了对的说一句会留着；查不出来就和以前一样什么都不说
                    try
                    {
                        var installed = InstalledService.Capture();
                        var carried = CarriedConfig(InstallTransaction.Read(), installed);
                        endpoint.Text = HandoverApproval.UpgradeText(carried, installed.Registered);
                        // 已经装着服务：双击新版本时问过"要升级吗"开的就是这个窗口。按钮、说明按实际情况说：
                        // 比装好的新才叫"升级"、焦点才放在它上面（回车就装）；一样新是重新安装，更旧要明说是降级；查不到原来的配对要明说
                        if (installed.Registered)
                        {
                            var from = InstalledService.Version();
                            var newer = from is not null && UpdateManifest.IsNewer(AgentService.Version, from);
                            var older = from is not null && UpdateManifest.IsNewer(from, AgentService.Version);
                            var kept = HandoverApproval.KeptAfterInstall(carried, true, null);
                            _install.Text = newer ? "升级" : older ? "换成旧版本" : "重新安装";
                            var lines = new List<string> { $"现在装的版本：{from ?? "查不出来"}，这个程序：{AgentService.Version}。" };
                            if (older) lines.Add("注意：这个程序比装好的旧，装上就是降级。");
                            lines.Add(kept ? endpoint.Text : "注意：查不到原来的配对，装完可能要在网页上重新添加这台电脑。");
                            endpoint.Text = string.Join("\r\n", lines);
                            _focusInstall = newer && kept;
                        }
                    }
                    catch (Exception) { endpoint.Text = ""; }
                    return;
                }
                try
                {
                    var service = InstalledService.Capture();
                    var saved = CarriedConfig(InstallTransaction.Read(), service);
                    approved = DescribeSetup(_setup.Text.Trim(), saved, service.Registered);
                    var pairing = approved.PairingText(saved);
                    endpoint.Text = $"这台电脑将连接到：{approved.Address}" + (pairing.Length == 0 ? "" : "\r\n" + pairing)
                        + (perUserRunning ? "\r\n" + PerUserNotice : "");
                }
                catch (DirectoryUntrustedException ex) { endpoint.Text = ex.Message; _install.Enabled = false; }
                catch (Exception) { endpoint.Text = "无法核对配置串或现有配对。"; _install.Enabled = false; }
            }
            if (InstallTransaction.Read()?.RestoreBlocked == true) _log.AppendText(BlockedMessage + "\r\n");
            _setup.Text = setup ?? "";
            // 先填好再挂、再显式看一次：空着的框再设成空不会触发 TextChanged，已经提权、不带配置串打开时以前一句都不说（虚拟机第七轮）
            _setup.TextChanged += (_, _) => Preview();
            Preview();
            column.Controls.Add(_setup);
            column.Controls.Add(endpoint);
            column.Controls.Add(cancel);
            column.Controls.Add(_install);
            column.Controls.Add(_log);
            Controls.Add(column);
            CancelButton = cancel;
            cancel.Click += (_, _) => Close();
            // 比装好的新、原来的配对也查得到时，焦点放在"升级"上（问过一次了，回车就行）；别的情况还是先停在"取消"
            Shown += (_, _) => (_focusInstall ? _install : cancel).Focus();
            FormClosing += (_, e) => { if (_installing) e.Cancel = true; };
            _install.Click += async (_, _) =>
            {
                _install.Enabled = false;
                cancel.Enabled = false;
                _installing = true;
                _setup.Enabled = false;
                var text = _setup.Text.Trim();
                try
                {
                    var kept = await Task.Run(() => InstallAsync(source, text.Length == 0 ? null : text, line => BeginInvoke(() => _log.AppendText(line + "\r\n")), CancellationToken.None, directApproval: approved));
                    ExitCode = InstallerExit.Ok;
                    _log.AppendText($"\r\n{HandoverApproval.DoneText(kept)}\r\n");
                }
                catch (Exception ex)
                {
                    var reason = InstallerFailure.Report("安装", ex);
                    ExitCode = ex switch
                    {
                        HandoverException error => error.Code,
                        ReleaseSignatureException => InstallerExit.Signature,
                        DirectoryUntrustedException => InstallerExit.DirectoryUntrusted,
                        _ => InstallerExit.Failed,
                    };
                    _log.AppendText($"\r\n安装没有完成：{reason}\r\n");
                    cancel.Enabled = _setup.Enabled = true;
                    Preview();
                }
                finally { _installing = false; }
            };
        }
    }

    private sealed class ConfigureForm : Form
    {
        public int ExitCode { get; private set; } = InstallerExit.Cancelled;

        public ConfigureForm()
        {
            Text = $"{Title} · 重新设置";
            Font = new Font("Microsoft YaHei UI", 10.5f);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;
            Padding = new Padding(20);
            var column = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, AutoSize = true, WrapContents = false };
            var input = new TextBox { Width = 520 };
            var status = new Label { AutoSize = true, MaximumSize = new Size(520, 0) };
            var ok = new Button { Text = "确定", AutoSize = true };
            column.Controls.Add(new Label { AutoSize = true, MaximumSize = new Size(520, 0), Text = "在 PrivateChat 网页上打开「设备」→「添加电脑」，复制配置串粘贴到下面。如果托盘显示设备码，请到网页上输入。" });
            column.Controls.Add(input);
            column.Controls.Add(ok);
            column.Controls.Add(status);
            Controls.Add(column);
            AcceptButton = ok;
            var saving = false;
            FormClosing += (_, e) => { if (saving) e.Cancel = true; };
            ok.Click += async (_, _) =>
            {
                ok.Enabled = false;
                saving = true;
                try
                {
                    var text = input.Text.Trim();
                    if (!AgentConfig.TryParseSetup(text, out _, out _, out _)) throw new InvalidOperationException("配置串或服务器地址不对，请从网页「添加电脑」里复制");
                    var peer = await AdminPipe.ConnectAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
                    await using var channel = peer.Channel;
                    var reply = await peer.CallAsync("setup", new JsonObject { ["text"] = text }, TimeSpan.FromSeconds(30), CancellationToken.None);
                    if (reply["saved"]?.GetValue<bool>() != true) throw new IOException("服务收到了设置，但还没确认保存。");
                    ExitCode = InstallerExit.Ok;
                    status.Text = "好了。如果托盘显示设备码，请到网页上输入。这个窗口可以关了。";
                }
                catch (Exception ex)
                {
                    status.Text = $"没设置成：{InstallerFailure.Report("重新设置", ex)}";
                    ExitCode = ex is ReleaseSignatureException ? InstallerExit.Signature : InstallerExit.Failed;
                    ok.Enabled = true;
                }
                finally { saving = false; }
            };
        }
    }

    private static class Native
    {
        public const int MOVEFILE_DELAY_UNTIL_REBOOT = 0x4;

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] public static extern bool MoveFileExW(string existing, string? newName, int flags);
    }
}
