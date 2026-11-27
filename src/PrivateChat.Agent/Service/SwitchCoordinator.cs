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
            else if (action == SwitchAction.Resume)
            {
                if (!ServiceSwitch.Registered().GetValueOrDefault()) RestoreMarker(prior);
                Relaunch(result.Code);
                exit?.Invoke();
            }
            else
            {
                Notice(awaitingConnection ? result.Message : "没装好，配对还留着。请重新运行安装程序。");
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
                Notice("安装交接没有结束，原配对还在。请再打开远程协助程序。");
                exit?.Invoke();
            }
            return HandoverResult.FromCode(InstallerExit.HandoverFailed) with { PayloadRequested = pending is not null };
        }
        finally
        {
            try { if (suspended && agent?.RetiredForHandover != true && !_cleanupDone) await Visible(true); }
            finally { Volatile.Write(ref _busy, 0); }
        }
    }

    private static async Task<bool> RecoverFirstRun(Guid transaction)
    {
        if (MessageBox.Show("上次安装没有完成。要恢复后继续设置这台电脑吗？", "PrivateChat 远程协助",
            MessageBoxButtons.YesNo) != DialogResult.Yes) return false;
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas" };
        start.ArgumentList.Add("--recover-install");
        start.ArgumentList.Add(transaction.ToString("N"));
        using var source = new FileStream(start.FileName, FileMode.Open, FileAccess.Read, FileShare.Read);
        Installer.VerifyVersion(source);
        using var child = Process.Start(start) ?? throw new IOException();
        await child.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(2));
        return child.ExitCode == 0 && ServiceSwitch.Registered() == false;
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
        if (!Bound(pending) || ServiceSwitch.Proof(pending.Attempt.Id)?.PermitsCleanup != true || !ServiceSwitch.Running() || ServiceSwitch.Pending()) return false;
        if (pending.Kind == "setup") return !File.Exists(Path.Combine(directory, "config.json"))
            || AgentConfig.Parse(File.ReadAllText(Path.Combine(directory, "config.json"))).DeviceTokenProtected.Length == 0;
        var config = AgentConfig.Parse(File.ReadAllText(Path.Combine(directory, "config.json")));
        return DeviceMarker() == pending.DeviceId && ImportRules.SameServer(config.ServerUrl, pending.Server!)
            && (config.DeviceId == pending.DeviceId || (config.DeviceId is null && config.DeviceTokenProtected.Length == 0));
    }

    internal bool ShouldYield()
    {
        if (!File.Exists(Marker)) return ServiceSwitch.ServiceInstalled();
        var marker = Read();
        return marker is not null && Bound(marker) ? ServiceSwitch.Running() : ServiceSwitch.ServiceInstalled();
    }

    internal void CompleteYield()
    {
        try
        {
            if (Read() is { } marker && ServiceSwitch.Outcome(marker.Attempt.Id) == InstallerExit.Ok && CanClean(marker))
                Cleanup(marker);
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

    private void Notice(string text)
    {
        AgentLog.Info(text);
        tray?.SwitchNotice(text);
    }

    private void Tell(string text)
    {
        AgentLog.Info(text);
        if (!Headless) MessageBox.Show(text, "PrivateChat 远程协助");
    }

    private void Relaunch(int code)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
        foreach (var arg in UpdateManifest.PerUserArguments(arguments)) start.ArgumentList.Add(arg);
        start.ArgumentList.Add("--after-switch");
        start.ArgumentList.Add(code.ToString());
        using var child = Process.Start(start) ?? throw new IOException("没能重新打开远程协助程序。");
    }

    private bool InstallerAlive(PendingSwitch pending)
    {
#if DEBUG
        if (DevDirectory is not null && ServiceSwitch.Outcome(pending.Attempt.Id).HasValue) return false;
#endif
        try
        {
            using var child = new ObservedProcess(pending.Attempt.Pid);
            return !child.HasExited && child.Created == pending.Attempt.Created;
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

    // 取得单实例以后、打开设备码或连接服务器之前调用。
    internal async Task<bool> RecoverAsync(bool autostart)
    {
        const string installedText = "这台电脑的远程协助已经装成系统服务了，看看屏幕右下角的托盘图标。";
        try
        {
            var pending = Read();
            if (pending is null && DevDirectory is null && InstallTransaction.Reservation() is { } reservation &&
                ServiceSwitch.Proof(reservation.Id) is { } proof)
            {
                using var account = System.Security.Principal.WindowsIdentity.GetCurrent();
                var local = AgentConfig.Load(directory, strict: true);
                if (proof.Requester == account.User?.Value && (proof.Kind == "setup" && !local.HasServer ||
                    proof.DeviceId == local.DeviceId && ImportRules.SameServer(local.ServerUrl, proof.ServerUrl)))
                    pending = new(reservation, proof.DeviceId, proof.Kind, DateTimeOffset.UtcNow, Server: proof.ServerUrl);
            }
            if (pending is null)
            {
                if (!ServiceSwitch.ServiceInstalled()) return false;
                if (!autostart) Tell(installedText);
                return true;
            }
            bool trustedAttempt = DevDirectory is not null ? ServiceSwitch.Pending() :
                InstallTransaction.Current() == pending.Attempt.Id && InstallTransaction.MatchesInstaller(
                    pending.Attempt.Id, pending.Attempt.Pid, pending.Attempt.Created);
            var wait = Stopwatch.StartNew();
            while (trustedAttempt && !Expired(pending) && ServiceSwitch.Outcome(pending.Attempt.Id) != 0 && ServiceSwitch.Pending()
                && (InstallerAlive(pending) || (DevDirectory is null && InstallTransaction.Importing(pending.Attempt.Id))))
            {
                if (wait.Elapsed >= TimeSpan.FromSeconds(60))
                {
                    Tell("安装还在进行，请稍后再打开。");
                    return true;
                }
                await Task.Delay(250);
            }
            var registered = ServiceSwitch.Registered();
            var bound = Bound(pending);
            if (registered == true && !bound && ServiceSwitch.ServiceInstalled())
            {
                if (!autostart) Tell(installedText);
                return true;
            }
            var config = AgentConfig.Load(directory, strict: true);
            if (pending.Kind == "adopt" && registered.HasValue && !ServiceSwitch.Running())
            {
                if (!registered.Value && !ServiceSwitch.Pending()) File.Delete(Marker);
                return registered.Value && !(bound && config.DeviceId == pending.DeviceId &&
                    config.DeviceTokenProtected.Length > 0 && ImportRules.SameServer(config.ServerUrl, pending.Server!));
            }
            if (ServiceSwitch.Outcome(pending.Attempt.Id) == 0 && !CanClean(pending)) return true;
            if (pending.Kind == "setup" && trustedAttempt && registered == true && !Headless && DevDirectory is null && Bound(pending))
            {
                if (!await RecoverFirstRun(pending.Attempt.Id)) return true;
                File.Delete(Marker);
                return false;
            }
            var action = SwitchDecision.Start(registered, ServiceSwitch.Pending(), ServiceSwitch.Outcome(pending.Attempt.Id),
                pending.Kind == "setup", config.DeviceId, pending.DeviceId, DeviceMarker(), config.DeviceTokenProtected.Length > 0);
            if (action == SwitchAction.Clean && !CanClean(pending)) action = SwitchAction.Stuck;
            switch (action)
            {
                case SwitchAction.Clean:
                    Cleanup(pending);
                    if (!autostart) Tell(installedText);
                    break;
                case SwitchAction.Resume:
                    File.Delete(Marker);
                    return false;
                case SwitchAction.Retry:
                    bool retry = false;
#if DEBUG
                    if (DevDirectory is not null) retry = Environment.GetEnvironmentVariable("PRIVATECHAT_AGENT_TEST_RETRY") == "accept";
#endif
                    if (!Headless) retry = MessageBox.Show("上次装成系统服务没做完。再试一次吗？", "PrivateChat 远程协助",
                        MessageBoxButtons.YesNo) == DialogResult.Yes;
                    if (retry) await SwitchAsync();
                    break;
                default:
                    Tell("上次安装尚未完成，配对还留着。请重新运行安装程序。");
                    break;
            }
        }
        catch (Exception ex)
        {
            AgentLog.Warn($"核对上次安装失败（{ex.GetType().Name}）");
            Tell("无法核对上次安装的结果，配对已保留。");
        }
        return true;
    }
}
