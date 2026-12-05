using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using PrivateChat.Agent.Platform;
using PrivateChat.Agent.Ui;
using PrivateChat.Agent.Video;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent.Service;

/// <summary>
/// 服务这边的"界面"（<see cref="IAgentUi"/>）：服务在会话 0，自己没法显示任何东西，托盘、同意窗口、红条、设备码、剪贴板都转给
/// 控制台会话里以登录用户身份跑的界面进程（<see cref="HelperProcess"/>）。界面进程由 <see cref="HelperSupervisor"/> 起、看着、掉了重起。
/// - 状态类的（托盘状态、设备码、连不上的原因、红条）记下最后一次的，界面进程（重新）连上时补发——它晚到、重启过都不会漏；
///   自动升级的"正在更新"也补发最后一条，但结束的那一步只给一次、太久以前的不给（见 <see cref="UpdateDisplayReplay"/>）；
/// - 同意：只等选中的控制台会话里的界面进程，连上或重启也只用剩下的时间，请求取消时叫它收起窗口；
/// - 设置：服务的服务器地址决定它装哪个版本（以 SYSTEM 运行），不能让普通用户改——这里不问界面进程，等管理员设置（<see cref="Setup"/>）。
/// </summary>
internal sealed partial class HelperBridgeUi : IAgentUi
{
    private readonly Session.ConsoleHelper<PipePeer> _helper = new();
    private (AgentState State, string Detail) _state = (AgentState.Connecting, "正在启动");
    private (string? Code, string? Server) _deviceCode;
    private (ConnectionProblem? Problem, string? Server) _problem;
    private AgentSessionRequest? _banner;
    private sealed record Setting(string Text, string? Requester, TaskCompletionSource Saved);
    private readonly Channel<Setting> _setup = Channel.CreateUnbounded<Setting>();
    private Setting? _activeSetting;

    public event Action? DisconnectRequested;
    public event Action? SetupRequested;

    /// <summary>托盘上现在写的状态（管理管道的 status 用）。</summary>
    public string State => $"{_state.State}：{_state.Detail}";

    /// <summary>界面进程最近报的显示器（物理像素）；还没报过时空。</summary>
    public IReadOnlyList<ScreenInfo> Screens { get; private set; } = [];

    /// <summary>显示器变了（界面进程报的）。</summary>
    public event Action? DisplayChanged;

    /// <summary>连着的界面进程在哪个 Windows 会话里（没连着时 <see cref="ConsoleSession.None"/>）。服务转剪贴板之前要对一下（见 WorkerSessionHost）。</summary>
    public uint AttachedSession => _helper.Current.Session;

    /// <summary>界面进程连上了（peer，在 session 会话里）或断了（null）。连上时把记着的状态补发过去。</summary>
    public void Attach(PipePeer? peer, uint session)
    {
        _helper.Attach(session, peer);
        if (peer is null) return;
        Notify("secureDesktop", new JsonObject { ["ceiling"] = Volatile.Read(ref _ceiling) });
        Notify("setState", new JsonObject { ["state"] = _state.State.ToString(), ["detail"] = _state.Detail });
        if (_deviceCode.Code is not null) Notify("showDeviceCode", new JsonObject { ["code"] = _deviceCode.Code, ["server"] = _deviceCode.Server });
        if (_problem.Problem is not null) Notify("showConnectionProblem", new JsonObject { ["problem"] = PipePeer.With(_problem.Problem), ["server"] = _problem.Server });
        if (_banner is not null) Notify("showBanner", new JsonObject { ["request"] = PipePeer.With(_banner) });
        lock (_updateGate)
            if (_update.ForReplay(Environment.TickCount64) is { } update) SendUpdate(peer, update);
        ReplayNotice(session);
    }

    private readonly UpdateDisplayReplay _update = new();
    private readonly Lock _updateGate = new();

    /// <summary>
    /// 自动升级到哪一步了（AgentService 在升级时调；新版本刚换上时 AgentServiceHost 调一次 Done）：发给连着的界面进程，
    /// 记下最后一条，界面进程（重新）连上时补发。锁住"记下 + 交给管道"：和补发的那条不会前后颠倒（管道按交进去的先后写）。
    /// </summary>
    public void ShowUpdate(UpdateDisplay update)
    {
        lock (_updateGate)
        {
            _update.Record(update, Environment.TickCount64);
            SendUpdate(Peer, update);
        }
    }

