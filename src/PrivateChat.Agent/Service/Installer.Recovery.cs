using Microsoft.Win32;
using PrivateChat.Agent.Platform;

namespace PrivateChat.Agent.Service;

internal static partial class Installer
{
    private static InstallTransaction Capture(InstalledService service, Guid id, bool handover, bool uninstall)
    {
        var dir = ServicePaths.ProgramDir;
        var parent = Path.GetDirectoryName(dir)!;
        var unsafeProgram = UnsafeProgramFolder(parent, dir);
        using var apps = Registry.LocalMachine.OpenSubKey(UninstallKey);
        using var policy = Registry.LocalMachine.OpenSubKey(SasPolicy.KeyPath);
        var root = ServicePaths.Root;
        return new InstallTransaction
        {
            Id = id, PayloadDeadline = uninstall ? null : DateTimeOffset.UtcNow.AddMinutes(5), Service = service, Handover = handover, Uninstall = uninstall,
            OriginalServiceAccess = !uninstall && service.Registered ? ServiceControl.ReadAccess(Name) : null,
            Previous = InstallData.ReadPrevious(root, service.Image), Sas = SasPolicy.Read(),
            Apps = apps?.GetValueNames().ToDictionary(n => n, n => InstallTransaction.SavedValue.Read(apps, n)!),
            RawSas = InstallTransaction.SavedValue.Read(policy, SasPolicy.ValueName), Installation = InstallData.ReadInstallation(service.Image),
            RawCeiling = ServiceFixups.ReadCeiling(), HadEventSource = ServiceFixups.EventSourceExists(), FixupsCaptured = true,
            PlannedAside = $"{root}.{Guid.NewGuid():N}.untrusted",
            Stage = $"{root}.{Guid.NewGuid():N}.new", RecoveryStage = $"{root}.{Guid.NewGuid():N}.restore",
            RemovedImage = $"{ServicePaths.ProgramExe}.{Guid.NewGuid():N}.old",
            Backup = $"{ServicePaths.ProgramExe}.{id:N}.old", UnsafeBackup = $"{parent}.{id:N}.recovery.exe",
            Marker = ServiceDeviceMarker.Read(), Owner = InstallTransaction.ReadOwner(),
            UnsafeProgram = unsafeProgram, HadParent = Directory.Exists(parent), HadDirectory = Directory.Exists(dir),
            HadExe = unsafeProgram is null && File.Exists(ServicePaths.ProgramExe), OriginalIdentity = SafeDirectory.Identity(root),
        };
    }

    private static void BackupUnsafeImage(InstallTransaction journal)
    {
        // 原目录不可信，只从同一个文件句柄取字节。不穿过联接，不运行里面的东西。
        var agent = ServicePaths.ProgramDir;
        var parent = Path.GetDirectoryName(agent)!;
        using var programs = SafeDirectory.OpenRoot(Path.GetDirectoryName(parent)!);
        using var product = SafeDirectory.OpenChild(programs, Path.GetFileName(parent)) ?? throw new DirectoryUntrustedException();
        using var folder = SafeDirectory.OpenChild(product, Path.GetFileName(agent)) ?? throw new DirectoryUntrustedException();
        if (File.GetAttributes(product).HasFlag(FileAttributes.ReparsePoint) || File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint))
            throw new DirectoryUntrustedException();
        using var image = SafeDirectory.OpenChild(folder, Path.GetFileName(ServicePaths.ProgramExe)) ?? throw new DirectoryUntrustedException();
        if ((File.GetAttributes(image) & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0) throw new DirectoryUntrustedException();
        using var input = new FileStream(image, FileAccess.Read);
        using (var output = SafeDirectory.CreateFile(journal.UnsafeBackup, SafeDirectory.ProgramFileSecurity)) { input.CopyTo(output); output.Flush(true); }
        ReleaseSignature.Verify(journal.UnsafeBackup);
        journal.UnsafeImageSaved = true;
        journal.Save();
    }

