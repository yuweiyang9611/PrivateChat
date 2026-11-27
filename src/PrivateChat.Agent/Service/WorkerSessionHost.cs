using System.Security.Cryptography;
using System.Text.Json.Nodes;
using PrivateChat.Agent.Platform;
using PrivateChat.Agent.Session;
using PrivateChat.Agent.Ui;
using PrivateChat.Agent.Video;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent.Service;

/// <summary>
/// 服务模式下的一次远程（<see cref="ISessionHost"/>）：以 SYSTEM 在现在的控制台会话里起一个工作进程（<see cref="SessionWorker"/>），
/// 管道连上后把会话交给它，转发剪贴板（经 ui，也就是界面进程），等它报结束。
/// 剪贴板只在界面进程、工作进程都在现在的控制台会话里时转（切换用户后别把下一个人的剪贴板交给这次远程，见 ConsoleOwnership.OwnsClipboard）。
/// 工作进程起不来、管道断了、进程没了，都算会话结束（原因写清楚，AgentService 会告诉服务器）。
/// </summary>
internal sealed partial class WorkerSessionHost(
    AgentSessionRequest request,
    Func<WorkerStart> startInfo,
    HelperBridgeUi ui,
    string logDir, SecureDesktopGrant initialGrant) : ISessionHost
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(20);

    private readonly TaskCompletionSource<string> _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource _cts = new();
    private Task _run = Task.CompletedTask;
    private LaunchedProcess? _process;
    private PipePeer? _peer;
    /// <summary>工作进程起在哪个 Windows 会话里（还没起时 None）。</summary>
    private volatile uint _session = ConsoleSession.None;
    private int _clipboardRefusedLogged;

    private readonly Lock _authority = new();
    private SecureDesktopGrant _grant = initialGrant;
    private readonly SessionAudit _audit = new(request);

    public async Task RestrictAsync(SecureDesktopGrant limit)
    {
        PipePeer? peer;
        bool end;
        SecureDesktopGrant next;
        lock (_authority)
        {
            next = _grant.Restrict(limit);
            if (next == _grant) return;
            end = _grant.EndsWhenChangedTo(next, Request);
            _grant = next;
            peer = _peer;
        }
        try
        {
            if (peer is not null)
                await peer.CallAsync("restrict", PipePeer.With(next), CallTimeout, _cts.Token);
            if (end) Finish("远程上限已调低");
        }
        catch (Exception ex)
        {
            AgentLog.Warn($"工作进程没有确认新的远程上限：{ex.Message}");
            Finish("工作进程没有确认新的远程上限");
        }
    }

    private volatile AgentSessionRequest _request = request;
    public AgentSessionRequest Request { get => _request; set => _request = value; }
    public Guid Id => Request.SessionId;

    public Task<string> Finished => _finished.Task;

    public void Start() => _run = Task.Run(RunAsync);

    private void Finish(string reason) => _finished.TrySetResult(reason);

    private async Task RunAsync()
    {
        var ct = _cts.Token;
        try
        {
            var session = ConsoleSession.ActiveId();
            if (session == ConsoleSession.None)
            {
                Finish("这台电脑的屏幕正在切换用户，起不来远程");
                return;
            }
            _session = session;
            var template = startInfo();
            _console = ConsoleState.For(template.TestDesktopPath, template.UsePattern);
            _launchLogon = _console.Info(session).LogonTime;
            _dryInputPath = template.DryInputPath;
            CheckConsentBinding(session);
            SessionLockNotice.Changed += OnSessionLock;
            RelockAtStart.WorkerStartedSinceServiceStart = true;
            var pipe = $"PrivateChat.Agent.W.{Convert.ToHexString(RandomNumberGenerator.GetBytes(16))}";
            var process = _process = SessionLauncher.StartAsSystem(session, Environment.ProcessPath!,
                ["--session-worker", pipe, Environment.ProcessId.ToString(), logDir, .. SessionLauncher.CurrentUserOnly ? new[] { "--console" } : []],
                restricted: true,
                environment: new Dictionary<string, string?> { ["DOTNET_BUNDLE_EXTRACT_BASE_DIR"] = Environment.GetEnvironmentVariable("DOTNET_BUNDLE_EXTRACT_BASE_DIR") });
            AgentLog.Info($"远程 {Id}：工作进程 {process.Id}（会话 {session}）");
            using var connect = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connect.CancelAfter(ConnectTimeout);
            PipeChannel channel;
            try
            {
                channel = await PipeChannel.ListenAsync(pipe, PipeChannel.Security(SessionLauncher.SystemAccount), process.Id, connect.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                process.Kill();
                Finish($"工作进程 {ConnectTimeout.TotalSeconds:0} 秒没连上（退出码 {process.ExitCode?.ToString() ?? "还在跑"}）");
                return;
            }
            var peer = new PipePeer(channel, HandleAsync, orderedNotification: "desktop");
            WorkerStart start;
            lock (_authority)
            {
                _peer = peer;
                var (lockGeneration, lockHeld) = SessionLockNotice.Current(session);
                start = template with
                {
                    Request = Request, Grant = _grant, LockGeneration = lockGeneration, LockHeld = lockHeld,
                    AuthoritySeq = _authoritySeq, SecureSuspended = _suspended,
                };
            }
            _audit.Start(start.Grant!);
            var receive = peer.RunAsync(ct);
            await peer.CallAsync("start", PipePeer.With(start), CallTimeout, ct);
            _workerAlive = true;
            _ = LeaseLoopAsync(peer, ct);
            StartLockWatch(_console, ConsoleState.Presence(ui, start.TestDesktopPath));
            var exited = process.WaitForExitAsync(ct);
            await Task.WhenAny(receive, exited);
            _workerAlive = false;
            // 正常结束时工作进程先报 finished（通知）再退出；没报就没了 = 意外
            Finish(process.HasExited ? $"工作进程意外退出（退出码 {process.ExitCode}）" : "和工作进程的管道断了");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            AgentLog.Error($"远程 {Id}：工作进程出错", ex);
            Finish($"起不来工作进程：{ex.Message}");
        }
    }

    private async void OnSessionLock(uint session, long generation, bool held)
    {
        try
        {
            PipePeer? peer;
            lock (_authority) peer = session == _session ? _peer : null;
            if (peer is not null) await peer.NotifyAsync("sessionLock", new JsonObject { ["generation"] = generation, ["held"] = held }, _cts.Token);
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested) { }
        catch (Exception ex) { Finish($"锁屏通知没送到：{ex.Message}"); }
    }

    private async Task<JsonObject?> HandleAsync(string cmd, JsonObject message)
    {
        switch (cmd)
        {
            case "sendSas":
                return SendSecureAttention(message);
            case "secureFrame":
                return new JsonObject { ["see"] = ApprovesFrame(message["kind"] is { } k ? (RemoteDesktopKind)k.GetValue<int>() : RemoteDesktopKind.SecurePrompt) };
            case "desktop":
                OnDesktopReport(message);
                return [];
            case "lockOperating":
                return OnLockOperating();
            case "lockOperated":
                OnLockOperated(message);
                return null;
            case "finished":
                Finish(message["reason"]?.GetValue<string>() ?? "ended");
                return null;
            case "readClipboard":
            {
                var allowed = ClipboardAllowed(message, out var epoch) && OwnsConsole();
                return new JsonObject { ["text"] = allowed ? await ui.ReadClipboardAsync(_session, epoch) : null };
            }
            case "writeClipboard":
            {
                if (ClipboardAllowed(message, out var epoch) && OwnsConsole()) await ui.WriteClipboardAsync(message["text"]?.GetValue<string>() ?? "", _session, epoch);
                return [];
            }
            default:
                throw new InvalidOperationException($"不认识的命令 {cmd}");
        }
    }

    /// <summary>界面进程、工作进程都在现在的控制台会话里（不在的话第一次记一笔）。</summary>
    private bool OwnsConsole()
    {
        var session = _session;
        var helper = ui.AttachedSession;
        var console = ConsoleSession.ActiveId();
        if (ConsoleOwnership.OwnsClipboard(helper, session, console)) return true;
        if (Interlocked.Exchange(ref _clipboardRefusedLogged, 1) == 0)
            AgentLog.Warn($"远程 {Id}：剪贴板不转了——工作进程在会话 {session}，控制台是 {console}，界面进程在 {helper}（这次远程里不再记）");
        return false;
    }

    public async ValueTask DisposeAsync()
    {
        SessionLockNotice.Changed -= OnSessionLock;
        // 先不批新的画面、剪贴板、锁屏上的操作；再请工作进程停下键鼠（quiesce：它报最后一次锁屏上的操作），然后服务按自己看到的决定要不要锁回去，
        // 最后才叫它整个停下（stop 里带上结果，它写进最后的遥测）
        lock (_authority) _closing = true;
        if (_peer is { } quiet && _workerAlive)
        {
            try
            {
                var reply = await quiet.CallAsync("quiesce", null, TimeSpan.FromSeconds(5), CancellationToken.None);
                if (reply["lastOperatedAt"]?.GetValue<long>() is { } at) OnLockOperated(new JsonObject { ["at"] = at });
            }
            catch (Exception ex) { AgentLog.Warn($"远程 {Id}：叫工作进程先停下键鼠没回音：{ex.Message}"); }
        }
        var (unlockedByRemote, relocked) = await FinishLockScreenAsync();
        lock (_authority) _grant = SecureDesktopGrant.None;
        if (_peer is { } peer)
        {
            try
            {
                await peer.CallAsync("stop", new JsonObject { ["unlockedByRemote"] = unlockedByRemote, ["relocked"] = relocked },
                    TimeSpan.FromSeconds(8), CancellationToken.None);
            }
            catch (Exception ex) { AgentLog.Warn($"远程 {Id}：叫工作进程停下没回音：{ex.Message}"); }
        }
        await _cts.CancelAsync();
        if (_process is { } process)
        {
            if (!process.WaitForExit(5000))
            {
                AgentLog.Warn($"远程 {Id}：工作进程 {process.Id} 5 秒没退出，结束它");
                process.Kill();
            }
            process.Dispose();
        }
        try { await _run; }
        catch (Exception) { }
        if (_peer is { } p) await p.Channel.DisposeAsync();
        Finish("stopped");
        _audit.End();
        _cts.Dispose();
    }
}