    private void SendUpdate(PipePeer? peer, UpdateDisplay update)
    {
        if (peer is null) return;
        _ = Send();

        async Task Send()
        {
            try
            {
                await peer.NotifyAsync(UpdateDisplayMessage.Command, UpdateDisplayMessage.Body(update), CancellationToken.None);
                _update.Delivered(update);
            }
            catch (Exception ex) { AgentLog.Warn($"发给界面进程失败（{UpdateDisplayMessage.Command}）：{ex.Message}"); }
        }
    }

    private readonly ServiceUpdateCheck _updateCheck = new();

    /// <summary>
    /// 托盘"检查更新…"要跑的手动检查（AgentServiceHost 接上 AgentService.CheckForUpdateAsync）：不再问"立即升级"——人点了菜单就是要升级；
    /// 别的规矩照旧（正在远程、正在设置时推迟，只装签过名的版本，见 ServiceUpdate）。
    /// </summary>
    public Func<IProgress<UpdateProgress>, CancellationToken, Task<string>>? CheckUpdate { get; set; }

    /// <summary>界面进程发来的通知（断开、显示器、取消检查更新）和请求（检查更新）。</summary>
    public Task<JsonObject?> HandleAsync(string cmd, JsonObject message)
    {
        switch (cmd)
        {
            case "disconnect":
                DisconnectRequested?.Invoke();
                break;
            case ServiceUpdateCheck.Request:
                // 不读请求里的任何字段：版本、地址都由服务自己的配置和服务器上的清单决定
                return CheckUpdateAsync();
            case ServiceUpdateCheck.Cancel:
                _updateCheck.CancelRunning();
                break;
            case "screens":
                Screens = [.. (message["screens"]?.AsArray() ?? []).Select((s, i) => new ScreenInfo(i,
                    new Rectangle(s!["x"]!.GetValue<int>(), s["y"]!.GetValue<int>(), s["width"]!.GetValue<int>(), s["height"]!.GetValue<int>()),
                    s["primary"]?.GetValue<bool>() ?? false, s["device"]?.GetValue<string>()))];
                DisplayChanged?.Invoke();
                break;
            default:
                throw new InvalidOperationException($"不认识的命令 {cmd}");
        }
        return Task.FromResult<JsonObject?>(null);
    }

    /// <summary>检查更新：进度发给连着的界面进程（窗口在那边），回答是给人看的一句话。</summary>
    private async Task<JsonObject?> CheckUpdateAsync()
    {
        AgentLog.Info("托盘上点了检查更新");
        return await _updateCheck.RunAsync(CheckUpdate, progress => Notify(ServiceUpdateCheck.Progress, ServiceUpdateCheck.ProgressBody(progress)));
    }

    /// <summary>
    /// 管理员（安装程序、--configure，经管理管道）给的配置串：交给 AskSetupAsync，并叫 AgentService 重新设置（它在等的话直接拿到）。
    /// 界面进程那边的"重新设置"不走这里（普通用户不能改服务器地址），它自己以管理员身份起 --configure。
    /// </summary>
    public Task AdminSetup(string text, string? requester = null)
    {
        // 先叫"重新设置"再交配置串：AgentService 正在等配置串时"重新设置"什么都不做（同步就判断完了），配置串到了它直接拿去用；
        // 连着服务器时先被打断、回到等配置串，再拿到这一份。反过来的话，等着的那边拿到配置串刚开始登记就被"重新设置"打断，又回去干等
        while (_setup.Reader.TryRead(out var old)) old.Saved.TrySetCanceled();
        SetupRequested?.Invoke();
        var setting = new Setting(text, requester, new(TaskCreationOptions.RunContinuationsAsynchronously));
        _setup.Writer.TryWrite(setting);
        return setting.Saved.Task;
    }

    private PipePeer? Peer => _helper.Current.Peer;

    private void Notify(string cmd, JsonObject body)
    {
        if (Peer is not { } peer) return;
        _ = Send();

        async Task Send()
        {
            try { await peer.NotifyAsync(cmd, body, CancellationToken.None); }
            catch (Exception ex) { AgentLog.Warn($"发给界面进程失败（{cmd}）：{ex.Message}"); }
        }
    }