    private static void RestoreUnsafeImage(InstallTransaction journal)
    {
        ReleaseSignature.Verify(journal.UnsafeBackup);
        var dir = ServicePaths.ProgramDir;
        EnsureProgramFolder(Path.GetDirectoryName(dir)!);
        EnsureProgramFolder(dir);
        File.Delete(journal.Copy);
        using (var input = File.OpenRead(journal.UnsafeBackup))
        using (var output = SafeDirectory.CreateFile(journal.Copy, SafeDirectory.ProgramFileSecurity)) { input.CopyTo(output); output.Flush(true); }
        SafeDirectory.Replace(journal.Copy, ServicePaths.ProgramExe);
    }

    private static int AbortUnlessCommitted(InstallTransaction journal, int code, bool refused = false) => InstallTransaction.Locked(journal.Id, () =>
    {
        if (!refused && InstallTransaction.Outcome(journal.Id) is { } outcome) return outcome;
        InstallTransaction.Finish(journal.Id, code);
        return code;
    });

    private static bool RecoverPrevious(Action<string> progress)
    {
        // 管理员要安装、卸载：注册表里那几项权限不对的先改好，别的账户能改的删掉重建（之后的记录才可信）
        ProductRegistry.ResetUnsafe(progress);
        if (InstallTransaction.Read() is not { } previous) { InstallTransaction.CompleteSetup(); return false; }
        if (previous.RestoreBlocked) progress(BlockedMessage);
        progress("正在处理上次没有结束的操作……");
        if (previous.Uninstall && (previous.Deleting || previous.DeletionPending))
        {
            DeleteRegistration(previous);
            FinishUninstall(previous, progress);
            return true;
        }
        else if (AbortUnlessCommitted(previous, InstallerExit.HandoverFailed) == InstallerExit.Ok) FinishCommitted(previous, progress);
        else Rollback(previous, progress);
        return false;
    }

    private const string BlockedMessage = "无法核对原来的数据文件夹。服务已停用，请重新运行安装程序恢复。";

    internal static void RecoverExpiredPreflight()
    {
        Guid? pending;
        try { pending = InstallTransaction.Current() is { } current && InstallTransaction.Expired(current) ? current : null; }
        catch (ProductRegistryException) { return; } // 之后的安装、卸载先把这几项修好（RecoverPrevious）
        if (pending is not { } id || !ServiceControl.IsElevatedAdministrator()) return;
        Microsoft.Win32.SafeHandles.SafeFileHandle guard;
        try { guard = SafeDirectory.TransactionLock(Guid.Empty, wait: false); }
        catch (IOException) { return; }
        using (guard)
        {
            if (InstallTransaction.Read() is { Uninstall: false, StopAttempted: false, ChangingService: false,
                ChangingImage: false, Aside: null } journal && journal.Id == id) RecoverPrevious(AgentLog.Info);
        }
    }

    private static bool RestoredTreeMatches(InstallTransaction journal) =>
        RecoveryRules.RestoredTree(SafeDirectory.Identity(ServicePaths.Root), journal.OriginalIdentity, journal.RestoredData);

