using System.ComponentModel;
using System.Diagnostics;
using System.Security.Principal;
using PrivateChat.Agent.Platform;

namespace PrivateChat.Agent.Service;

internal static class ServiceSwitch
{
    internal sealed record Attempt(Guid Id, int Pid, long Created);

    internal static bool? Registered()
    {
#if DEBUG
        if (ServiceDeviceMarker.TestDirectory is { } state) return File.Exists(Path.Combine(state, "installed"));
#endif
        try { return ServiceControl.Registered(ServicePaths.ServiceName); }
        catch (Exception) { return null; }
    }

    internal static bool Pending()
    {
#if DEBUG
        if (ServiceDeviceMarker.TestDirectory is { } state) return File.Exists(Path.Combine(state, "pending"));
#endif
        try { return InstallTransaction.Current().HasValue; }
        catch (Exception) { return true; }
    }

    internal static int? Outcome(Guid id)
    {
#if DEBUG
        if (ServiceDeviceMarker.TestDirectory is { } state)
        {
            var path = Path.Combine(state, id.ToString("N") + ".outcome");
            return File.Exists(path) && int.TryParse(File.ReadAllText(path), out var code) ? code : null;
        }
#endif
        return InstallTransaction.Outcome(id);
    }

    internal static bool RollbackCompleted(Guid id)
    {
#if DEBUG
        if (ServiceDeviceMarker.TestDirectory is not null) return Outcome(id) is > 0 && !Pending();
#endif
        return InstallTransaction.RollbackCompleted(id);
    }

    internal static bool Running()
    {
#if DEBUG
        if (ServiceDeviceMarker.TestDirectory is { } state)
        {
            try
            {
                using var process = Process.GetProcessById(int.Parse(File.ReadAllText(Path.Combine(state, "installed"))));
                return !process.HasExited;
            }
            catch (Exception) { return false; }
        }
#endif
        try { return ServiceControl.State(ServicePaths.ServiceName) == ServiceControl.Running; }
        catch (Win32Exception) { return false; }
    }

    internal static TransferProof? Proof(Guid id, bool currentOnly = true)
    {
#if DEBUG
        if (ServiceDeviceMarker.TestDirectory is { } state)
        {
            var latest = Path.Combine(state, "latest");
            if (currentOnly && (!File.Exists(latest) || File.ReadAllText(latest) != id.ToString("N"))) return null;
            var path = Path.Combine(state, id.ToString("N") + ".proof");
            return File.Exists(path) ? System.Text.Json.JsonSerializer.Deserialize<TransferProof>(File.ReadAllText(path)) : null;
        }
#endif
        // 那一项被改成别的账户也能修改：里面的确认不可信，按没有确认算（服务照常跑，按用户运行的那一方照旧留着凭据）
        try { return InstallTransaction.Proof(id, currentOnly); }
        catch (ProductRegistryException ex)
        {
            AgentLog.Warn($"读不了交接的确认记录，按没有确认算：{ex.Message}");
            return null;
        }
    }

    internal static bool Stopped()
    {
#if DEBUG
        if (ServiceDeviceMarker.TestDirectory is not null) return !Running();
#endif
        return ServiceControl.State(ServicePaths.ServiceName) == ServiceControl.Stopped;
    }

    internal static async Task<HandoverResult> RunAsync(Func<Task<HandoverPayload>> provide, IProgress<string> progress,
        nint ownerHwnd, CancellationToken ct, string? devDirectory = null, Action<Attempt>? identified = null, Func<HandoverPreview>? preview = null,
        Func<ProcessStartInfo, Process?>? launch = null)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var identity = WindowsIdentity.GetCurrent();
        var security = PipeChannel.Security(identity.User!, new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null));
        int startCode = InstallerExit.Failed;
        string launchError = "没有打开管理员安装窗口，请从本机重新运行安装程序。";
        Guid? transaction = null;
        Stopwatch? confirmationWait = null;
        HandoverResult? result = null;
        Process? child;
        string? stateDir = null;
#if DEBUG
        if (devDirectory is not null)
        {
            if (!SessionWorker.TestSeamsAllowed()) return HandoverResult.FromCode(InstallerExit.Usage);
            stateDir = ServiceDeviceMarker.TestDirectory ?? Path.Combine(devDirectory, "service-state");
        }
