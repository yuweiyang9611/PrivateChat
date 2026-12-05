using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using PrivateChat.Agent.Platform;
using PrivateChat.Agent.Ui;

namespace PrivateChat.Agent.Service;

internal sealed class SwitchCoordinator(string directory, string[] arguments, AgentService? agent = null,
    TrayUi? tray = null, CancellationTokenSource? runCts = null, Task? run = null, Action? exit = null)
{
    private sealed record PendingSwitch(ServiceSwitch.Attempt Attempt, Guid? DeviceId, string Kind, DateTimeOffset At, string? Server = null);
    private static int _busy;
    private const int Watching = 2;
    internal static bool InProgress => Volatile.Read(ref _busy) == 1;
    internal static bool TryTakeServiceWatch() => Interlocked.CompareExchange(ref _busy, Watching, 0) == 0;
    internal static void ReleaseServiceWatch() => Volatile.Write(ref _busy, 0);
    internal static SwitchCoordinator? Active { get; set; }

    private string Marker => Path.Combine(directory, "switch-pending.json");
    private bool Headless => arguments.Contains("--headless");
    private string? DevDirectory
    {
        get
        {
#if DEBUG
            var index = Array.IndexOf(arguments, "--switch-dev");
            if (SessionWorker.TestSeamsAllowed() && index >= 0 && index + 1 < arguments.Length)
                return Path.GetFullPath(arguments[index + 1]);
#endif
            return null;
        }
    }

    private void Save(PendingSwitch marker)
    {
        Directory.CreateDirectory(directory);
        using (var file = new FileStream(Marker + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(file, marker, JsonSerializerOptions.Web);
            file.Flush(true);
        }
        SafeDirectory.Replace(Marker + ".tmp", Marker);
    }

    private PendingSwitch? Read()
    {
        if (!File.Exists(Marker)) return null;
        try
        {
            var marker = JsonSerializer.Deserialize<PendingSwitch>(File.ReadAllText(Marker), JsonSerializerOptions.Web);
            return marker?.Attempt is { Id: var id, Pid: > 0, Created: > 0 } && id != Guid.Empty && marker.Kind is "adopt" or "setup"
                ? marker : null;
        }
        catch (JsonException) { return null; }
    }

    private Task Visible(bool visible) => tray?.SwitchVisibilityAsync(visible) ?? Task.CompletedTask;

    internal async Task<HandoverResult> SwitchAsync(string? setup = null, nint owner = 0,
        Func<ProcessStartInfo, Process?>? launch = null, CancellationToken ct = default)
    {
        while (true)
        {
            int held = Interlocked.CompareExchange(ref _busy, 1, 0);
            if (held == 0) break;
            if (held != Watching) return HandoverResult.FromCode(InstallerExit.Failed);
            await Task.Delay(25);
        }
        agent?.SwitchStateChanged();
        PendingSwitch? pending = null;
        PendingSwitch? prior = null;
        ServiceSwitch.Attempt? attempt = null;
        bool suspended = false;
        string? refusal = null;
        try
        {
            HandoverPayload? supplied = null;
            if (setup is not null)
            {
                if (!AgentConfig.TryParseSetup(setup, out var url, out var id, out var secret)) return HandoverResult.FromCode(InstallerExit.Usage);
                supplied = new HandoverPayload(1, "setup", url, id ?? "", secret ?? "", null, null, null).Validate();
            }
            var deviceName = agent?.SwitchDeviceName ?? Environment.MachineName;
            HandoverPreview? shown = null;
            HandoverPreview Preview()
            {
                if (supplied is not null) return shown = HandoverPreview.From(supplied with { DeviceName = deviceName });
                var config = AgentConfig.Parse(File.ReadAllText(Path.Combine(directory, "config.json")));
                var kind = SwitchDecision.PayloadKind(config.DeviceId, config.DeviceTokenProtected.Length > 0);
                return shown = new HandoverPreview(kind, config.ServerUrl, kind == "adopt" ? config.DeviceId : null, deviceName).Validate();
            }
            prior = Read();
            var result = await ServiceSwitch.RunAsync(Provide, new Progress<string>(AgentLog.Info), owner, ct,
                DevDirectory, identified: value => attempt = value, preview: Preview, launch: launch);
            if (!result.Committed && refusal is not null) result = result with { Message = refusal };
            if (pending is null) return result.Committed ? HandoverResult.FromCode(InstallerExit.HandoverFailed) : result;
            result = result with { PayloadRequested = true };
            if (agent is { RetiredForHandover: false } && supplied is null)
            {
                RestoreMarker(prior);
                return result;
            }

            var outcome = ServiceSwitch.Outcome(pending.Attempt.Id);
            var action = SwitchDecision.Decide(outcome, result.ServiceRemoved && !ServiceSwitch.Pending());
            if (action == SwitchAction.Clean && !CanClean(pending)) action = ServiceSwitch.Running() ? SwitchAction.Stuck : SwitchAction.Resume;
            if ((!ServiceSwitch.Pending() || Expired(pending)) && !ServiceSwitch.Running() && action != SwitchAction.Clean && result.Code != InstallerExit.RollbackIncomplete)
                action = SwitchAction.Resume;
            if (action == SwitchAction.Clean)
            {
                Cleanup(pending);
                if (supplied is null) exit?.Invoke();
                return HandoverResult.FromCode(0, pending.DeviceId) with { PayloadRequested = true, TransactionOutcome = 0, ReceiptCode = result.ReceiptCode };
            }
            var awaitingConnection = result.Committed && pending.Kind == "adopt";
            if (result.Committed) result = result with { Committed = false, Code = InstallerExit.HandoverFailed,
                Message = awaitingConnection ? "设置已保存，还没确认服务能连上服务器。原来的配对和开机自启都保留着。" : InstallerExit.Message(InstallerExit.HandoverFailed) };
            if (supplied is not null)
            {
                // 首次设置窗口还在，保留输入，让用户选择下一步。
                if (action == SwitchAction.Resume) RestoreMarker(prior);
            }
            else if (pending.Kind == "adopt")
            {
                // 和下次登录走同一个等待流程。此时原连接和托盘都已经收起。
                if (!await RecoverAsync(autostart: true, ct)) Relaunch(result.Code);
                exit?.Invoke();
            }
            else if (action == SwitchAction.Resume)
            {
                if (!ServiceSwitch.Registered().GetValueOrDefault()) RestoreMarker(prior);
                Relaunch(result.Code);
                exit?.Invoke();
            }
            else
            {
                Tell(awaitingConnection ? result.Message : "没装好，配对还留着。请重新运行安装程序。");
                exit?.Invoke();
            }
            return result with { RolledBack = outcome is > 0 and not InstallerExit.RollbackIncomplete && ServiceSwitch.RollbackCompleted(pending.Attempt.Id) && Bound(pending) };

            async Task<HandoverPayload> Provide()
            {
                if (attempt is null) throw new HandoverException();
                var snapshot = supplied ?? SwitchDecision.Snapshot(AgentConfig.Load(directory));
                pending = new(attempt, snapshot.DeviceId, snapshot.Kind, DateTimeOffset.UtcNow, Server: snapshot.ServerUrl);
                Save(pending);
                suspended = true;
                await Visible(false);
                if (supplied is null && agent is not null)
                {
                    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                    var retired = await agent.RetireForHandoverAsync(shown, deadline.Token);
                    if (retired.Payload is null)
                    {
                        refusal = retired.Refusal;
                        AgentLog.Info(refusal!);
                        await Visible(true);
                        suspended = false;
                        RestoreMarker(prior);
                        pending = null;
                        throw new HandoverException();
                    }
                    snapshot = retired.Payload;
                    pending = pending with { DeviceId = snapshot.DeviceId, Kind = snapshot.Kind, Server = snapshot.ServerUrl };
                    Save(pending);
#if DEBUG
                    if (DevDirectory is not null && Environment.GetEnvironmentVariable("PRIVATECHAT_AGENT_TEST_SWITCH_UPDATE") == "after")
                    {
                        var answer = await agent.CheckForUpdateAsync((_, _, _) => Task.FromResult(false), CancellationToken.None);
                        AgentLog.Info($"交接后检查更新：{answer}");
                    }
#endif
                    var disconnected = Task.WhenAll(runCts!.CancelAsync(), run!);
                    try { await disconnected.WaitAsync(TimeSpan.FromSeconds(20)); }
                    catch (OperationCanceledException) when (disconnected.IsCanceled && runCts.IsCancellationRequested) { }
                    catch (TimeoutException) { refusal = "没断开服务器。"; throw new IOException(refusal); }
                    AgentLog.Info("已断开服务器，准备交接");
                }
                return snapshot with { DeviceName = deviceName };
            }
        }
        catch (Exception ex)
        {
            AgentLog.Warn($"安装交接未完成（{ex.GetType().Name}）");
            if (agent?.RetiredForHandover == true)
            {
                if (!ct.IsCancellationRequested && pending is not null) Relaunch(InstallerExit.HandoverFailed);
                exit?.Invoke();
            }
            return HandoverResult.FromCode(InstallerExit.HandoverFailed) with { PayloadRequested = pending is not null };
        }
        finally
        {
            try { if (suspended && agent?.RetiredForHandover != true && !_cleanupDone) await Visible(true); }
            finally
            {
                Volatile.Write(ref _busy, 0);
                if (agent?.RetiredForHandover != true) agent?.SwitchStateChanged();
            }
        }
    }

    /// <summary>
    /// true：退回成了没有服务，接着按用户运行。false：这次不按用户运行（没答应；或者还有服务，提权的那一方已经弹窗说了结果）。
    /// </summary>
    private async Task<bool> RecoverFirstRun(Guid transaction)
    {
        if (FrontMessage.Show("上次安装没有完成。要恢复后继续设置这台电脑吗？", buttons: MessageBoxButtons.YesNo) != DialogResult.Yes) return false;
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas" };
        start.ArgumentList.Add("--recover-install");
        start.ArgumentList.Add(transaction.ToString("N"));
        using var source = new FileStream(start.FileName, FileMode.Open, FileAccess.Read, FileShare.Read);
        Installer.VerifyVersion(source);
        Process child;
        try { child = Process.Start(start) ?? throw new IOException(); }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            Tell("要管理员同意才能恢复。想恢复的时候，再双击一次这个程序。");
            return false;
        }
        using (child)
        {
            // 不限时：提权的那一方做完会弹窗说结果，人点了"确定"它才退出（以前两分钟一到就当没恢复，又问一遍）
            await child.WaitForExitAsync();
            AgentLog.Info($"恢复上次的安装：退出码 {child.ExitCode}");
            return child.ExitCode == 0 && ServiceSwitch.Registered() == false;
        }
    }

    private bool _cleanupDone;

    private void RestoreMarker(PendingSwitch? prior)
    {
        if (prior is null) File.Delete(Marker);
        else Save(prior);
    }

    private bool Bound(PendingSwitch pending)
    {
        using var self = System.Security.Principal.WindowsIdentity.GetCurrent();
        return ServiceSwitch.Proof(pending.Attempt.Id)?.Covers(pending.Attempt.Id, pending.DeviceId, pending.Kind,
            pending.Server, self.User!.Value) == true;
    }

    private bool CanClean(PendingSwitch pending)
    {
        if (!Bound(pending) || ServiceSwitch.Proof(pending.Attempt.Id)?.PermitsCleanup != true || ServiceSwitch.Registered() != true || ServiceSwitch.Pending()) return false;
        if (pending.Kind == "setup") return !File.Exists(Path.Combine(directory, "config.json"))
            || AgentConfig.Parse(File.ReadAllText(Path.Combine(directory, "config.json"))).DeviceTokenProtected.Length == 0;
        var config = AgentConfig.Parse(File.ReadAllText(Path.Combine(directory, "config.json")));
        return DeviceMarker() == pending.DeviceId && ImportRules.SameServer(config.ServerUrl, pending.Server!)
            && (config.DeviceId == pending.DeviceId || (config.DeviceId is null && config.DeviceTokenProtected.Length == 0));
    }

    internal bool ShouldYield()
    {
        var registered = ServiceSwitch.Registered();
        var marker = CurrentSender(Read());
        if (marker is null || !Bound(marker)) return registered != false;
        if (!ActiveReservation(marker) && (registered == false || registered == true && MayResume(marker))) return false;
        _yieldToWatcher = true;
        return true;
    }

    private bool _yieldToWatcher;

    internal void CompleteYield()
    {
        try
        {
            if (Read() is { } marker && ServiceSwitch.Outcome(marker.Attempt.Id) == InstallerExit.Ok && CanClean(marker))
                Cleanup(marker);
            else if (_yieldToWatcher) Relaunch(InstallerExit.HandoverFailed);
        }
        catch (Exception ex) { AgentLog.Error("未能完成交接清理", ex); }
    }

    private void Cleanup(PendingSwitch pending)
    {
        var path = Path.Combine(directory, "config.json");
        if (File.Exists(path) && pending.Kind == "adopt")
        {
            var config = AgentConfig.Parse(File.ReadAllText(path));
            if (!ImportRules.SameServer(config.ServerUrl, pending.Server!) || (config.DeviceId is not null && config.DeviceId != pending.DeviceId))
                throw new InvalidDataException("本机配对已经变了。");
            SwitchDecision.ClearPairing(config, pending.DeviceId);
            using (var file = new FileStream(path + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None))
            {
                config.Save(file);
                file.Flush(true);
            }
            SafeDirectory.Replace(path + ".tmp", path);
        }
        if (pending.Kind == "adopt")
        {
            DisableAutostart();
            File.Delete(Path.Combine(directory, "autostart-initialized"));
        }
        File.Delete(Marker);
        _cleanupDone = true;
    }

    private void DisableAutostart()
    {
#if DEBUG
        if (DevDirectory is not null)
        {
            File.Delete(Path.Combine(directory, "autostart-enabled"));
            return;
        }
#endif
        Autostart.Enabled = false;
    }

    private bool Expired(PendingSwitch pending) => DevDirectory is null && InstallTransaction.Expired(pending.Attempt.Id);

    /// <summary>
    /// 弹窗说一句，等人点了"确定"才往下走（接着多半就退出了）。以前有一处用托盘气泡，气泡会被"专注助手"藏起来，
    /// 而且发完马上退出、气泡跟着没了（虚拟机第七轮后核对托盘切换的各种结果时改的）。
    /// </summary>
    private void Tell(string text)
    {
        AgentLog.Info(text);
        if (!Headless) FrontMessage.Show(text);
    }

    /// <summary>
    /// 双击时电脑上已经是系统服务：这个程序比装好的新，就问要不要升级（是 → 以管理员身份开安装窗口，不填配置串 = 只换程序、配对保留）；
    /// 不比它新、看不出装的是哪一版、无界面 / 开发测试目录，照旧说"已经装成系统服务了"。
    /// </summary>
    private void TellInstalled(bool stopped)
    {
        var installed = Headless || DevDirectory is not null ? null : InstalledService.Version();
        if (SwitchDecision.UpgradePrompt(AgentService.Version, installed, stopped) is not { } prompt)
        {
            Tell(SwitchDecision.InstalledText(stopped));
            return;
        }
        AgentLog.Info($"双击的程序 {AgentService.Version} 比装好的系统服务 {installed} 新，问要不要升级");
        if (FrontMessage.Show(prompt, buttons: MessageBoxButtons.YesNo, icon: MessageBoxIcon.Question) != DialogResult.Yes)
        {
            AgentLog.Info("没有升级系统服务");
            return;
        }
        try
        {
            var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas" };
            start.ArgumentList.Add("--install");
            using var installer = Process.Start(start);
            AgentLog.Info("已打开安装窗口升级系统服务");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            Tell(SwitchDecision.UpgradeNeedsAdmin);
        }
        catch (Exception ex)
        {
            Tell($"没能打开安装窗口：{ex.Message}");
        }
    }

    private void Relaunch(int code)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
        foreach (var arg in UpdateManifest.PerUserArguments(arguments)) start.ArgumentList.Add(arg);
        start.ArgumentList.Add("--after-switch");
        start.ArgumentList.Add(code.ToString());
        using var child = Process.Start(start) ?? throw new IOException("没能重新打开远程协助程序。");
    }

    private bool InstallerAlive(ServiceSwitch.Attempt attempt)
    {
#if DEBUG
        if (DevDirectory is not null && ServiceSwitch.Outcome(attempt.Id).HasValue) return false;
#endif
        try
        {
            using var child = new ObservedProcess(attempt.Pid);
            return !child.HasExited && child.Created == attempt.Created;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 87) { return false; }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 5) { return true; }
    }

    private static Guid? DeviceMarker()
    {
#if DEBUG
        return ServiceDeviceMarker.Read(ServiceDeviceMarker.TestDirectory);
#else
        return ServiceDeviceMarker.Read();
#endif
    }

    private bool RetainedCredential(PendingSwitch marker)
    {
        if (marker.Kind != "adopt" || marker.DeviceId is not { } device) return false;
        var local = AgentConfig.Load(directory, strict: true);
        return local.DeviceId == device && ImportRules.SameServer(local.ServerUrl, marker.Server!)
            && HandoverPayload.MatchesDevice(local.DeviceToken, device);
    }

    private bool MayResume(PendingSwitch marker) => RetainedCredential(marker) &&
        ServiceSwitch.Proof(marker.Attempt.Id)?.PermitsResume(ServiceSwitch.Stopped(), ServiceSwitch.RollbackCompleted(marker.Attempt.Id)) == true;

    private bool ActiveReservation(PendingSwitch marker) => ServiceSwitch.Pending() && !Expired(marker) &&
        (InstallerAlive(marker.Attempt) || DevDirectory is null && InstallTransaction.Importing(marker.Attempt.Id));

    /// <summary>
    /// 记录里没做完的那笔（不管是谁发起的）还有人在做：登记的安装程序还在，或者服务接手了它（Importing）。
    /// 过没过期不管：安装程序还在就说正在安装，不去问恢复。别的账户的提权进程打不开（拒绝访问）也按还在算。
    /// </summary>
    private bool InstallActive()
    {
        if (DevDirectory is not null || InstallTransaction.Current() is not { } id) return false;
        return InstallTransaction.Reservation() is { } attempt && attempt.Id == id && InstallerAlive(attempt) || InstallTransaction.Importing(id);
    }

    /// <summary>服务登记着、现在是停止状态。查不出来的不算停着（照旧叫人看托盘）。</summary>
    private static bool ServiceStopped()
    {
        try { return ServiceSwitch.Stopped(); }
        catch (Win32Exception) { return false; }
    }

    private PendingSwitch? CurrentSender(PendingSwitch? local)
    {
        if (DevDirectory is not null || InstallTransaction.Current() is not { } id) return local;
        if (InstallTransaction.Reservation() is not { } attempt || attempt.Id != id ||
            ServiceSwitch.Proof(id) is not { } proof) return InstallTransaction.Current() is null ? local : null;
        using var account = System.Security.Principal.WindowsIdentity.GetCurrent();
        if (proof.Requester != account.User?.Value) return null;
        var marker = new PendingSwitch(attempt, proof.DeviceId, proof.Kind, DateTimeOffset.UtcNow, proof.ServerUrl);
        if (local?.Attempt == attempt && Bound(local) && (local.Kind == "setup" || RetainedCredential(local))) return local;
        if (proof.Kind == "setup" ? AgentConfig.Load(directory, strict: true).HasServer : !RetainedCredential(marker)) return null;
        Save(marker);
        return marker;
    }

    // 取得单实例以后、打开设备码或连接服务器之前调用。
    internal async Task<bool> RecoverAsync(bool autostart, CancellationToken ct = default)
    {
        bool waiting = false;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var registered = ServiceSwitch.Registered();
                if (DevDirectory is null) Installer.RecoverExpiredPreflight();
                var marker = CurrentSender(Read());
                if (marker is null || !Bound(marker))
                {
                    if (registered == false)
                    {
                        if (marker is not null && !ServiceSwitch.Pending()) File.Delete(Marker);
                        return false;
                    }
                    if (autostart) return true;
                    var unfinished = ServiceSwitch.Pending();
                    switch (SwitchDecision.Unclaimed(registered, unfinished, unfinished && InstallActive(), ServiceStopped()))
                    {
                        case UnclaimedStart.Recover when !Headless && DevDirectory is null && InstallTransaction.Current() is { } abandoned:
                            if (await RecoverFirstRun(abandoned)) continue; // 退回成了没有服务：下一圈按没有服务、按用户运行
                            return true; // 提权的那一方已经说了结果（或者没答应恢复）
                        case UnclaimedStart.Recover: Tell(SwitchDecision.UnfinishedInstall); break;
                        case UnclaimedStart.InProgress: Tell(SwitchDecision.InstallInProgress); break;
                        case UnclaimedStart.InstalledStopped: TellInstalled(stopped: true); break;
                        default: TellInstalled(stopped: false); break;
                    }
                    return true;
                }
                var id = marker.Attempt.Id;
                var outcome = ServiceSwitch.Outcome(id);
                var proof = ServiceSwitch.Proof(id);
                if (outcome == InstallerExit.Ok && CanClean(marker))
                {
                    Cleanup(marker);
                    if (!autostart) TellInstalled(ServiceStopped());
                    return true;
                }
                if (!ActiveReservation(marker))
                {
                    if (registered == false)
                    {
                        File.Delete(Marker);
                        return false;
                    }
                    if (marker.Kind == "setup")
                    {
                        if (!Headless && DevDirectory is null && registered == true && ServiceSwitch.Pending())
                        {
                            if (await RecoverFirstRun(id))
                            {
                                File.Delete(Marker);
                                return false;
                            }
                            return true; // 提权的那一方已经说了结果（或者没答应恢复）
                        }
                        // 这笔已经结束（退回了、没装成），电脑上照旧是系统服务：记号过时了，和平常双击一样说一声（以前一声不响地退出）
                        if (DevDirectory is null && registered == true && !ServiceSwitch.Pending() && outcome is > 0)
                        {
                            File.Delete(Marker);
                            if (!autostart) TellInstalled(ServiceStopped());
                        }
                        return true;
                    }
                    if (registered == true && MayResume(marker)) return false;
                    if (!RetainedCredential(marker) || proof?.Accepted == true) return true;
                    if (outcome != InstallerExit.Ok && !ServiceSwitch.Pending())
                    {
                        if (!waiting && !autostart && !Headless && SwitchDecision.Start(registered, false, outcome, false,
                            marker.DeviceId, marker.DeviceId, DeviceMarker(), true) == SwitchAction.Retry &&
                            MessageBox.Show("上次装成系统服务没做完。再试一次吗？", "PrivateChat 远程协助",
                                MessageBoxButtons.YesNo) == DialogResult.Yes)
                        {
                            await SwitchAsync();
                            return true;
                        }
                    }
                }
                if (!waiting) AgentLog.Info("正在等待服务确认本次交接。");
                waiting = true;
            }
            catch (Exception ex)
            {
                AgentLog.Warn($"核对上次安装失败（{ex.GetType().Name}）");
                if (!waiting && !File.Exists(Marker))
                {
                    if (!autostart) Tell("无法核对上次安装的结果，配对已保留。");
                    return true;
                }
                waiting = true;
            }
            await Task.Delay(500, ct);
        }
        return true;
    }
}