    public async Task<string?> AskSetupAsync(string? error, CancellationToken ct)
    {
        if (error is { Length: > 0 }) AgentLog.Warn($"配置无效：{error}");
        AgentLog.Info("等管理员设置服务器（安装程序或\"重新设置\"）");
        _activeSetting = await _setup.Reader.ReadAsync(ct);
        return _activeSetting.Text;
    }

    internal AgentConfig SaveSetting(AgentConfig existing, HandoverPayload payload, string directory)
    {
        var setting = _activeSetting ?? throw new IOException("找不到这次设置。");
        try
        {
            using var guard = setting.Requester is null ? null : SafeDirectory.TransactionLock(Guid.Empty, wait: false);
            var owner = setting.Requester is null ? existing.OwnerSid : InstallTransaction.ReadOwner();
            if (setting.Requester is not null && existing.HasServer && !ImportRules.SameServer(existing.ServerUrl, payload.ServerUrl))
                owner = setting.Requester;
            var config = ImportRules.Merge(existing, payload with { RequesterSid = setting.Requester }, Dpapi.Protect, replace: true);
            config.OwnerSid = owner;
            if (setting.Requester is not null) InstallTransaction.PrepareSetup(config);
            var path = Path.Combine(directory, "config.json");
            using (var file = new FileStream(path + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None))
            {
                config.Save(file);
                file.Flush(true);
            }
            SafeDirectory.Replace(path + ".tmp", path);
            if (setting.Requester is not null) InstallTransaction.CompleteSetup(required: true);
            setting.Saved.TrySetResult();
            return config;
        }
        catch (Exception ex) { setting.Saved.TrySetException(ex); throw; }
        finally { _activeSetting = null; }
    }

    public void ShowDeviceCode(string? code, string? serverUrl)
    {
        _deviceCode = (code, serverUrl);
        Notify("showDeviceCode", new JsonObject { ["code"] = code, ["server"] = serverUrl });
    }

    public void SetState(AgentState state, string detail)
    {
        _state = (state, detail);
        Notify("setState", new JsonObject { ["state"] = state.ToString(), ["detail"] = detail });
    }

    public void ShowConnectionProblem(ConnectionProblem? problem, string? serverUrl)
    {
        _problem = (problem, serverUrl);
        Notify("showConnectionProblem", new JsonObject { ["problem"] = problem is null ? null : PipePeer.With(problem), ["server"] = serverUrl });
    }

    public async Task<bool?> AskConsentAsync(AgentSessionRequest request, CancellationToken ct)
        => (await AskConsentAsync(request, false, ConsoleSession.ActiveId(), ct))?.Accept;

    public Task<ConsentAnswer?> AskConsentAsync(AgentSessionRequest request, bool offerUac, CancellationToken ct)
        => AskConsentAsync(request, offerUac, ConsoleSession.ActiveId(), ct);