    private static void DeleteRegistration(InstallTransaction j, bool boot = false)
    {
        ServiceControl.Delete(Name, () =>
        {
            j.DeletionPending = true;
            j.Save();
        }, wait: !boot);
        if (boot)
        {
            using var finisher = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!)
            {
                UseShellExecute = false, CreateNoWindow = true, ArgumentList = { "--recover-install", j.Id.ToString("N") }
            }) ?? throw new IOException("没能启动恢复程序。");
        }
    }

    internal static int? RecoverForBoot()
    {
        InstallTransaction? first;
        try
        {
            first = InstallTransaction.Read();
            if (first is null) InstallTransaction.CompleteSetup();
        }
        catch (Exception ex) when (ex is ProductRegistryException or System.Text.Json.JsonException or InvalidDataException
            or System.Security.SecurityException or UnauthorizedAccessException or NotSupportedException)
        {
            var text = $"读不了注册表里的安装记录（{ex.Message}）。这次启动不处理安装记录，照常运行；请管理员重新运行一次安装程序或卸载，把它修好。";
            AgentLog.Error(text);
            EventLogWriter.Write("PrivateChat 远程协助服务：" + text, EventLogWriter.Warning);
            return null;
        }
        if (first is null) return null;
        Microsoft.Win32.SafeHandles.SafeFileHandle guard;
        try { guard = SafeDirectory.TransactionLock(Guid.Empty, wait: false); }
        catch (IOException)
        {
            return RecoveryRules.CanBoot(first.RestoreBlocked, first.ReadyToResume && RestoredTreeMatches(first),
                first.PublishedForStart && first.StageIdentity is not null && SafeDirectory.Identity(ServicePaths.Root) == first.StageIdentity,
                first.Handover || first.Uninstall, InstallTransaction.Outcome(first.Id)) ? null : InstallerExit.HandoverFailed;
        }
        using (guard)
        {
            if (InstallTransaction.Read() is not { } journal) return null;
            if (journal.RestoreBlocked)
            {
                if (journal.Service.Registered) ServiceControl.SetStartType(Name, 4);
                return InstallerExit.Ok;
            }
            if (journal.Uninstall)
            {
                // 普通启动仍能打开服务登记，说明卸载停在向 Windows 提交删除之前。
                if (!journal.DeletionPending && !ServiceControl.MarkedForDeletion(Name))
                {
                    InstallTransaction.Clear();
                    return null;
                }
                DeleteRegistration(journal, boot: true);
                return InstallerExit.Ok;
            }
            if (InstallTransaction.Outcome(journal.Id) == InstallerExit.Ok)
            {
                if (SafeDirectory.Identity(ServicePaths.Root) != journal.StageIdentity || journal.StageIdentity is null) return InstallerExit.HandoverFailed;
                FinishCommitted(journal, AgentLog.Info);
                return null;
            }
            AbortUnlessCommitted(journal, InstallerExit.HandoverFailed);
            RestoreMachine(journal, AgentLog.Info, boot: true);
            return journal.Service.Registered && (journal.Service.WasRunning || !journal.StopAttempted) ? null : InstallerExit.Ok;
        }
    }

    private static void FinishCommitted(InstallTransaction journal, Action<string> progress)
    {
        if (!journal.Uninstall && journal.ChangingService)
        {
            if (journal.StageIdentity is null || SafeDirectory.Identity(ServicePaths.Root) != journal.StageIdentity)
                throw new DirectoryUntrustedException();
            ServiceControl.SetEnvironment(Name, new Dictionary<string, string> { ["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = ServicePaths.RuntimeDir });
        }
        if (journal.Aside is { } aside && (journal.Parked || Path.Exists(aside)))
        {
            try
            {
                if (journal.Previous?.Complete != true || journal.OriginalIdentity is null) throw new DirectoryUntrustedException();
                InstallData.Clear(aside, journal.OriginalIdentity);
            }
            catch (Exception) { progress($"有些旧文件无法清理，已保留在 {aside}。"); }
        }
        foreach (var file in new[] { journal.Backup, journal.UnsafeBackup })
        {
            try { if (File.Exists(file)) DeleteOrDefer(file); }
            catch (Exception) { progress($"设置已保存，旧程序副本保留在 {file}。"); }
        }
        InstallTransaction.Clear();
    }

    private static void Rollback(InstallTransaction journal, Action<string> progress)
    {
        try { RestoreMachine(journal, progress); }
        catch (Exception ex) when (ex is not HandoverException { Code: InstallerExit.RollbackIncomplete })
        {
            AgentLog.Error("恢复安装失败", ex);
            progress("没能恢复原来的设置，请重新运行安装程序。");
            throw new HandoverException(InstallerExit.RollbackIncomplete);
        }
    }

    private static void RestoreMachine(InstallTransaction journal, Action<string> progress, bool boot = false)
    {
        var old = journal.Service;
        if (journal.ReadyToResume && !journal.RestoreBlocked)
        {
            using var pinned = PinRestoredTree(journal, progress, boot);
            if (journal.ChangingService && old.Recovery is { } recovery)
            {
                old.RestoreEnvironment();
                ServiceControl.WriteRecovery(Name, recovery);
                if (journal.OriginalServiceAccess is { } previousAccess) ServiceControl.SetAccess(Name, previousAccess);
            }
            if (boot) ServiceControl.SetStartType(Name, old.Start, old.Image);
            else old.Resume();
            if (journal.UnsafeImageSaved && File.Exists(journal.UnsafeBackup)) DeleteOrDefer(journal.UnsafeBackup);
            InstallTransaction.CompleteRollback(journal.Id);
            return;
        }
        var ok = true;
        bool Try(Action action)
        {
            try { action(); return true; }
            catch (Exception ex)
            {
                ok = false;
                AgentLog.Error("恢复安装失败", ex);
                progress("没能恢复原来的设置，请重新运行安装程序。");
                return false;
            }
        }
        bool quiet = true;
        if (journal.DeletionPending || journal.ChangingService || journal.ChangingImage)
        {
            if (!boot && !journal.DeletionPending) quiet = Try(() =>
            {
                if (!ServiceControl.MarkedForDeletion(Name) && ServiceControl.Registered(Name)) InstalledService.Capture().Stop();
            });
            if (!old.Registered && quiet)
            {
                DeleteRegistration(journal, boot);
                if (boot) return; // 等服务进程退出，由恢复程序确认登记消失后继续。
            }
        }
        if (journal.MachineSettings)
        {
            Try(() =>
            {
                using var policy = Registry.LocalMachine.CreateSubKey(SasPolicy.KeyPath);
                if (journal.RawSas is { } raw) policy.SetValue(SasPolicy.ValueName, raw.Decode(), raw.Kind);
                else policy.DeleteValue(SasPolicy.ValueName, false);
                policy.Flush();
            });
            // 新的服务第一次启动时写了本机上限和事件日志来源（ServiceFixups）：服务停下之后放回动手之前的样子
            if (journal.FixupsCaptured && !journal.RestoredFixups && quiet) Try(() =>
            {
                ServiceFixups.Restore(journal.RawCeiling, journal.HadEventSource);
                journal.RestoredFixups = true;
                journal.Save();
            });
            if (!journal.RestoredApps && quiet) Try(() =>
            {
                RestoreApps(journal.Apps);
                journal.RestoredApps = true;
                journal.Save();
            });
        }
        bool imageReady = true, dataReady = true;
        var dir = ServicePaths.ProgramDir;
        var parent = Path.GetDirectoryName(dir)!;
        if (quiet)
        {
            var restoredIdentity = journal.RestoredData ?? journal.OriginalIdentity;
            if (journal.RestoredData is { } restored)
            {
                dataReady = Try(() =>
                {
                    if (SafeDirectory.Identity(ServicePaths.Root) != restored) throw new DirectoryUntrustedException();
                });
            }
            else if (journal.Aside is not null) dataReady = Try(() => restoredIdentity = RestoreData(journal, progress));
            if (!dataReady) throw BlockRestore(journal, progress, boot);
            journal.RestoreBlocked = false;
            if (journal.ChangingService && journal.RestoredData is null)
            {
                InstallTransaction.WriteOwner(journal.Owner);
                var verified = journal.Previous?.Config;
                ServiceDeviceMarker.Publish(verified is { DeviceTokenProtected.Length: > 0 } && verified.DeviceId == journal.Marker ? journal.Marker : null);
                // 旧版可能在下一条指令前开机。此后只收尾，不再写已经恢复的配对。
                journal.RestoredData = restoredIdentity;
                journal.Save();
            }
            if (old.Registered && journal.ChangingService)
            {
                old.RestoreEnvironment();
                if (old.Recovery is { } recovery) ServiceControl.WriteRecovery(Name, recovery);
            }
            if (journal.OriginalServiceAccess is { } access) ServiceControl.SetAccess(Name, access);
            if (!ok)
            {
                InstallTransaction.Finish(journal.Id, InstallerExit.RollbackIncomplete);
                throw new HandoverException(InstallerExit.RollbackIncomplete);
            }
            // 放回 0.8.13 的 exe 是最后的发布点：此时配对、归属、服务恢复动作和公开事务均已收尾。
            // 若在改名前断电，新版仍能凭私有记录恢复；改名后旧版不必认得这份记录。
            using var pinned = old.Registered && journal.StopAttempted ? PinRestoredTree(journal, progress, boot) : null;
            if (old.Registered && journal.ChangingImage) InstallTransaction.ClosePending();
            var runningNewImage = boot && old.Registered && journal.NewImage is not null &&
                SafeDirectory.Identity(ServicePaths.ProgramExe) == journal.NewImage;
            if (!runningNewImage && journal.UnsafeImageSaved && Path.Exists(journal.ProgramAside))
            {
                if (!journal.UnsafeImageRestored) imageReady = Try(() =>
                {
                    RestoreUnsafeImage(journal);
                    journal.UnsafeImageRestored = true;
                    journal.Save();
                });
            }
            else if (!runningNewImage && journal.ChangingImage)
                imageReady = Try(() =>
                {
                    if (UnsafeProgramFolder(parent, dir) is not null) throw new DirectoryUntrustedException();
                    var exe = ServicePaths.ProgramExe;
                    var current = SafeDirectory.Identity(exe);
                    switch (RecoveryRules.Image(current, journal.OriginalImage, journal.NewImage, journal.BackupImage,
                        File.Exists(journal.Backup), journal.HadExe))
                    {
                        case RestoreImage.VerifyCurrent:
                            ReleaseSignature.Verify(exe);
                            if (current == journal.BackupImage && current is not null) SafeDirectory.RestoreProgramAccess(exe, current);
                            break;
                        case RestoreImage.RestoreBackup:
                            if (journal.BackupImage is not null && SafeDirectory.Identity(journal.Backup) != journal.BackupImage)
                                throw new DirectoryUntrustedException();
                            ReleaseSignature.Verify(journal.Backup);
                            if (journal.BackupImage is { } restored) SafeDirectory.RestoreProgramAccess(journal.Backup, restored);
                            SafeDirectory.Replace(journal.Backup, exe);
                            break;
                        case RestoreImage.RemoveNew:
                            File.Move(exe, journal.RemovedImage);
                            break;
                        case RestoreImage.Reject:
                            throw new IOException("无法核对原来的程序副本。");
                    }
                });
        }
        if (journal.MachineSettings && !quiet)
        {
            // 仍在停止的服务可能再写一次应用版本，保留日志以便下次重做。
            progress("服务还在停止，待下次运行时继续恢复。");
        }
        // 已停用服务且程序文件安全时，程序和数据分别还原。任何一个失败都保留日志。
        if (quiet && Directory.Exists(dir) && UnsafeProgramFolder(parent, dir) is null)
        {
            Try(() => File.Delete(journal.Copy));
            if (File.Exists(journal.RemovedImage)) Try(() => DeleteOrDefer(journal.RemovedImage));
            if (!journal.HadDirectory && Directory.Exists(dir))
                Try(() => { AgentLog.CloseFile(); File.Delete(Path.Combine(dir, "install.log")); RemoveIfEmpty(dir); });
        }
        if (quiet && !journal.HadParent) Try(() => { if (SafeDirectory.ProgramDirectory(parent) == true) RemoveIfEmpty(parent); });
        Try(() =>
        {
            if (quiet && dataReady && journal.StageIdentity is { } staged && SafeDirectory.Identity(journal.Stage) == staged) InstallData.Discard(journal.Stage, staged, progress);
            else if (Path.Exists(journal.Stage)) progress($"未确认的临时目录保留在 {journal.Stage}。");
        });
        if (ok && File.Exists(journal.Backup)) Try(() => File.Delete(journal.Backup));
        if (ok && old.Registered && journal.StopAttempted && quiet && imageReady && dataReady)
        {
            using var pinned = PinRestoredTree(journal, progress, boot);
            Try(() =>
            {
                journal.ReadyToResume = true;
                journal.Save();
                if (boot) ServiceControl.SetStartType(Name, old.Start, old.Image);
                else old.Resume();
            });
        }
        if (ok && File.Exists(journal.UnsafeBackup)) Try(() => DeleteOrDefer(journal.UnsafeBackup));
        if (!ok)
        {
            InstallTransaction.Finish(journal.Id, InstallerExit.RollbackIncomplete);
            throw new HandoverException(InstallerExit.RollbackIncomplete);
        }
        using var bootTree = boot && old.Registered ? PinRestoredTree(journal, progress, boot) : null;
        if (journal.Aside is { } aside && Path.Exists(aside)) progress($"上次的旧文件保留在 {aside}。");
        InstallTransaction.CompleteRollback(journal.Id);
    }

    private static HandoverException BlockRestore(InstallTransaction j, Action<string> progress, bool boot)
    {
        j.RestoreBlocked = true;
        j.Save();
        InstallTransaction.Finish(j.Id, InstallerExit.RollbackIncomplete);
        if (j.Service.Registered)
        {
            ServiceControl.SetStartType(Name, 4);
            if (!boot && !ServiceControl.Stop(Name, TimeSpan.FromSeconds(30))) progress("服务还没有停下来。");
        }
        progress(BlockedMessage);
        return new HandoverException(InstallerExit.RollbackIncomplete);
    }

    private static Microsoft.Win32.SafeHandles.SafeFileHandle PinRestoredTree(InstallTransaction j, Action<string> progress, bool boot)
    {
        Microsoft.Win32.SafeHandles.SafeFileHandle? pinned = null;
        try
        {
            pinned = SafeDirectory.OpenRoot(ServicePaths.Root);
            InstallData.CheckRollbackRoot(ServicePaths.Root, j.RestoredData ?? j.OriginalIdentity ?? throw new DirectoryUntrustedException());
            return pinned;
        }
        catch
        {
            pinned?.Dispose();
            throw BlockRestore(j, progress, boot);
        }
    }

    private static string? RestoreData(InstallTransaction j, Action<string> progress)
    {
        var root = ServicePaths.Root;
        var current = SafeDirectory.Identity(root);
        if (!j.Parked && (current is null || current != j.StageIdentity))
        {
            if (j.OriginalIdentity is not null && current == j.OriginalIdentity)
            {
                if (j.Service.Registered) InstallData.CheckRollbackRoot(root, j.OriginalIdentity);
                return j.OriginalIdentity;
            }
            if (j.OriginalIdentity is not null && j.Aside is { } original && SafeDirectory.Identity(original) == j.OriginalIdentity)
            {
                if (j.Service.Registered) InstallData.CheckRollbackRoot(original, j.OriginalIdentity);
                using var handle = SafeDirectory.OpenRoot(original, deleting: true);
                if (SafeDirectory.Identity(handle) != j.OriginalIdentity) throw new DirectoryUntrustedException();
                InstallData.Publish(original, progress, handle);
                return j.OriginalIdentity;
            }
        }
        if (!j.Parked && j.OriginalIdentity is not null && current != j.StageIdentity) throw new DirectoryUntrustedException();
        switch (RecoveryRules.Tree(j.Service.Registered, j.Parked || Path.Exists(j.Aside), current, j.OriginalIdentity, j.StageIdentity, j.RecoveryIdentity))
        {
            case RestoreTree.Original:
            case RestoreTree.LeaveAlone:
                return j.OriginalIdentity;
            case RestoreTree.RemovePublished:
                InstallData.Discard(root, current!, progress);
                return null;
            case RestoreTree.RewritePublished:
                SafeDirectory.Verify(root);
                SafeDirectory.Verify(Path.Combine(root, "Agent"));
                InstallData.WriteRecords(root, j.Previous, null, false, true, j.Installation);
                return current;
        }
        // 正式名字可能已经被抢。只用停止服务时核对过的记录，另外建树，从不从正式名字沿用内容。
        if (j.RecoveryIdentity is null || SafeDirectory.Identity(j.RecoveryStage) != j.RecoveryIdentity)
        {
            if (Path.Exists(j.RecoveryStage)) progress($"未完成的目录已保留在 {SafeDirectory.Park(j.RecoveryStage)}。");
            InstallData.Prepare(j.RecoveryStage, identity => { j.RecoveryIdentity = identity; j.Save(); });
        }
        InstallData.CompleteStage(j.RecoveryStage);
        InstallData.WriteRecords(j.RecoveryStage, j.Previous, null, false, true, j.Installation);
        InstallData.Publish(j.RecoveryStage, progress);
        return j.RecoveryIdentity;
    }

    private static void RestoreApps(Dictionary<string, InstallTransaction.SavedValue>? values)
    {
        if (values is null) { Registry.LocalMachine.DeleteSubKeyTree(UninstallKey, false); return; }
        using var key = Registry.LocalMachine.CreateSubKey(UninstallKey);
        foreach (var name in key.GetValueNames().Except(values.Keys)) key.DeleteValue(name, false);
        foreach (var (name, value) in values) key.SetValue(name, value.Decode(), value.Kind);
        key.Flush();
    }

    private static void FinishUninstall(InstallTransaction j, Action<string> progress)
    {
        // Delete 已经确认 SCM 的登记消失。以后重跑仍然按同一笔记录完成卸载。
        if (ServiceControl.Registered(Name)) throw new HandoverException(InstallerExit.RollbackIncomplete);
        var dir = ServicePaths.ProgramDir;
        var parent = Path.GetDirectoryName(dir)!;
        bool complete = true;
        void Attempt(Action action)
        {
            try { action(); }
            catch (Exception ex) { complete = false; progress($"卸载尚未完成：{ex.Message}"); }
        }
        if (j.Installation is { SasKnown: true } install) Attempt(() => SasPolicy.Write(install.Original));
        else progress("找不到可信的原始记录，远程 Ctrl+Alt+Del 的系统策略保持现状。");
        Attempt(() =>
        {
            var trusted = j.Installation is not null && string.Equals(j.Service.Image, InstalledService.Command, StringComparison.OrdinalIgnoreCase);
            var root = ServicePaths.Root;
            if (!Path.Exists(root)) return;
            var aside = InstallData.Uninstall(root, trusted ? j.OriginalIdentity : null);
            if (aside is not null) progress($"有些旧文件无法确认来源，已保留在 {aside}。");
        });
        Attempt(ServiceFixups.Remove);
        Attempt(ServiceDeviceMarker.ClearRegistration);
        Attempt(() => InstallTransaction.WriteOwner(null));
        Attempt(() => Registry.LocalMachine.DeleteSubKeyTree(UninstallKey, false));
        Attempt(() =>
        {
            if (UnsafeProgramFolder(parent, dir) is { } unsafeDir)
            {
                progress($"旧程序目录的权限不安全，已原样保留在 {unsafeDir}。");
                return;
            }
            if (!Directory.Exists(dir)) { RemoveIfEmpty(parent); return; }
            bool deferred = false;
            // 延迟到重启的删除只能指向旧副本。重启前重新安装也不会删掉新的程序。
            if (File.Exists(ServicePaths.ProgramExe)) Attempt(() => File.Move(ServicePaths.ProgramExe, j.RemovedImage));
            foreach (var file in Directory.EnumerateFiles(dir).Where(IsProgramFile).ToArray())
                if (!string.Equals(file, ServicePaths.ProgramExe, StringComparison.OrdinalIgnoreCase)) Attempt(() => deferred |= DeleteOrDefer(file));
            RemoveIfEmpty(dir);
            RemoveIfEmpty(parent);
            if (deferred)
            {
                Native.MoveFileExW(dir, null, Native.MOVEFILE_DELAY_UNTIL_REBOOT);
                Native.MoveFileExW(parent, null, Native.MOVEFILE_DELAY_UNTIL_REBOOT);
                progress("正在使用的程序文件将在重启后删除。");
            }
        });
        if (!complete) throw new HandoverException(InstallerExit.RollbackIncomplete);
        InstallTransaction.RemoveState();
    }
}
