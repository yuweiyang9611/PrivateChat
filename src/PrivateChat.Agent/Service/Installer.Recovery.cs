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
            Id = id, ImportWindow = false, Service = service, Handover = handover, Uninstall = uninstall,
            OriginalServiceAccess = !uninstall && service.Registered ? ServiceControl.ReadAccess(Name) : null,
            Previous = InstallData.ReadPrevious(root, service.Image), Sas = SasPolicy.Read(),
            Apps = apps?.GetValueNames().ToDictionary(n => n, n => InstallTransaction.SavedValue.Read(apps, n)!),
            RawSas = InstallTransaction.SavedValue.Read(policy, SasPolicy.ValueName), Installation = InstallData.ReadInstallation(service.Image),
            PlannedAside = $"{root}.{Guid.NewGuid():N}.untrusted",
            Stage = $"{root}.{Guid.NewGuid():N}.new", RecoveryStage = $"{root}.{Guid.NewGuid():N}.restore",
            RemovedImage = $"{ServicePaths.ProgramExe}.{Guid.NewGuid():N}.old",
            Backup = $"{ServicePaths.ProgramExe}.{id:N}.old", UnsafeBackup = $"{parent}.{id:N}.bak",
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
        using (var output = SafeDirectory.CreateFile(journal.UnsafeBackup, SafeDirectory.LogFileSecurity)) { input.CopyTo(output); output.Flush(true); }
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
        if (InstallTransaction.Read() is not { } previous) { InstallTransaction.CompleteSetup(); return false; }
        progress("正在处理上次没有结束的操作……");
        if (previous.Uninstall && previous.Deleting)
        {
            ServiceControl.Delete(Name);
            FinishUninstall(previous, progress);
            return true;
        }
        else if (AbortUnlessCommitted(previous, InstallerExit.HandoverFailed) == InstallerExit.Ok) FinishCommitted(previous, progress);
        else Rollback(previous, progress);
        return false;
    }

    internal static bool RecoverForBoot()
    {
        if (InstallTransaction.Read() is not { } first)
        {
            InstallTransaction.CompleteSetup();
            return true;
        }
        Microsoft.Win32.SafeHandles.SafeFileHandle guard;
        try { guard = SafeDirectory.TransactionLock(Guid.Empty, wait: false); }
        catch (IOException)
        {
            return RecoveryRules.CanBoot(first.Handover && (first.ImportWindow ?? first.ChangingService),
                first.ReadyToResume, InstallTransaction.Outcome(first.Id));
        }
        using (guard)
        {
            if (InstallTransaction.Read() is not { } journal) return true;
            if (InstallTransaction.Outcome(journal.Id) == InstallerExit.Ok)
            {
                FinishCommitted(journal, AgentLog.Info);
                return true;
            }
            if (!journal.Handover || journal.ReadyToResume) return true;
            if (!journal.Service.Registered) return false;
            // 安装进程已退出。这次不接收配置，只从受保护的记录恢复上一个配对。
            AbortUnlessCommitted(journal, InstallerExit.HandoverFailed);
            if (journal.Aside is not null) RestoreData(journal, AgentLog.Info);
            InstallTransaction.WriteOwner(journal.Owner);
            ServiceDeviceMarker.Publish(journal.Marker);
            journal.ReadyToResume = true;
            journal.Save();
            return true;
        }
    }

    private static void FinishCommitted(InstallTransaction journal, Action<string> progress)
    {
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
            progress($"恢复时遇到问题：{ex.Message}");
            throw new HandoverException(InstallerExit.RollbackIncomplete);
        }
    }

    private static void RestoreMachine(InstallTransaction journal, Action<string> progress)
    {
        var old = journal.Service;
        var ok = true;
        bool Try(Action action)
        {
            try { action(); return true; }
            catch (Exception ex) { ok = false; progress($"恢复时遇到问题：{ex.Message}"); return false; }
        }
        bool quiet = true;
        if (journal.ChangingService || journal.ChangingImage)
        {
            quiet = Try(() => { if (ServiceControl.Registered(Name)) InstalledService.Capture().Stop(); });
            if (!old.Registered) quiet &= Try(() => ServiceControl.Delete(Name));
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
            Try(() => RestoreApps(journal.Apps));
        }
        bool imageReady = true, dataReady = true;
        var dir = ServicePaths.ProgramDir;
        var parent = Path.GetDirectoryName(dir)!;
        if (quiet)
        {
            if (journal.UnsafeImageSaved && Path.Exists(journal.ProgramAside))
            {
                if (!journal.UnsafeImageRestored) imageReady = Try(() =>
                {
                    RestoreUnsafeImage(journal);
                    journal.UnsafeImageRestored = true;
                    journal.Save();
                });
            }
            else if (journal.ChangingImage)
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
                            SafeDirectory.Replace(journal.Backup, exe);
                            if (journal.BackupImage is { } restored) SafeDirectory.RestoreProgramAccess(exe, restored);
                            break;
                        case RestoreImage.RemoveNew:
                            File.Move(exe, journal.RemovedImage);
                            break;
                        case RestoreImage.Reject:
                            throw new IOException("无法核对原来的程序副本。");
                    }
                });
            if (journal.Aside is not null) dataReady = Try(() => RestoreData(journal, progress));
            if (journal.ChangingService)
            {
                Try(() => InstallTransaction.WriteOwner(journal.Owner));
                var verified = journal.Previous?.Config;
                Try(() => ServiceDeviceMarker.Publish(verified is { DeviceTokenProtected.Length: > 0 } && verified.DeviceId == journal.Marker ? journal.Marker : null));
            }
        }
        if (journal.MachineSettings && !quiet)
        {
            // 仍在停止的服务可能再写一次应用版本，保留日志以便下次重做。
            progress("服务还在停止，待下次运行时继续恢复。");
        }
        bool configurationReady = true;
        if (old.Registered && journal.ChangingService)
        {
            configurationReady = Try(old.RestoreEnvironment);
            if (old.Recovery is { } recovery) configurationReady &= Try(() => ServiceControl.WriteRecovery(Name, recovery));
        }
        if (old.Registered && journal.StopAttempted && quiet && imageReady && dataReady && configurationReady)
        {
            Try(() =>
            {
                journal.ReadyToResume = true;
                journal.Save();
                old.Resume();
            });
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
        if (ok && File.Exists(journal.UnsafeBackup)) Try(() => File.Delete(journal.UnsafeBackup));
        if (ok && journal.OriginalServiceAccess is { } access)
            Try(() => ServiceControl.SetAccess(Name, access));
        if (!ok)
        {
            InstallTransaction.Finish(journal.Id, InstallerExit.RollbackIncomplete);
            throw new HandoverException(InstallerExit.RollbackIncomplete);
        }
        if (journal.Aside is { } aside && Path.Exists(aside)) progress($"上次的旧文件保留在 {aside}。");
        InstallTransaction.Clear();
    }

    private static void RestoreData(InstallTransaction j, Action<string> progress)
    {
        var root = ServicePaths.Root;
        var current = SafeDirectory.Identity(root);
        if (!j.Parked && (current is null || current != j.StageIdentity))
        {
            if (j.OriginalIdentity is not null && current == j.OriginalIdentity) return;
            if (j.OriginalIdentity is not null && j.Aside is { } original && SafeDirectory.Identity(original) == j.OriginalIdentity)
            {
                if (j.Service.WasRunning) InstallData.CheckRollbackRoot(original, j.OriginalIdentity);
                using var handle = SafeDirectory.OpenRoot(original, deleting: true);
                if (SafeDirectory.Identity(handle) != j.OriginalIdentity) throw new DirectoryUntrustedException();
                InstallData.Publish(original, progress, handle);
                return;
            }
        }
        switch (RecoveryRules.Tree(j.Service.Registered, j.Parked || Path.Exists(j.Aside), current, j.OriginalIdentity, j.StageIdentity, j.RecoveryIdentity))
        {
            case RestoreTree.Original:
            case RestoreTree.LeaveAlone:
                return;
            case RestoreTree.RemovePublished:
                InstallData.Discard(root, current!, progress);
                return;
            case RestoreTree.RewritePublished:
                SafeDirectory.Verify(root);
                SafeDirectory.Verify(Path.Combine(root, "Agent"));
                InstallData.WriteRecords(root, j.Previous, null, false, true, j.Installation);
                return;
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