    /// <summary>
    /// 只问 session 会话里的界面进程（界面进程重连了接着等，用剩下的时间）。回答回来时控制台已经不是这个会话、
    /// 或者界面进程换了，这次回答不算（再问换上来的那一个）。勾选"也允许处理管理员确认"只对回答的这个人、这一次登录算。
    /// </summary>
    internal async Task<ConsentAnswer?> AskConsentAsync(AgentSessionRequest request, bool offerUac, uint session, CancellationToken ct)
    {
        if (session == ConsoleSession.None)
        {
            AgentLog.Info($"{request.ControllerName} 请求远程，但这台电脑前没有登录的人，没人能点同意");
            return null;
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, request.ExpiresInSeconds)));
        ct = deadline.Token;
        while (!ct.IsCancellationRequested && session == ConsoleSession.ActiveId())
        {
            var (peer, changed) = await _helper.WaitAsync(session, ct);
            if (session != ConsoleSession.ActiveId()) return null;
            try
            {
                var reply = await peer.CallAsync("askConsent", new JsonObject { ["request"] = PipePeer.With(request), ["offerUac"] = offerUac },
                    TimeSpan.FromSeconds(Math.Max(1, request.ExpiresInSeconds)), ct);
                if (PeerIn(session) != peer || session != ConsoleSession.ActiveId()) continue;
                if (reply["answer"]?.GetValue<bool?>() is not { } accept) return null;
                var allowUac = accept && offerUac && reply["allowUac"]?.GetValue<bool>() == true;
                return new(accept, allowUac, session, allowUac ? ConsoleSession.Info(session).LogonTime : null);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // 请求取消了（对方取消、超时、改用 PIN）：叫界面进程收起窗口。不能用 ct.Register 发：取消时先跑的是 CallAsync 里等回答的那个回调，
                // 它让这里接着往下走、把后注册的回调撤掉了，通知就发不出去
                if (PeerIn(session) == peer) Notify("cancelConsent", new JsonObject { ["sessionId"] = request.SessionId.ToString() });
                return null;
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or PipeCallException)
            {
                AgentLog.Warn($"同意窗口没有回答（{ex.GetType().Name}）");
                if (ex is PipeCallException && PeerIn(session) == peer) return null;
                await changed.WaitAsync(ct);
            }
        }
        return null;
    }

    private int _ceiling;
    public void SecureDesktopChanged(SecureDesktopLevel level)
    {
        Volatile.Write(ref _ceiling, (int)level);
        Notify("secureDesktop", new JsonObject { ["ceiling"] = (int)level });
    }

    public void ShowBanner(AgentSessionRequest? request)
    {
        _banner = request;
        Notify("showBanner", new JsonObject { ["request"] = request is null ? null : PipePeer.With(request) });
    }

    public Task<string?> ReadClipboardAsync() => ReadClipboardAsync(Peer, null);

    public Task WriteClipboardAsync(string text) => WriteClipboardAsync(text, Peer, ClipboardEpoch);

    /// <summary>只经 session 会话里的界面进程读（界面进程刚好换成了别的会话的就不读）。</summary>
    public Task<string?> ReadClipboardAsync(uint session) => ReadClipboardAsync(PeerIn(session), null);
    /// <summary>同上，带着放行时取的作废编号：界面进程真读之前对一次，这中间换了界面就不读。</summary>
    public Task<string?> ReadClipboardAsync(uint session, int epoch) => ReadClipboardAsync(PeerIn(session), epoch);

    /// <summary>只经 session 会话里的界面进程写。</summary>
    public Task WriteClipboardAsync(string text, uint session) => WriteClipboardAsync(text, PeerIn(session), ClipboardEpoch);
    /// <summary>同上，带着放行时取的作废编号（不在发出去的时候再取：那时可能已经换成了新的编号）。</summary>
    public Task WriteClipboardAsync(string text, uint session, int epoch) => WriteClipboardAsync(text, PeerIn(session), epoch);

    private PipePeer? PeerIn(uint session)
    {
        var current = _helper.Current;
        return current.Session == session ? current.Peer : null;
    }

    private static async Task<string?> ReadClipboardAsync(PipePeer? peer, int? epoch)
    {
        if (peer is null) return null;
        var body = epoch is { } e ? new JsonObject { ["epoch"] = e } : null;
        return (await peer.CallAsync("readClipboard", body, TimeSpan.FromSeconds(5), CancellationToken.None))["text"]?.GetValue<string>();
    }

    private static async Task WriteClipboardAsync(string text, PipePeer? peer, int epoch)
    {
        if (peer is null) return;
        // 带上放行时的作废编号：界面进程写之前对一次，之间换了界面（InvalidateClipboard）就不写
        await peer.CallAsync("writeClipboard", new JsonObject { ["text"] = text, ["epoch"] = epoch }, TimeSpan.FromSeconds(5), CancellationToken.None);
    }
}

/// <summary>
/// 让控制台会话里一直有一个界面进程：有人登录着就以他的身份起 --helper，连上管道（只给 SYSTEM 和这个用户，核对进程号和会话号）；
/// 它退出了、崩了就过一会儿再起（1、2、5、10、30 秒）；切换用户、注销、换了控制台会话就收掉旧的、给新会话起一个。
/// 没人登录（登录界面）时不起。
/// </summary>
internal sealed class HelperSupervisor(HelperBridgeUi bridge, IReadOnlyList<string> extraArgs)
{
    private static readonly int[] BackoffSeconds = [1, 2, 5, 10, 30];