#endif
        var expected = new TaskCompletionSource<int?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using (var listener = new HandoverListener(security, limit.Token, expected.Task))
        {
            child = await StartAsync(listener.Name);
            if (child is null) return startCode == InstallerExit.Cancelled ? HandoverResult.FromCode(startCode)
                : HandoverResult.FromCode(startCode) with { Message = launchError };
            expected.SetResult(child.Id);
            limit.CancelAfter(TimeSpan.FromSeconds(60));
            if (stateDir is not null)
            {
                transaction = Guid.ParseExact(listener.Name[HandoverEndpoint.Prefix.Length..], "N");
                identified?.Invoke(new(transaction.Value, child.Id, child.StartTime.ToFileTimeUtc()));
            }
            try
            {
                // 等管理员考虑和操作期间，原进程始终持有真正的子进程句柄。
                var exited = child.WaitForExitAsync();
                if (await Task.WhenAny(listener.Connection, exited) == listener.Connection || listener.Connection.IsCompletedSuccessfully)
                {
                    var channel = await listener.Connection;
                    limit.CancelAfter(TimeSpan.FromMinutes(3));
                    bool requested = false;
                    var serving = HandoverPipe.ServeAsync(channel, () =>
                    {
                        Volatile.Write(ref requested, true);
                        limit.CancelAfter(TimeSpan.FromMinutes(5));
                        return provide();
                    }, progress, limit.Token, stateDir is not null ? null : async (name, id, created) =>
                    {
                        var peer = HandoverEndpoint.Parse(name, child.Id.ToString()) ?? throw new HandoverException();
                        await using var reverse = await PipeChannel.ConnectAsync(peer.Name, peer.Pid, TokenImpersonationLevel.Identification, 30_000, limit.Token, exactRights: true);
                        await reverse.SendAsync(new System.Text.Json.Nodes.JsonObject { ["cmd"] = "identity" }, limit.Token);
                        transaction = id;
                        identified?.Invoke(new(id, child.Id, created));
                    }, preview);
                    while (!serving.IsCompleted && !limit.IsCancellationRequested)
                    {
                        if (Volatile.Read(ref requested) && transaction is { } active && Terminal(active)) break;
                        await Task.WhenAny(serving, Task.Delay(200, limit.Token));
                    }
                    if (!serving.IsCompleted) await limit.CancelAsync();
                    result = await serving;
                }
            }
            catch (Exception ex) { AgentLog.Warn($"安装交接中断（{ex.GetType().Name}）"); }
        }
        using var childHandle = child;
        int? outcome = null;
        if (transaction is { } attempt)
        {
            var wait = Stopwatch.StartNew();
            while (wait.Elapsed < TimeSpan.FromSeconds(30) && !ct.IsCancellationRequested)
            {
                if (Terminal(attempt)) break;
                outcome = Outcome(attempt);
                if (outcome != InstallerExit.Ok && child.HasExited && (stateDir is not null || !InstallTransaction.Importing(attempt))) break;
                if (stateDir is not null && result is not null && outcome != InstallerExit.Ok) break;
                if (result is { Committed: false } && !Pending()) break;
                await Task.Delay(200, ct);
            }
            outcome = Outcome(attempt);
        }
        bool Terminal(Guid id)
        {
            var code = Outcome(id);
            if (!code.HasValue) return false;
            if (code == InstallerExit.Ok)
            {
                if (Proof(id) is { Kind: "adopt" } proof && (proof.Rejected || Stopped())) return true;
                confirmationWait ??= Stopwatch.StartNew();
                if (confirmationWait.Elapsed >= TimeSpan.FromSeconds(30)) return true;
            }
            return SwitchRules.Terminal(code, code == InstallerExit.Ok ? Proof(id) : null,
                code != InstallerExit.Ok && !RollbackCompleted(id));
        }
        int code = SwitchRules.FinalCode(result?.Code, outcome, child.HasExited ? child.ExitCode : null);
        bool removed = false;
        try { removed = stateDir is null ? !ServiceControl.Registered(ServicePaths.ServiceName) : !File.Exists(Path.Combine(stateDir, "installed")); }
        catch (Exception) { }
        var final = HandoverResult.FromCode(code, result?.DeviceId, removed) with { ReceiptCode = result?.Code, TransactionOutcome = outcome };
        // 没装成：用提权后那一方说的原因（它记了日志、写了事件日志），不要只剩"没能把设置交给系统服务"这一句
        if (code is not (InstallerExit.Ok or InstallerExit.Cancelled) && result is { Committed: false, Message.Length: > 0 } && result.Code != InstallerExit.Ok)
            final = final with { Message = result.Message };
        return final;

        async Task<Process?> StartAsync(string pipe)
        {
            var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas", ErrorDialogParentHandle = ownerHwnd };
            string[] args = ["--install", "--handover", pipe, Environment.ProcessId.ToString()];
#if DEBUG
            if (devDirectory is not null && SessionWorker.TestSeamsAllowed())
            {
                start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
                start.Environment["PRIVATECHAT_AGENT_TEST_SERVICE_STATE"] = stateDir;
                var consent = Environment.GetEnvironmentVariable("PRIVATECHAT_AGENT_TEST_SERVICE_CONSENT") ?? "ignore";
                args = ["--service-dev", "--source", "pattern", "--dry-input", Path.Combine(devDirectory, "input.jsonl"), "--consent", consent, "--data-dir", devDirectory, "--handover-pipe", pipe, "--handover-pid", Environment.ProcessId.ToString()];
            }
#endif
            foreach (var arg in args) start.ArgumentList.Add(arg);
            try
            {
                return await Task.Run(() =>
                {
                    if (launch is not null) return launch(start);
#if DEBUG
                    if (devDirectory is not null && SessionWorker.TestSeamsAllowed()) return Process.Start(start);
#endif
                    // 托盘也可能从下载目录启动。提权窗口打开期间固定已核对的启动文件。
                    using var source = new FileStream(start.FileName, FileMode.Open, FileAccess.Read, FileShare.Read);
                    Installer.VerifyVersion(source);
                    return Process.Start(start);
                }, ct);
            }
            catch (ReleaseSignatureException) { startCode = InstallerExit.Signature; launchError = InstallerExit.Message(startCode); }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { startCode = InstallerExit.Cancelled; }
            catch (Win32Exception ex) { launchError = $"Windows 无法打开管理员安装窗口（错误 {ex.NativeErrorCode}），请检查安装程序能否在本机打开。"; }
            catch (Exception) { progress.Report(launchError); }
            return null;
        }
    }
}
