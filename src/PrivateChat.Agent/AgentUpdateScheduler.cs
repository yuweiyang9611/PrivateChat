using PrivateChat.Agent.Telemetry;
using PrivateChat.Agent.Ui;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent;

/// <summary>
/// 安排自动和手动更新。更新与服务交接互斥，安装前由宿主确认会话和登记已收尾。
/// showUpdate：自动升级的进度交给界面弹"正在更新"小窗口（IAgentUi.ShowUpdate）；手动检查不走这里。
/// </summary>
internal sealed class AgentUpdateScheduler(
    string dataDir, bool reportStatus, SemaphoreSlim updateGate, SemaphoreSlim settingsGate,
    Func<AgentConfig> currentConfig, Func<string?> restartReason, Func<bool> adoptionRejected, Func<bool> sessionActive,
    Func<string, CancellationToken, Action, CancellationToken, Task<bool>> installWhenIdle, Action<string, string, string>? applyUpdate,
    ConnectionJournal? connectionLog = null, Action<UpdateDisplay>? showUpdate = null)
{
    private readonly Updater _updater = new(dataDir, connectionLog);
    private readonly UpdateStatusReporter? _updateStatus = reportStatus ? new(dataDir) : null;
    private readonly SemaphoreSlim _updateSignal = new(0, 1);
    private readonly TaskCompletionSource _firstUpdateCheck = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationTokenSource? _updateSettings = new();
    private (CancellationToken Settings, string Version, long Until)? _postponed;

    private static string Version => AgentService.Version;

    /// <summary>硬件探测等启动后的第一次自动检查结束。已启动新版时由新进程负责探测。</summary>
    internal Task FirstCheck => _firstUpdateCheck.Task;
    internal bool NeedsSetup => _updateSettings is null;

    internal void Start(CancellationToken ct)
    {
        if (_updateStatus is not null)
        {
            var config = currentConfig();
            if (!adoptionRejected() && config.HasServer && config.DeviceId is { } id && config.DeviceToken is { Length: > 0 } token)
                _updateStatus.Connected(id, new ServerInfo(config.ServerUrl, config.AccessClientId, config.AccessClientSecret, token));
            _ = Task.Run(() => _updateStatus.RunAsync(ct));
        }
        _ = UpdateLoopAsync(ct);
    }

    internal void SignalCheck()
    {
        try { _updateSignal.Release(); } catch (SemaphoreFullException) { }
    }

    internal void Connected(Guid device, ServerInfo server) => _updateStatus?.Connected(device, server);
    internal void ForgetDevice() => _updateStatus?.Forget();

    // 安装回调持有 settingsGate，重新设置不能插在这次核对与换包之间。
    internal void ThrowIfSettingsChanged(CancellationToken settings)
    {
        if (settings.IsCancellationRequested || _updateSettings is not { } current || current.Token != settings)
            throw new OperationCanceledException(settings);
    }

    // 宿主持有 settingsGate 时开始重新设置。取消回调可在释放锁后等待。
    internal async Task BeginSetupAsync()
    {
        var prior = _updateSettings;
        _updateSettings = null;
        ForgetDevice();
        if (prior is null) return;
        try { await prior.CancelAsync(); }
        finally { prior.Dispose(); }
    }

    internal void SettingsSaved() => _updateSettings ??= new CancellationTokenSource();

    /// <summary>托盘手动检查；找到可安装的新版后由调用方在界面线程确认。安装过程在后台运行。</summary>
    internal Task<string> CheckForUpdateAsync(Func<string, long, CancellationToken, Task<bool>> confirmInstall, CancellationToken ct,
        CancellationToken stopping, IProgress<UpdateProgress>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(confirmInstall);
        return Task.Run(async () =>
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, stopping);
            var result = await TryUpdateAsync(confirmInstall, lifetime.Token, progress);
            return result.Message;
        }, ct);
    }

    private readonly record struct UpdateCheck(UpdateOutcome Outcome, string Message, TimeSpan? RetryAfter = null);

    /// <summary>
    /// 启动后、每次连上服务器时、之后每 6 小时查一次：服务器上的安装包比自己新就下载、核对、换掉自己并重启（见 <see cref="Updater"/>）。
    /// 正在被远程的时候不换，等结束了再说。
    /// </summary>
    private async Task UpdateLoopAsync(CancellationToken ct)
    {
        // 手动升级也会留下旧 exe；即使关了定时检查，也在取得单实例后清理。不能和检查、下载或换包并行。
        if (Updater.InstallationUnavailable() is null)
        {
            await updateGate.WaitAsync(ct);
            try
            {
                if (restartReason() is not null) return;
                if (!_updater.CleanUpOldExecutables())
                {
                    await Task.Delay(TimeSpan.FromSeconds(8), ct);
                    _updater.CleanUpOldExecutables();
                }
            }
            finally { updateGate.Release(); }
        }
        if (Updater.DisabledReason() is { } reason)
        {
            AgentLog.Info($"自动升级没有启用：{reason}");
            _firstUpdateCheck.TrySetResult();
            return;
        }
        var wait = TimeSpan.FromSeconds(10);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await _updateSignal.WaitAsync(wait, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            wait = Updater.CheckInterval;
            if (!currentConfig().HasServer) wait = TimeSpan.FromMinutes(1);
            else
            {
                try
                {
                    var result = await TryUpdateAsync(null, ct);
                    if (result.Outcome == UpdateOutcome.Restarting) return;
                    if (result.Outcome == UpdateOutcome.Deferred) wait = result.RetryAfter ?? TimeSpan.FromMinutes(2);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    // 升级不成不影响使用：记下来，过半小时再试（连不上服务器这类原因，主流程那边已经在说了）
                    AgentLog.Warn($"自动升级没有成功，稍后再试：{ex.Message}");
                    wait = TimeSpan.FromMinutes(30);
                }
                _firstUpdateCheck.TrySetResult(); // 硬件探测在等这第一次（见 HardwareTelemetry）
            }
        }
    }

    private async Task<UpdateCheck> TryUpdateAsync(Func<string, long, CancellationToken, Task<bool>>? confirmInstall, CancellationToken ct,
        IProgress<UpdateProgress>? progress = null)
    {
        if (confirmInstall is null) await updateGate.WaitAsync(ct);
        else if (!await updateGate.WaitAsync(0, ct)) return new(UpdateOutcome.Deferred, "正在检查或安装更新，请稍后再试。");
        CancellationTokenSource? active = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            ServerInfo server;
            CancellationToken settings;
            Action<AgentUpdateStatusReport>? report = null;
            await settingsGate.WaitAsync(ct);
            try
            {
                if (restartReason() is { } restarting) return new(UpdateOutcome.Restarting, restarting);
                var config = currentConfig();
                if (!config.HasServer) return new(UpdateOutcome.Deferred, "请先设置服务器，再检查更新。");
                if (adoptionRejected()) return new(UpdateOutcome.Deferred, "请在本机重新设置。");
                if (_updateSettings is null) return new(UpdateOutcome.Deferred, "正在重新设置服务器，请设置后再检查更新。");
                settings = _updateSettings.Token;
                // 版本清单和安装包只需服务器地址与 Access 凭据。
                server = new ServerInfo(config.ServerUrl, config.AccessClientId, config.AccessClientSecret, "");
                if (_updateStatus is not null && config.DeviceId is { } id && config.DeviceToken is { Length: > 0 } token)
                    report = _updateStatus.ForCheck(id, server with { DeviceToken = token });
                active = CancellationTokenSource.CreateLinkedTokenSource(ct, settings);
            }
            finally { settingsGate.Release(); }
            // 自动检查才弹"正在更新"小窗口（手动的有托盘自己的窗口，不弹第二个）；进程正在退出时不再弹
            var autoDisplay = confirmInstall is null && showUpdate is { } show
                ? new AutoUpdateDisplay(update => { if (!ct.IsCancellationRequested) show(update); })
                : null;
            var trace = new UpdateCheckTrace(confirmInstall is null ? "auto" : "manual", Version, report, progress, autoDisplay);
            trace.State("checking");
            try { return await CheckAndInstallAsync(server, settings, confirmInstall, active.Token, trace); }
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested
                && (settings.IsCancellationRequested || ex.CancellationToken == settings))
            {
                trace.State("cancelled");
                return new(UpdateOutcome.Deferred, "服务器设置已变更，请重新检查更新。");
            }
            catch (OperationCanceledException) when (active.IsCancellationRequested) { trace.State("cancelled"); throw; }
            catch (Exception ex) { trace.Failed(ex); throw; }
        }
        finally
        {
            active?.Dispose();
            updateGate.Release();
        }
    }

    private async Task<UpdateCheck> CheckAndInstallAsync(ServerInfo server, CancellationToken settings,
        Func<string, long, CancellationToken, Task<bool>>? confirmInstall, CancellationToken ct, UpdateCheckTrace trace)
    {
        UpdateCheck Result(string state, UpdateOutcome outcome, string message, TimeSpan? retryAfter = null)
        {
            trace.State(state);
            return new(outcome, message, retryAfter);
        }
        var manifest = await _updater.FetchManifestAsync(server, ct);
        ct.ThrowIfCancellationRequested();
        if (manifest is null) return Result("noManifest", UpdateOutcome.UpToDate, "服务器尚未提供版本清单。");
        trace.Found(manifest.Version);
        var newer = UpdateManifest.IsNewer(manifest.Version, Version);
        if (confirmInstall is not null && Updater.InstallationUnavailable() is { } unavailable)
            return newer ? Result("unavailable", UpdateOutcome.UpToDate, $"有新版本 {manifest.Version}。{unavailable}，无法在此安装更新。")
                : Result("current", UpdateOutcome.UpToDate, $"当前已是最新版本（{Version}）。");
        _updater.CleanUpDownloads(newer ? manifest.Version : null);
        if (!newer) return Result("current", UpdateOutcome.UpToDate, $"当前已是最新版本（{Version}）。");
        if (confirmInstall is null && _postponed is { } later && later.Settings == settings && later.Version == manifest.Version)
        {
            var remaining = later.Until - Environment.TickCount64;
            if (remaining > 0) return Result("postponed", UpdateOutcome.Deferred, "已暂缓本次更新。", TimeSpan.FromMilliseconds(remaining));
        }
        UpdateCheck Busy() => Result("busy", UpdateOutcome.Deferred, $"有新版本 {manifest.Version}。正在远程协助，请在会话结束后更新。");
        if (sessionActive())
        {
            AgentLog.Info($"有新版本 {manifest.Version}，等这次远程结束后再升级");
            return Busy();
        }
        if (confirmInstall is not null)
        {
            trace.State("available");
            var confirmed = await confirmInstall(manifest.Version, manifest.Size, ct).WaitAsync(ct);
            ct.ThrowIfCancellationRequested();
            if (!confirmed)
            {
                _postponed = (settings, manifest.Version, Environment.TickCount64 + (long)TimeSpan.FromMinutes(30).TotalMilliseconds);
                return Result("postponed", UpdateOutcome.Deferred, $"已暂缓更新到 {manifest.Version}，可随时再次手动检查。");
            }
            if (sessionActive()) return Busy();
        }

        ct.ThrowIfCancellationRequested();
        AgentLog.Info($"发现新版本 {manifest.Version}（现在是 {Version}），开始下载");
        var downloaded = await _updater.DownloadAsync(server, manifest, ct, trace);
        AgentLog.Info($"新版本 {manifest.Version} 安装包就绪，大小和 SHA-256 核对无误");
        // 服务（applyUpdate）由 ServiceUpdate 核对签名（没有测试开关）；按用户运行的在这里核对，不对就不换
        if (applyUpdate is null) _updater.VerifySigned(downloaded, manifest.Version, Version);

        var installed = await installWhenIdle(manifest.Version, settings, () =>
        {
            trace.Installing();
            if (applyUpdate is not null) applyUpdate(downloaded, manifest.Version, Version);
            else _updater.SwapAndRelaunch(downloaded, Version, Environment.GetCommandLineArgs()[1..]);
            _postponed = null;
        }, ct);
        if (!installed) return Busy();
        return new(UpdateOutcome.Restarting, $"已更新到 {manifest.Version}，正在重新打开。");
    }
}