    public async Task RunAsync(ChannelReader<ServiceHost.SessionChange> changes, CancellationToken ct)
    {
        var failures = 0;
        while (!ct.IsCancellationRequested)
        {
            var session = ConsoleSession.ActiveId();
            if (session == ConsoleSession.None || ConsoleSession.UserName(session) is null)
            {
                await WaitForChange(changes, TimeSpan.FromSeconds(2), ct);
                continue;
            }
            var startedAt = Environment.TickCount64;
            try
            {
                await RunHelperAsync(session, changes, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                AgentLog.Warn($"界面进程（会话 {session}）：{ex.Message}");
            }
            finally
            {
                bridge.Attach(null, ConsoleSession.None);
            }
            // 跑了一分钟以上的算正常退出（注销、切换用户），从头计；一起来就掉的越等越久
            failures = Environment.TickCount64 - startedAt > 60_000 ? 0 : failures + 1;
            if (failures > 0) await WaitForChange(changes, TimeSpan.FromSeconds(BackoffSeconds[Math.Min(failures, BackoffSeconds.Length) - 1]), ct);
        }
    }

    /// <summary>起一个界面进程、连上、等到它退出 / 管道断了 / 控制台会话换了。</summary>
    private async Task RunHelperAsync(uint session, ChannelReader<ServiceHost.SessionChange> changes, CancellationToken ct)
    {
        var user = SessionUser(session);
        var pipe = $"PrivateChat.Agent.H.{session}.{Convert.ToHexString(RandomNumberGenerator.GetBytes(16))}";
        using var process = SessionLauncher.StartAsUser(session, Environment.ProcessPath!, ["--helper", pipe, Environment.ProcessId.ToString(), .. extraArgs]);
        AgentLog.Info($"界面进程 {process.Id}（会话 {session}）");
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            using var connect = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
            connect.CancelAfter(TimeSpan.FromSeconds(30));
            PipeChannel channel;
            try
            {
                channel = await PipeChannel.ListenAsync(pipe, PipeChannel.Security(PipeChannel.LocalSystem, user), process.Id, connect.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException($"30 秒没连上（退出码 {process.ExitCode?.ToString() ?? "还在跑"}）");
            }
            await using (channel)
            {
                var peer = new PipePeer(channel, bridge.HandleAsync);
                var receive = peer.RunAsync(stop.Token);
                bridge.Attach(peer, session);
                var moved = WatchConsole(session, changes, stop.Token);
                await Task.WhenAny(receive, moved, process.WaitForExitAsync(stop.Token));
                if (moved.IsCompletedSuccessfully)
                {
                    AgentLog.Info($"控制台会话换了，收掉会话 {session} 的界面进程");
                    try { await peer.NotifyAsync("quit", null, CancellationToken.None); }
                    catch (Exception) { }
                }
            }
        }
        finally
        {
            await stop.CancelAsync();
            if (!process.WaitForExit(3000)) process.Kill();
        }
    }

    /// <summary>控制台会话不再是 session（换人、注销后没人了）时完成。</summary>
    private static async Task WatchConsole(uint session, ChannelReader<ServiceHost.SessionChange> changes, CancellationToken ct)
    {
        while (true)
        {
            await WaitForChange(changes, TimeSpan.FromSeconds(2), ct);
            var now = ConsoleSession.ActiveId();
            if (now == ConsoleSession.None) continue; // 正在切换：等它定下来
            if (now != session || ConsoleSession.UserName(session) is null) return;
        }
    }

    private static async Task WaitForChange(ChannelReader<ServiceHost.SessionChange> changes, TimeSpan timeout, CancellationToken ct)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(timeout);
        try
        {
            await changes.ReadAsync(wait.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        catch (ChannelClosedException) { await Task.Delay(timeout, ct); }
    }

    private static SecurityIdentifier SessionUser(uint session)
    {
        if (SessionLauncher.CurrentUserOnly) return SessionLauncher.SystemAccount;
        using var identity = SessionLauncher.UserIdentity(session);
        return identity.User ?? throw new InvalidOperationException("拿不到登录用户的 SID");
    }
}
