using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using PrivateChat.Agent.Platform;
using PrivateChat.Agent.Service;

namespace PrivateChat.Agent.Ui;

// 只管还没配对的进程。交设置时让出托盘和快捷键，服务没接手就恢复。
internal sealed class FirstRunInstall : IDisposable
{
    internal const bool EntryPointsEnabled = true;
    internal static bool Enabled =>
        SessionWorker.TestSeamsAllowed() && Environment.GetEnvironmentVariable("PRIVATECHAT_AGENT_SERVICE_SWITCH") is { Length: > 0 } toggle
            ? toggle == "1"
            : EntryPointsEnabled;

    private static readonly TimeSpan CheckLimit = TimeSpan.FromSeconds(2);
    private readonly bool _existing;
    private readonly string _dataDir;
    private readonly string? _devDirectory;
    private readonly TaskCompletionSource<bool> _verify = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task<(FirstRunOffer Offer, FirstRunSource? Source)>? _source;
    private int _switching;

    internal FirstRunInstall(string dataDir, string? devDirectory = null, bool existing = false)
    {
        _existing = existing;
        _dataDir = dataDir;
        _devDirectory = devDirectory;
        if (Enabled && devDirectory is null) _source = Task.Run(OpenSource);
    }

    internal bool Switching => Volatile.Read(ref _switching) != 0;

    internal async Task<FirstRunOffer> CheckAsync(bool isReset, CancellationToken ct)
    {
        if (!Enabled) return FirstRunOffer.Disabled;
        try
        {
            return await Task.Run(async () =>
            {
                var state = CheckState(isReset: isReset);
                if (state != FirstRunOffer.Offer || _devDirectory is not null) return state;
                if (_source is not { } opening) return FirstRunOffer.Disabled;
                _verify.TrySetResult(true);
                var (offer, source) = await opening;
                return source is null ? offer : CheckSource(source, Environment.ProcessPath!);
            }, ct).WaitAsync(CheckLimit, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 核对条件出错就是"不提供"，记下来；不让它把托盘带崩
            AgentLog.Warn($"没能核对装成系统服务的条件，这次不提供：{ex.GetType().Name}：{ex.Message}");
            return FirstRunOffer.CheckFailed;
        }
    }

    internal static bool TryPayload(string text, out HandoverPayload? payload)
    {
        payload = null;
        if (text.Length > FirstRunRules.MaxSetupChars || !AgentConfig.TryParseSetup(text, out var url, out var id, out var secret)) return false;
        try
        {
            payload = new HandoverPayload(1, "setup", url, id ?? "", secret ?? "", null, null, null).Validate();
            return true;
        }
        catch (HandoverException) { return false; }
    }

    /// <summary>Reason：没装成时给人看的一小句原因（装成了、被拒绝了没有）。</summary>
    internal async Task<(FirstRunOutcome Outcome, FirstRunOffer? Refusal, string? Reason)> RunAsync(string text, nint owner, CancellationToken ct)
    {
        if (!TryPayload(text, out _)) return (FirstRunOutcome.Stuck, FirstRunOffer.CheckFailed, null);
        if (Interlocked.Exchange(ref _switching, 1) != 0) return (FirstRunOutcome.Stuck, FirstRunOffer.Busy, null);

        bool retiring = false;
        FirstRunOffer? refusal = null;
        try
        {
            HandoverResult result;
            try
            {
                var coordinator = SwitchCoordinator.Active ?? new SwitchCoordinator(_dataDir,
                    _devDirectory is null ? [] : ["--headless", "--switch-dev", _devDirectory]);
                result = await Task.Run(() => coordinator.SwitchAsync(text, owner, start => Launch(start, ct, out refusal), ct), ct);
            }
            catch (Exception ex)
            {
                AgentLog.Warn($"首次安装中断（{ex.GetType().Name}）");
                result = HandoverResult.FromCode(InstallerExit.HandoverFailed);
            }

            if (refusal is not null) return (FirstRunOutcome.Stuck, refusal, null);
            retiring = true;
            if (result.Committed) return (FirstRunOutcome.Committed, null, null);
            var reason = FirstRunRules.FailureReason(result.Code, result.ReceiptCode, result.Message);
            AgentLog.Warn($"首次运行没装成系统服务：{result.Message}");
            bool noService, noTransaction;
            try
            {
                noService = !ServiceRegistered();
                // 事务开始后，公开的当前编号即使恢复完成也会留下。
                noTransaction = result.PayloadRequested && result.ReceiptCode is > InstallerExit.Ok and < InstallerExit.RollbackIncomplete
                    && result.ReceiptCode != InstallerExit.Cancelled
                    && _devDirectory is null && result.TransactionOutcome is null && InstallTransaction.Current() is null;
            }
            catch (Exception) { return (FirstRunOutcome.Stuck, null, reason); }

            var outcome = FirstRunRules.Outcome(result, noService, result.PayloadRequested, result.ReceiptCode, result.TransactionOutcome, noTransaction);
            retiring = outcome == FirstRunOutcome.Stuck;
            return (outcome, null, reason);
        }
        finally
        {
            if (!retiring) Volatile.Write(ref _switching, 0);
        }

    }

    internal Process? Launch(ProcessStartInfo start, CancellationToken ct, out FirstRunOffer? refusal)
    {
        refusal = null;
        FirstRunOffer check;
        try
        {
            check = CheckState(starting: true);
            if (check == FirstRunOffer.Offer && _devDirectory is null)
            {
                // 签过的文件一直开着。真正调用 Windows 前，再用新句柄核对一次。
                check = _source is { IsCompletedSuccessfully: true } opening && opening.Result.Source is { } source
                    ? CheckSource(source, start.FileName) : FirstRunOffer.BadSignature;
            }
            // 查磁盘可能花时间，最后再看一次是不是还在本机。
            if (check == FirstRunOffer.Offer && !AtConsole()) check = FirstRunOffer.NotConsole;
            ct.ThrowIfCancellationRequested();
        }
        catch (Exception) { check = FirstRunOffer.CheckFailed; }
        if (check == FirstRunOffer.Offer)
        {
            var child = Process.Start(start);
            if (child is not null) Dispose();
            return child;
        }
        refusal = check;
        return null;
    }

    [UnconditionalSuppressMessage("SingleFile", "IL3000", Justification = "Location 为空正是要检查的单文件特征。")]
    private static bool SingleFile => string.IsNullOrEmpty(typeof(FirstRunInstall).Assembly.Location);

    private async Task<(FirstRunOffer Offer, FirstRunSource? Source)> OpenSource()
    {
        FirstRunSource? source = null;
        try
        {
            var check = CheckState();
            if (check != FirstRunOffer.Offer) return (check, null);
            var path = Environment.ProcessPath!;
            source = FirstRunSource.Open(path);
            check = CheckSource(source, path);
            if (check != FirstRunOffer.Offer) return (check, null);
            if (!await _verify.Task.ConfigureAwait(false)) return (FirstRunOffer.Disabled, null);
            check = CheckState(signed: source.Verify().Version == AgentService.Version);
            if (check != FirstRunOffer.Offer) return (check, null);
            var verified = source;
            source = null;
            return (FirstRunOffer.Offer, verified);
        }
        catch (Exception ex) when (ex is ReleaseSignatureException or IOException or UnauthorizedAccessException
            or System.Security.Cryptography.CryptographicException or InvalidDataException)
        {
            return (FirstRunOffer.BadSignature, null);
        }
        catch (Exception) { return (FirstRunOffer.CheckFailed, null); }
        finally { source?.Dispose(); }
    }

    private FirstRunOffer CheckState(bool starting = false, bool signed = true, bool isReset = false)
    {
        var single = _devDirectory is not null || (SingleFile && Environment.ProcessPath is not null);
        var (drive, substituted) = single && _devDirectory is null
            ? FirstRunSource.PathDrive(Environment.ProcessPath!) : (DriveType.Fixed, false);
        var available = FirstRunRules.Availability(Enabled, false, isReset, single, signed, ServiceRegistered(),
            AtConsole(), drive, substituted, Switching && !starting);
        if (available != FirstRunOffer.Offer) return available;
        AgentConfig config;
        try { config = AgentConfig.Parse(File.ReadAllText(Path.Combine(_dataDir, "config.json"))); }
        catch (FileNotFoundException) { config = new(); }
        catch (DirectoryNotFoundException) { config = new(); }
        if (_existing) return config.HasServer && config.DeviceId.HasValue && config.DeviceTokenProtected.Length > 0
            ? FirstRunOffer.Offer : FirstRunOffer.NotPaired;
        return FirstRunRules.Availability(Enabled, config.HasServer || config.DeviceTokenProtected.Length > 0,
            false, single, true, false, true, drive, substituted, false);
    }

    private static FirstRunOffer CheckSource(FirstRunSource source, string path)
    {
        var drive = source.VolumeDrive();
        var location = FirstRunRules.DriveAvailability(drive, substituted: false);
        if (location != FirstRunOffer.Offer) return location;
        return source.MatchesPath() ? FirstRunOffer.Offer : FirstRunOffer.SourceChanged;
    }

    private bool AtConsole()
    {
        if (_devDirectory is not null) return SessionWorker.TestSeamsAllowed();
        var session = ConsoleSession.CurrentProcessSession();
        return session != ConsoleSession.None && session == ConsoleSession.ActiveId() && !Telemetry.HardwareInfo.RemoteDesktopSession();
    }

    private bool ServiceRegistered()
    {
#if DEBUG
        if (_devDirectory is not null && SessionWorker.TestSeamsAllowed())
            return File.Exists(Path.Combine(ServiceDeviceMarker.TestDirectory ?? Path.Combine(_devDirectory, "service-state"), "installed"));
#endif
        return ServiceControl.Registered(ServicePaths.ServiceName);
    }

    public void Dispose()
    {
        var source = Interlocked.Exchange(ref _source, null);
        if (source is null) return;
        _verify.TrySetResult(false);
        if (source.IsCompletedSuccessfully) source.Result.Source?.Dispose();
        else _ = CloseWhenReadyAsync(source);

        static async Task CloseWhenReadyAsync(Task<(FirstRunOffer, FirstRunSource?)> opening)
        {
            var (_, file) = await opening.ConfigureAwait(false);
            file?.Dispose();
        }
    }
}
