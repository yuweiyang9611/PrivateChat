using System.Collections.Frozen;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Http.Connections.Client;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Win32;
using PrivateChat.Agent.Audio;
using PrivateChat.Agent.Input;
using PrivateChat.Agent.Session;
using PrivateChat.Agent.Telemetry;
using PrivateChat.Agent.Ui;
using PrivateChat.Agent.Video;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent;

/// <summary>
/// 装成系统服务时换掉的几样（见 Service/AgentServiceHost）：远程在哪儿跑（SYSTEM 工作进程）、硬件探测在哪儿做（控制台会话）、
/// 显示器从哪儿来（界面进程报的：服务在会话 0 里看不到真显示器）、新版本怎么换（交给 --apply-update 换文件、重启服务）。都是 null 就是普通模式。
/// </summary>
internal sealed record AgentHooks(
    Func<AgentSessionRequest, ServerInfo, SessionFinalTarget?, ISessionHost>? SessionFactory = null,
    TelemetryEnvironment? Telemetry = null,
    Func<IReadOnlyList<ScreenInfo>>? Screens = null,
    Action<string, string, string>? ApplyUpdate = null,
    Func<IReadOnlyList<string>>? Features = null,
    Func<SecureDesktopLevel>? LocalCeiling = null,
    Action<Guid?>? DeviceChanged = null,
    Func<Service.ConsoleLogin?, bool>? AskBeforeActive = null,
    Func<AgentConfig, ServerInfo, bool, bool>? RecordConnection = null,
    Func<uint, Service.ConsoleLogin>? ConsoleIdentity = null);

/// <summary>启动参数（Program 解析命令行）。</summary>
public sealed record AgentOptions(string DataDir, string DeviceName, bool UsePattern, string? DryInputPath, bool Headless, bool BusyPattern = false);

/// <summary>
/// Agent 的主流程：
/// 没配置 → 要配置串；没令牌 → 设备码登记；有令牌 → 连 /hubs/agent 等远程请求（弹窗征求同意 / 无人值守直接开始），
/// 会话期间显示红条，本机随时可以断开。令牌被吊销 → 回到设备码登记。
/// </summary>
public sealed partial class AgentService
{
    public static string Version => PretendVersion ?? typeof(AgentService).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0";
    /// <summary>自动化测试用（--pretend-version，只在 PRIVATECHAT_AGENT_TEST=1 时生效）：假装自己是个旧版本，好触发自动升级。</summary>
    public static string? PretendVersion { get; set; }
    /// <summary>自动升级换好了新版本、新版本已经起来：这个进程该退出了（Program 收到后结束运行）。</summary>
    public event Action? RestartRequested;

    private readonly AgentOptions _options;
    private readonly IAgentUi _ui;
    private readonly InputController _input;
    private readonly RegistrationPoll _registrationPoll = new();
    private readonly HashSet<Task> _requests = [];
    private readonly ConsentReplies<SessionInfo> _submitted = new();
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly AgentUpdateScheduler _updates;
    private readonly SemaphoreSlim _updateGate = new(1, 1);
    private readonly CancellationTokenSource _stopping = new();
    /// <summary>正在换版本或交给服务、自己正要退出：新来的请求不接了（新版本连上服务器时会收到补发的）。</summary>
    private volatile bool _updating;
    private AgentConfig _config;
    internal Guid? PairedDeviceId => _config.DeviceToken.Length > 0 ? _config.DeviceId : null;

    internal void NotifyDeviceChanged(Guid? id)
    {
        try { _hooks.DeviceChanged?.Invoke(id); }
        catch (Exception ex) { AgentLog.Warn($"没能记录服务的设备编号：{ex.Message}"); }
    }
    private ServerInfo? _server;
    private readonly RunnerTeardown _teardown = new();
    private ISessionHost? _runner;
    private readonly AgentHooks _hooks;
    /// <summary>现在连着的 hub（显示器变了要重报）。</summary>
    private volatile HubConnection? _hub;
    private (AgentState State, string Detail) _connectionState = (AgentState.Connecting, "正在连接");
    private CancellationTokenSource? _consent;
    private Guid? _consentFor;
    private Guid? _activeConsent;
    internal Service.ConsoleLogin? SessionLogin { get; private set; }
    internal uint? SessionConsole { get; private set; }
    private CancellationTokenSource? _reset;
    /// <summary>主循环正在等配置串（<see cref="IAgentUi.AskSetupAsync"/>）：这时"重新设置"没什么可重来的，<see cref="RequestSetupAsync"/> 什么都不做。</summary>
    private volatile bool _askingSetup;
    /// <summary>最近结束的会话：迟到的"开始"通知（同意之后对方立刻挂了、重连补发）不再开红条。</summary>
    private readonly Queue<Guid> _endedOrder = new();
    private readonly HashSet<Guid> _ended = [];
    /// <summary>上一次记进日志的连接问题，和它之后又重复了几次。</summary>
    private string? _lastProblem;
    private int _sameProblem;
    private string? _transportLogged;
    /// <summary>遥测里"这台电脑的硬件和能力"：连上服务器就报（要探测先在子进程里探测）。关了遥测是 null。</summary>
    private readonly HardwareTelemetry? _telemetry;
    /// <summary>连接记录：每次连服务器、每次掉线、每次下载安装包都记在本地，连上了补报（弱网时好知道是怎么断的）。关了遥测是 null。</summary>
    private readonly ConnectionJournal? _connectionLog;
    private readonly ConnectionLogReporter? _connectionLogReporter;
    private readonly SessionFinalJournal? _finalJournal;
    private volatile SessionFinalSender? _finalSender;

    public AgentService(AgentOptions options, IAgentUi ui) : this(options, ui, new AgentHooks()) { }

    internal AgentService(AgentOptions options, IAgentUi ui, AgentHooks hooks)
    {
        _options = options;
        _ui = ui;
        _hooks = hooks;
        ClearLocalConsent();
        _input = new InputController(options.DryInputPath is { } path ? new DryRunInputSink(path) : new SendInputSink());
        _config = AgentConfig.Load(options.DataDir, strict: _hooks.SessionFactory is not null);
        var telemetryEnabled = !SessionTelemetry.Disabled;
        if (telemetryEnabled)
        {
            _connectionLog = new ConnectionJournal(options.DataDir);
            _connectionLogReporter = new ConnectionLogReporter(_connectionLog);
            _finalJournal = new SessionFinalJournal(options.DataDir);
        }
        _updates = new AgentUpdateScheduler(options.DataDir, telemetryEnabled, _updateGate, _gate, () => _config,
            () => _updating ? (RetiredForHandover ? "正在交给系统服务。" : "新版本已启动，正在重新打开。") : null,
            () => AdoptionRejected, () => InSession, InstallUpdateWhenIdleAsync, hooks.ApplyUpdate, _connectionLog,
            update => _ui.ShowUpdate(update)); // 自动升级的进度：托盘弹"正在更新"小窗口（服务模式下 HelperBridgeUi 转给登录用户的托盘）
        if (telemetryEnabled)
            _telemetry = new HardwareTelemetry(options.DataDir, () => _runner is not null, _updates.FirstCheck, hooks.Telemetry);
        else
            AgentLog.Info($"遥测已用环境变量 {SessionTelemetry.SwitchVariable} 关闭：不探测硬件，也不上报");
        ui.DisconnectRequested += () => _ = DisconnectLocallyAsync();
        ui.SetupRequested += () => _ = RequestSetupAsync();
    }

    /// <summary>
    /// 真实屏幕：桌面复制只用在最近一次探测验证过的显示器上，别的用 GDI（<see cref="ScreenCaptures"/>，环境变量可以强制）。
    /// 构造很便宜（第一次采集才建 D3D 设备）：<see cref="ReportAsync"/> 也拿它列显示器。
    /// </summary>
    private IFrameSource CreateSource() => _options.BusyPattern ? new BusyPatternSource() : _options.UsePattern ? new TestPatternSource()
        : ScreenCaptures.Create(_telemetry?.ValidatedOutputs ?? FrozenSet<string>.Empty);

    /// <summary>最近一次探测里试编成功的硬件编码器：远程每次重建编码器时现问（<see cref="VideoEncoders"/>）。</summary>
    internal IReadOnlyList<ValidatedEncoder> ValidatedEncoders() => _telemetry?.ValidatedEncoders ?? [];

    /// <summary>最近一次探测里验证过桌面复制的显示器（服务模式下交给工作进程）。</summary>
    internal IReadOnlyList<string> ValidatedOutputs() => [.. _telemetry?.ValidatedOutputs ?? FrozenSet<string>.Empty];

    /// <summary>显示设置变了（插拔显示器、换主显示器）：验证过的先对一次指纹、重报显示器。服务模式下由界面进程报过来。</summary>
    internal void DisplayChanged()
    {
        _telemetry?.Recheck();
        if (_hub is { } hub) _ = ReportAsync(hub);
    }

    private readonly object _switchReportLock = new();
    private Task _switchReport = Task.CompletedTask;

    /// <summary>开始 / 结束装成系统服务：重报一次功能（见 <see cref="TrayUi.SwitchingFeature"/>），网页据此换提示。排队发，后一次不会被前一次盖掉。</summary>
    internal void SwitchStateChanged()
    {
        if (_hooks.Features is null || _hub is not { } hub) return;
        lock (_switchReportLock) _switchReport = _switchReport.ContinueWith(_ => ReportAsync(hub), TaskScheduler.Default).Unwrap();
    }

    /// <summary>电脑正在播放的声音；测试画面配测试音（一直响的 440 Hz），不碰声卡。</summary>
    private IAudioSource CreateAudioSource() => _options.UsePattern ? new TestToneSource() : new WasapiLoopback();

    public async Task RunAsync(CancellationToken ct)
    {
        try { await RunCoreAsync(ct); }
        finally
        {
            // 托盘 / 无界面模式取消时也要让会话写完最后的汇总。服务由 AgentServiceHost 在界面退出前收尾。
            if (ct.IsCancellationRequested && _hooks.SessionFactory is null && !RetiredForHandover) await ShutdownSessionAsync();
        }
    }

    private async Task RunCoreAsync(CancellationToken ct)
    {
        using var stopUpdates = ct.Register(() => _stopping.Cancel());
        _updates.Start(ct);
        _telemetry?.Start(ct);
        _connectionLogReporter?.Start(ct);
        string? setupError = null;
        while (!ct.IsCancellationRequested && !_updating)
        {
            using var reset = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _reset = reset;
            try
            {
                if (!_config.HasServer || setupError is not null || _updates.NeedsSetup)
                {
                    _ui.SetState(AgentState.NeedsSetup, "需要设置服务器");
                    string? text;
                    _askingSetup = true;
                    try { text = await _ui.AskSetupAsync(setupError, _updates.NeedsSetup, ct); }
                    finally { _askingSetup = false; }
                    if (text is null)
                    {
                        // 关掉了设置窗口：等用户从托盘菜单再打开
                        await Task.Delay(Timeout.Infinite, reset.Token);
                        continue;
                    }
                    if (!AgentConfig.TryParseSetup(text, out var url, out var id, out var secret))
                    {
                        setupError = "配置串或服务器地址不对，请从网页「添加电脑」里复制";
                        continue;
                    }
                    setupError = null;
                    bool changedServer;
                    await _gate.WaitAsync(ct);
                    try
                    {
                        if (_updating) return;
                        changedServer = !Service.ImportRules.SameServer(url, _config.ServerUrl);
                        if (_ui is Service.HelperBridgeUi bridge)
                            _config = bridge.SaveSetting(_config, new Service.HandoverPayload(1, "setup", url, id ?? "", secret ?? "", null, null, null), _options.DataDir);
                        else
                        {
                            if (changedServer) _config = new AgentConfig();
                            _config.ServerUrl = url;
                            _config.AccessClientId = id ?? "";
                            _config.AccessClientSecret = secret ?? "";
                            _config.Save(_options.DataDir);
                        }
                        _updates.SettingsSaved();
                    }
                    finally { _gate.Release(); }
                    if (changedServer) NotifyDeviceChanged(null);
                }
                if (AdoptionRejected)
                {
                    Task cancelled;
                    await _gate.WaitAsync(reset.Token);
                    try { cancelled = _updates.BeginSetupAsync(); }
                    finally { _gate.Release(); }
                    await cancelled;
                    _ui.SetState(AgentState.NeedsSetup, "服务器没有接受这次交接的配对，请在本机重新设置。");
                    await Task.Delay(Timeout.Infinite, reset.Token);
                }
                if (_config.DeviceToken.Length == 0)
                {
                    await RegisterAsync(reset.Token);
                    continue;
                }
                if (await ConnectAsync(reset.Token) == Outcome.Revoked)
                {
                    AgentLog.Warn("设备已被移除（或令牌失效），回到设备码登记");
                    await StopRunnerAsync(revoked: true);
                    await _gate.WaitAsync(ct);
                    try
                    {
                        if (_updating) return;
                        _config.Adoption = null;
                        _config.DeviceTokenProtected = "";
                        _config.DeviceId = null;
                        _updates.ForgetDevice();
                        _config.Save(_options.DataDir);
                    }
                    finally { _gate.Release(); }
                    NotifyDeviceChanged(null);
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && reset.IsCancellationRequested)
            {
                // 托盘菜单"重新设置"
                _ui.ShowDeviceCode(null, null);
                _ui.ShowConnectionProblem(null, null);
                await StopRunnerAsync();
                setupError = "";
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // 其它意外（包括 HTTP 请求超时，它也是 OperationCanceledException）：稍等重来，不当成"重新设置"
                AgentLog.Warn($"出错，5 秒后重试：{ex.Message}");
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
            }
        }
        await StopRunnerAsync();
    }

    // ---- 自动升级 ----

    private bool AdoptionRejected => _hooks.RecordConnection is not null && _config.Adoption is { } adoption &&
        Service.ServiceSwitch.Proof(adoption, currentOnly: false)?.Rejected == true;

    private async Task RequestSetupAsync()
    {
        await _gate.WaitAsync();
        Task cancelled;
        try
        {
            // 正在等配置串：已经是"重新设置"的状态了。装成服务时安装程序先叫"重新设置"、再把配置串交过来（HelperBridgeUi.AdminSetup）：
            // 这里要是照样取消，刚拿到配置串开始登记的那一轮会被打断、回去干等一个不会再来的配置串（2026-11-26 在虚拟机里装服务时卡在"正在启动"）
            if (_updating || _askingSetup) return;
            _teardown.Invalidate();
            cancelled = _updates.BeginSetupAsync();
            try { _reset?.Cancel(); } catch (ObjectDisposedException) { /* 主循环正在开始下一轮，会检查是否需要重新设置。 */ }
        }
        finally { _gate.Release(); }
        await cancelled;
    }

    /// <summary>托盘手动检查；找到可安装的新版后由调用方在界面线程确认。</summary>
    public Task<string> CheckForUpdateAsync(Func<string, long, CancellationToken, Task<bool>> confirmInstall, CancellationToken ct,
        IProgress<UpdateProgress>? progress = null) => _updates.CheckForUpdateAsync(confirmInstall, ct, _stopping.Token, progress);

    private async Task<bool> InstallUpdateWhenIdleAsync(string version, CancellationToken settings, Action install, CancellationToken ct)
    {
        var installed = await _registrationPoll.ApplyUpdateAsync(() => _runner is not null || !_teardown.Drained.IsCompletedSuccessfully, () =>
        {
            _updates.ThrowIfSettingsChanged(settings);
            _telemetry?.Suspend();
            try { install(); }
            catch
            {
                _telemetry?.Resume();
                throw;
            }
            _updating = true;
            _consent?.Cancel();
            AgentLog.Info($"已换成新版本 {version} 并启动，这个进程退出");
        }, _gate, ct);
        if (installed) RestartRequested?.Invoke();
        return installed;
    }

    // ---- 设备码登记 ----

    private ServerInfo ServerFromConfig() => new(_config.ServerUrl, _config.AccessClientId, _config.AccessClientSecret, _config.DeviceToken);

    /// <summary>
    /// 连不上服务器：认出原因（加密握手失败的真正原因在异常的里层），写进日志。
    /// 每 10 秒重试一次，同一个原因只在第一次记全，之后每 30 次（约 5 分钟）再记一次，免得把日志刷满。
    /// </summary>
    private ConnectionProblem Diagnose(string what, Exception ex)
    {
        var server = new Uri(_config.ServerUrl);
        var problem = ConnectionDiagnosis.Describe(ex, server, TlsObserver.Take(), bundledTls: AgentTransport.ModeFor(server) == TlsMode.Bundled);
        var signature = problem.Summary + problem.Technical;
        if (signature != _lastProblem)
        {
            _lastProblem = signature;
            _sameProblem = 0;
        }
        else if (++_sameProblem % 30 != 0)
        {
            return problem;
        }
        AgentLog.Warn($"{what}：{problem.Summary}。{problem.Advice}");
        AgentLog.Warn($"  详细：{problem.Technical}");
        return problem;
    }

    /// <summary>用哪一种加密连服务器：第一次用到、或者换了服务器时记一笔。</summary>
    private void LogTransport()
    {
        var text = $"{AgentConfig.DisplayServer(_config.ServerUrl)}：{AgentTransport.Describe(new Uri(_config.ServerUrl))}";
        if (text == _transportLogged) return;
        _transportLogged = text;
        AgentLog.Info($"连接方式 {text}");
    }

    private async Task RegisterAsync(CancellationToken ct)
    {
        LogTransport();
        using var api = new ServerApi(ServerFromConfig());
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            DeviceCode code;
            try
            {
                code = await api.RequestCodeAsync(_options.DeviceName, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                var problem = Diagnose("申请设备码失败", ex);
                _ui.ShowConnectionProblem(problem, AgentConfig.DisplayServer(_config.ServerUrl));
                _ui.SetState(AgentState.Registering, $"连不上服务器：{problem.Summary}（10 秒后重试）");
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
                continue;
            }
            _lastProblem = null;
            _ui.ShowConnectionProblem(null, null);
            AgentLog.Info("已申请设备码，等待在网页上确认");
            _ui.ShowDeviceCode(code.Code, AgentConfig.DisplayServer(_config.ServerUrl));
            _ui.SetState(AgentState.Registering, "等待在网页上输入设备码");
            var deadline = DateTime.UtcNow.AddSeconds(code.ExpiresInSeconds - 5);
            var pollFailing = false;
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
                if (_updating) return;
                DevicePoll? poll;
                try
                {
                    poll = await _registrationPoll.PollAndSaveAsync(() => api.PollAsync(code, ct), () => _updating,
                        _config, _options.DataDir, _gate, ct);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    // 设备码窗口开着：原因写在窗口下面那行状态里
                    var problem = Diagnose("查询设备码状态失败", ex);
                    _ui.SetState(AgentState.Registering, $"连不上服务器：{problem.Summary}，正在重试");
                    pollFailing = true;
                    continue;
                }
                if (pollFailing)
                {
                    pollFailing = false;
                    _lastProblem = null;
                    _ui.SetState(AgentState.Registering, "等待在网页上输入设备码");
                }
                if (_updating) return;
                if (poll is null || poll.Status == "expired") break;
                if (poll is { Status: "approved", DeviceToken: not null })
                {
                    NotifyDeviceChanged(poll.DeviceId);
                    _ui.ShowDeviceCode(null, null);
                    if (!_options.Headless) Autostart.EnableOnFirstRegistration(_options.DataDir);
                    AgentLog.Info($"已添加到家庭：设备 {poll.DeviceId}");
                    return;
                }
            }
        }
    }

    // ---- 在线 ----

    private enum Outcome { Revoked, Retry }

    /// <summary>
    /// SignalR 自带的重连试 1 分钟左右就放弃，交给外层：外层重新 Start，能分辨出令牌是否已被吊销（401）。
    /// 每次重连失败的原因只有这里看得到（SignalR 问下次隔多久时带着）：顺手记进连接记录。
    /// </summary>
    private sealed class RetryPolicy(ConnectionTracker? tracker, HubTransportPolicy transports) : IRetryPolicy
    {
        private static readonly int[] Delays = [0, 2, 5, 10, 20, 30];
        public TimeSpan? NextRetryDelay(RetryContext context)
        {
            // 下一次重连用哪些传输方式：看这次为什么断 / 为什么没连上（WebSocket 被明确拒绝才放开 SSE / 长轮询）
            transports.Observe(context.RetryReason);
            TimeSpan? delay = context.PreviousRetryCount < Delays.Length ? TimeSpan.FromSeconds(Delays[context.PreviousRetryCount]) : null;
            tracker?.RetryDecided((int)Math.Min(context.PreviousRetryCount, int.MaxValue), context.RetryReason, delay);
            return delay;
        }
    }

    private async Task<Outcome> ConnectAsync(CancellationToken ct)
    {
        // 会话还在进行时托盘照旧显示"正在被远程"（见 SetConnectionStateAsync）
        await SetConnectionStateAsync(AgentState.Connecting, "正在连接");
        var server = _server = ServerFromConfig();
        LogTransport();
        var serverUri = new Uri(server.Url);
        var tracker = _connectionLog is null ? null : new ConnectionTracker(_connectionLog, AgentTransport.LogName(serverUri));
        // 系统没有 TLS 1.3 时：SignalR 的 HTTP 请求和 WebSocket 都经程序自带的 TLS 1.3（地址改成 http://，见 AgentTransport）
        using var invoker = AgentTransport.CreateInvoker(serverUri);
        // WebSocket 都由 ConnectHubSocketAsync 自己建：自带 TLS 时经上面的调用器，系统 TLS 时经 SystemWebSocketInvoker（TCP 由我们建，设了 TCP_MAXRT）
        var socketInvoker = invoker ?? AgentTransport.SystemWebSocketInvoker;
        var builder = new HubConnectionBuilder()
            .WithUrl(AgentTransport.Address(new Uri(server.Url.TrimEnd('/') + "/hubs/agent")), o =>
            {
                if (server.AccessClientId.Length > 0)
                {
                    o.Headers["CF-Access-Client-Id"] = server.AccessClientId;
                    o.Headers["CF-Access-Client-Secret"] = server.AccessClientSecret;
                }
                o.AccessTokenProvider = () => Task.FromResult<string?>(server.DeviceToken);
                // 默认只用 WebSocket、不先协商；每次连接前 TransportSwitch 按 HubTransportPolicy 再定
                o.Transports = HttpTransportType.WebSockets;
                o.SkipNegotiation = true;
                // 协商、SSE、长轮询的 HTTP 请求（只在 WebSocket 被明确拒绝后的那一次连接里用到）：两种 TLS 都用 AgentTransport 的处理器
                // （系统 TLS 时是 TlsObserver.CreateHandler：记证书、TCP_MAXRT，跟随系统代理）
                o.HttpMessageHandlerFactory = _ => AgentTransport.CreateHandler(serverUri);
                o.WebSocketFactory = (context, cancel) => ConnectHubSocketAsync(context, socketInvoker, cancel);
            })
            .AddJsonProtocol(o => o.PayloadSerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter()))
            .WithAutomaticReconnect(new RetryPolicy(tracker, _hubTransports));
        // 换掉 WithUrl 注册的连接工厂（后注册的生效）：每次连接前现定传输方式
        builder.Services.AddSingleton<IConnectionFactory>(sp => new TransportSwitch(
            sp.GetRequiredService<IOptions<HttpConnectionOptions>>().Value, sp.GetRequiredService<ILoggerFactory>(), _hubTransports));
        await using var hub = builder.Build();
        using var finals = _finalJournal is not null && SessionFinalTarget.Create(_config.DeviceId, server.Url, server.DeviceToken) is { } target
            ? new SessionFinalSender(_finalJournal, target, async (id, report, token) =>
            {
                using var api = new ServerApi(server);
                return await api.PutSessionTelemetryAsync(id, report, token);
            }, ct) : null;
        // 90 秒收不到服务器的任何消息才算断（默认 30 秒）：有的家里的网络会整段断 20 秒到几分钟，TCP 重传（TCP_MAXRT）、
        // 服务器那边的 ClientTimeoutInterval 和 WebSocket Ping 超时也都放宽到了 90 秒。15 秒一次 Ping 不变（默认值，写明）
        hub.ServerTimeout = HubServerTimeout;
        hub.KeepAliveInterval = TimeSpan.FromSeconds(15);
        var revoked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // 处理函数必须立刻返回（花括号写法，不把 Task 交回去）：SignalR 按顺序一个一个处理通知，会等上一个的 Task 结束。
        // 以前写成 r => _ = OnRequestedAsync(r)，这个表达式的值就是那个 Task——同意窗口开着的时候，
        // 后面的通知（对方取消了、又发了一次、用 PIN 直接连）全都排队，要等窗口被点掉或 30 秒超时才轮到
        hub.On<AgentSessionRequest>(AgentHubEvents.SessionRequested, r => { TrackRequest(r, AuthorityGeneration); });
        hub.On<AgentSessionEnded>(AgentHubEvents.SessionEnded, e => { _ = OnEndedAsync(e.SessionId, e.Reason); });
        hub.On(AgentHubEvents.Revoked, () => revoked.TrySetResult());
        hub.Reconnecting += ex =>
        {
            tracker?.Lost(ex);
            _connectionLogReporter?.Disconnected();
            SuspendSecureWhileReconnecting();
            finals?.Disconnected();
            return SetConnectionStateAsync(AgentState.Connecting, "网络断开，正在重新连接");
        };
        hub.Reconnected += async connectionId =>
        {
            tracker?.Reconnected();
            _ = DrainPendingEndsAsync(server);
            await SetConnectionStateAsync(AgentState.Online, "在线");
            await ReportAsync(hub, server);
            if (_config.DeviceId is { } id) _updates.Connected(id, server);
            _telemetry?.Connected(server);
            _connectionLogReporter?.Connected(server);
            if (hub.State == HubConnectionState.Connected) finals?.Connected();
        };
        hub.Closed += ex =>
        {
            tracker?.Closed(ex);
            finals?.Disconnected();
            closed.TrySetResult();
            return Task.CompletedTask;
        };
        // 自己停的（重新设置、换版本、退出）：之后 SignalR 报的断开不算服务器关的
        using var stopTracking = ct.Register(() => tracker?.StoppingLocally());

        tracker?.Starting();
        try
        {
            await hub.StartAsync(ct);
        }
        catch (Exception ex)
        {
            tracker?.StartFailed(ex, cancelledByUs: ct.IsCancellationRequested);
            if (!ct.IsCancellationRequested) _hubTransports.Observe(ex);
            // 不先协商以后，令牌被吊销时是 WebSocket 握手回 401（WebSocketRefusedException，也是带状态码的 HttpRequestException）
            if (HubTransportPolicy.Unauthorized(ex))
                return _hooks.RecordConnection?.Invoke(_config, server, false) == true ? Outcome.Retry : Outcome.Revoked;
            if (ct.IsCancellationRequested) throw;
            // 已经添加过的电脑：断网、服务器重启都会到这里，不弹窗，原因写在托盘上。10 秒后外层重新连
            var problem = Diagnose("连接服务器失败", ex);
            await SetConnectionStateAsync(AgentState.Connecting, $"连不上服务器：{problem.Summary}");
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
            return Outcome.Retry;
        }
        tracker?.Started();
        _lastProblem = null;
        NewConnectionAuthority();
        _hub = hub;
        _finalSender = finals;
        _ = DrainPendingEndsAsync(server);
        AgentLog.Info("已连接服务器，等待远程请求");
        _updates.SignalCheck();
        await SetConnectionStateAsync(AgentState.Online, "在线");
        await ReportAsync(hub, server);
        if (_config.DeviceId is { } id) _updates.Connected(id, server);
        _telemetry?.Connected(server); // 硬件和能力走 REST，不走 hub（后台做，这里立刻返回）
        _connectionLogReporter?.Connected(server); // 攒下的连接记录也走 REST，后台送
        if (hub.State == HubConnectionState.Connected) finals?.Connected();
        // 显示设置变了（插拔显示器、换主显示器，装显卡驱动时多半也有一次）：重报显示器；指纹变了的话验证过的先作废、没有远程时重探
        EventHandler displayChanged = (_, _) =>
        {
            _telemetry?.Recheck();
            _ = ReportAsync(hub);
        };
        if (!_options.Headless) SystemEvents.DisplaySettingsChanged += displayChanged;
        try
        {
            var done = await Task.WhenAny(revoked.Task, closed.Task, Task.Delay(Timeout.Infinite, ct));
            await done; // 取消时抛出
            // 长连接试了一分钟都没连上：正在进行的会话收掉（服务器那边早就结束了）
            if (done == revoked.Task) return Outcome.Revoked;
            await StopRunnerAsync();
            return Outcome.Retry;
        }
        finally
        {
            // 还连着就是自己停的（令牌被吊销、取消）；SignalR 放弃重连时断开已经记过了
            tracker?.StoppingLocally();
            _hub = null;
            _finalSender = null;
            if (!_options.Headless) SystemEvents.DisplaySettingsChanged -= displayChanged;
            _telemetry?.Disconnected();
            _connectionLogReporter?.Disconnected();
        }
    }

    /// <summary>被控端 SignalR 的 ServerTimeout：这么久收不到服务器的任何消息（含 15 秒一次的 Ping）才算断。</summary>
    internal static readonly TimeSpan HubServerTimeout = TimeSpan.FromSeconds(TcpConnector.MaxRetransmitSeconds);

    /// <summary>/hubs/agent 下一次连接用哪些传输方式（只用 WebSocket，还是被明确拒绝后放开一次 SSE / 长轮询）。跨 HubConnection 保留。</summary>
    private readonly HubTransportPolicy _hubTransports = new();

    /// <summary>
    /// 每次连 /hubs/agent（第一次连、SignalR 自动重连的每一次）之前按 <see cref="HubTransportPolicy"/> 定这次用哪些传输方式。
    /// SignalR 的连接选项是建 HubConnection 时给的，自动重连也一直用它，所以换掉连接工厂：每次连接现改选项、现建一个 HttpConnectionFactory
    /// （它在连接时才读选项）。开始和自动重连不会同时进行，一次只有一个连接在建，改选项不会和别的连接打架。
    /// </summary>
    private sealed class TransportSwitch(HttpConnectionOptions options, ILoggerFactory loggers, HubTransportPolicy policy) : IConnectionFactory
    {
        public ValueTask<ConnectionContext> ConnectAsync(System.Net.EndPoint endpoint, CancellationToken cancellationToken = default)
        {
            var fallback = policy.AllowFallback;
            options.Transports = fallback ? HttpTransportType.WebSockets | HttpTransportType.ServerSentEvents | HttpTransportType.LongPolling : HttpTransportType.WebSockets;
            // SignalR 只允许"只用 WebSocket"时不协商；放开别的方式就要先协商
            options.SkipNegotiation = !fallback;
            if (fallback) AgentLog.Info("上次连 WebSocket 被明确拒绝了：这次先协商，WebSocket 不行就退到 SSE / 长轮询");
            return new HttpConnectionFactory(Microsoft.Extensions.Options.Options.Create(options), loggers).ConnectAsync(endpoint, cancellationToken);
        }
    }

    /// <summary>
    /// /hubs/agent 的 WebSocket 由我们自己建（SignalR 默认的做法由 .NET 自己建 TCP、自己套系统 TLS）：自带 TLS 时经它的调用器，
    /// 系统 TLS 时经 <see cref="AgentTransport.SystemWebSocketInvoker"/>（TCP_MAXRT；系统代理、证书校验和以前一样）。
    /// 请求头和令牌照 SignalR 原来的样子带上（不先协商时它们是 WebSocket 握手请求上唯一的认证：Access 服务令牌头 + 设备令牌 Bearer）。
    /// 握手收到了 HTTP 回应但不是 101 的，换成带状态码的 <see cref="WebSocketRefusedException"/>：401 照旧认得出令牌被吊销，
    /// 别的拒绝让下一次连接可以退到 SSE / 长轮询（<see cref="HubTransportPolicy"/>）；没收到回应的（超时、断网）原样抛出。
    /// </summary>
    private static async ValueTask<System.Net.WebSockets.WebSocket> ConnectHubSocketAsync(WebSocketConnectionContext context, HttpMessageInvoker invoker, CancellationToken cancel)
    {
        var socket = new System.Net.WebSockets.ClientWebSocket();
        try
        {
            socket.Options.CollectHttpResponseDetails = true;
            foreach (var (name, value) in context.Options.Headers) socket.Options.SetRequestHeader(name, value);
            if (context.Options.AccessTokenProvider is { } provider && await provider() is { Length: > 0 } token)
                socket.Options.SetRequestHeader("Authorization", $"Bearer {token}");
            try
            {
                await socket.ConnectAsync(context.Uri, invoker, cancel);
            }
            catch (System.Net.WebSockets.WebSocketException ex) when (socket.HttpStatusCode is not (0 or System.Net.HttpStatusCode.SwitchingProtocols))
            {
                throw new WebSocketRefusedException(socket.HttpStatusCode, ex);
            }
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private async Task ReportAsync(HubConnection hub, ServerInfo? authenticated = null)
    {
        try
        {
            IReadOnlyList<ScreenInfo> list;
            if (_hooks.Screens is { } provider) list = provider();
            else
            {
                using var source = CreateSource();
                list = source.Screens();
            }
            var screens = list.Select(s => new AgentScreen(s.Bounds.Width, s.Bounds.Height, s.IsPrimary)).ToList();
            var mode = _hooks.SessionFactory is null ? "user" : "service";
            var features = _hooks.Features is { } getFeatures ? await Task.Run(getFeatures) : [];
            await hub.InvokeAsync(AgentHubEvents.Report, new AgentReport(Version, RuntimeInformation.OSDescription, screens,
                mode, features, (int?)_hooks.LocalCeiling?.Invoke()));
            if (authenticated is not null && ReferenceEquals(_hub, hub))
                _hooks.RecordConnection?.Invoke(_config, authenticated, true);
#if DEBUG
            if (_options.Headless && _hooks.Features is not null && Service.SessionWorker.TestSeamsAllowed())
                AgentLog.Info($"上报安装入口：{(features.Contains("serviceSwitch") ? "serviceSwitch" : "无")}");
#endif
        }
        catch (Exception ex)
        {
            AgentLog.Warn($"上报设备信息失败：{ex.Message}");
        }
    }

    // ---- 会话 ----

    private async Task OnRequestedAsync(AgentSessionRequest request, long generation = -1)
    {
        if (!KnownRequest(request)) return;
        if (request.SecureDesktopLevel is int level)
            request = request with { SecureDesktopLevel = (int)SecureDesktopRules.FromServer(level) };
        CancellationTokenSource consent;
        uint? console = _hooks.AskBeforeActive is null ? null : Platform.ConsoleSession.ActiveId();
        var principal = console is { } session ? _hooks.ConsoleIdentity?.Invoke(session) : null;
        await _gate.WaitAsync();
        try
        {
            if (_server is not { } connected || _updating || _updates.NeedsSetup) return;
            if (_config.MustEnd(request.SessionId))
            {
                _ = EndRetiredSessionAsync(connected, request.SessionId);
                return;
            }
            if (_ended.Contains(request.SessionId)) return;
            if (_runner is { } running && running.Id == request.SessionId)
            {
                // 重连补发和收紧通知可能交错。同一次远程只接受更低的上限。
                if (request.Active)
                {
                    await RestrictRunningAsync(running, running.Request with
                    {
                        SecureDesktopLevel = SecureDesktopGrant.LowerServerLevel(running.Request.SecureDesktopLevel, request.SecureDesktopLevel),
                        AllowUac = running.Request.AllowUac && request.AllowUac,
                    });
                    ResumeSecureAfterReplay(running, generation);
                }
                return;
            }
            // 正在问电脑前的账户（别的账户登录着）：补发的请求只能收紧，等回答之后按收紧过的开始
            if (_activeConsent == request.SessionId)
            {
                TightenActiveConsent(request, generation);
                return;
            }
            if (DeferConsentReplay(request)) return;
            ClearLocalConsent();
            _ = DetachRunner(); // 服务端保证旧的已经结束
            try
            {
                if (!await _teardown.WaitForReplacementAsync(request.SessionId, _gate, () =>
                    !_updating && _runner is null && ReferenceEquals(_server, connected) &&
                    !_ended.Contains(request.SessionId) && !_config.MustEnd(request.SessionId))) return;
            }
            catch (TimeoutException)
            {
                const string message = "原来的远程还没有结束，请稍后再连接。";
                AgentLog.Warn(message);
                _ui.SetState(AgentState.Online, message);
                SavePendingEnd(request.SessionId);
                _ = EndRetiredSessionAsync(connected, request.SessionId);
                return;
            }
            ClearLocalConsent(); // 等旧的收掉时让出过 _gate
            if (request.Active && (console is null || !_hooks.AskBeforeActive!(principal)))
            {
                // 不用同意就开始的（PIN、免同意名单）：之前还挂着的同意窗口是同一个人更早发的请求，
                // 服务器已经把它顶掉了，窗口跟着收起来，别让电脑前的人对着一个没用的窗口点
                _consent?.Cancel();
                if (SameConsole(console, principal))
                {
                    _startGeneration = generation;
                    StartRunner(request, console, principal);
                }
                else { SavePendingEnd(request.SessionId); _ = EndRetiredSessionAsync(_server, request.SessionId); }
                return;
            }
            _consent?.Cancel();
            // 用服务器给的相对秒数：这台电脑的时钟不准时，拿绝对时间减本机时间会让弹窗一闪就没
            if (request.Active)
            {
                AgentLog.Info($"等待当前账户同意：{request.SessionId}");
                request = request with { ExpiresInSeconds = 30 };
                BeginActiveConsent(generation);
            }
            _activeConsent = request.Active ? request.SessionId : null;
            consent = new CancellationTokenSource(TimeSpan.FromSeconds(_hooks.LocalCeiling is null || request.Active ? Math.Max(1, request.ExpiresInSeconds)
                : Math.Clamp(request.ExpiresInSeconds, 1, Service.LocalConsentRecord.WindowSeconds)));
            _consent = consent;
            _consentFor = request.SessionId;
        }
        finally
        {
            _gate.Release();
        }

        ConsentAnswer? answer;
        try
        {
            // 别的账户登录着时问的（PIN、免同意）：这种请求不带"也允许处理管理员确认"的勾选，能到哪儿只看档位
            var offerUac = !request.Active && OfferUac(request);
            answer = _ui is Service.HelperBridgeUi bridge && console.HasValue
                ? await bridge.AskConsentAsync(request, offerUac, console.Value, consent.Token) : await _ui.AskConsentAsync(request, offerUac, consent.Token);
        }
        catch (OperationCanceledException)
        {
            answer = null;
        }
        catch (Exception ex) when (request.Active)
        {
            AgentLog.Warn($"没有收到本机同意（{ex.GetType().Name}）");
            answer = null;
        }
        if (request.Active)
        {
            await SettleActiveConsentAsync(request, consent, answer, console, principal);
            return;
        }
        if (answer is null || _server is not { } server) return;

        try
        {
            if (await RecordLocalConsentAsync(request, answer, consent) is not { } allowUac) return;
            // 同意应答是这一代连接上问的：回来之前断过线（换了一代），开始以后安全界面、锁屏照样等重连后的补发
            var issued = AuthorityGeneration;
            var info = await _submitted.SubmitAsync(request.SessionId, answer.Accept, async (choice, ct) =>
            {
                using var linked = _hooks.LocalCeiling is null ? null : CancellationTokenSource.CreateLinkedTokenSource(ct, consent.Token);
                using var api = new ServerApi(server);
                return await api.ConsentAsync(request.SessionId, choice, linked?.Token ?? ct, allowUac);
            });
            AgentLog.Info($"已{(answer.Accept ? "同意" : "拒绝")} {request.ControllerName} 的远程请求");
            if (answer.Accept && info?.State == RemoteSessionState.Active)
            {
                await _gate.WaitAsync();
                try
                {
                    // 同意之后、开始之前对方已经挂断（SessionEnded 先到了）：不再开红条
                    await ApplyConsentResultAsync(request, info, allowUac, issued, consent.Token, console, principal);
                }
                finally
                {
                    _gate.Release();
                }
            }
        }
        catch (Exception ex)
        {
            AgentLog.Warn($"回复远程请求失败（{ex.GetType().Name}）");
        }
        finally { await ClearAfterConsentAsync(consent); }
    }

    private void StartRunner(AgentSessionRequest request, uint? console, Service.ConsoleLogin? principal)
    {
        request = CheckLocalConsent(request);
        ForgetLocalConsent(request.SessionId);
        SessionLogin = principal;
        SessionConsole = console;
        var server = _server!;
        var target = _finalJournal is null ? null : SessionFinalTarget.Create(_config.DeviceId, server.Url, server.DeviceToken);
        var runner = _hooks.SessionFactory?.Invoke(request, server, target) ?? new SessionRunner(request, server, CreateSource, ValidatedEncoders, CreateAudioSource, _input, _ui,
            saveFinal: target is null ? null : (id, report) => _finalJournal!.Save(target, id, report));
        _runner = runner;
        InheritAuthority(runner);
        // 建截屏、问验证过的编码器（runner.Start 之后在采集线程上）之前再对一次指纹：连着服务器时装了新显卡驱动、换了显示器，
        // 这次远程就别用旧探测验证过的（GDI + 软件编码器），远程结束后重探。放在 _runner 之后：叫醒的后台循环看得到正在远程
        _telemetry?.Recheck();
        _telemetry?.SessionStarted(); // 正在探测就停下（试编码器、桌面复制会和远程抢显卡），远程结束后再来
        runner.Start();
        RefreshSessionFeatures();
        _ui.ShowBanner(request);
        _ui.SetState(AgentState.InSession, $"正在被 {request.ControllerName} 远程");
        AgentLog.Info($"远程会话开始：{request.SessionId}（{request.ControllerName}，{request.Mode}）");
        _ = WatchAsync(runner);
    }

    private async Task WatchAsync(ISessionHost runner)
    {
        var reason = await runner.Finished;
        var stoppedHere = false;
        Task drain = Task.CompletedTask;
        await _gate.WaitAsync();
        try
        {
            if (_runner == runner)
            {
                AgentLog.Info($"远程会话结束：{reason}");
                MarkEnded(runner.Id);
                if (_hooks.SessionFactory is not null && reason is not ("ended" or "stopped")) SavePendingEnd(runner.Id);
                drain = DetachRunner();
                stoppedHere = true;
            }
        }
        finally
        {
            _gate.Release();
        }
        // 这边自己出的问题（采集失败、连不上）：告诉服务器结束，别让控制端干等 30 秒，记录里也是真实原因
        if (stoppedHere && reason is not ("ended" or "stopped") && _server is { } server)
        {
            await EndRetiredSessionAsync(server, runner.Id);
        }
        await drain;
    }

    private void MarkEnded(Guid id)
    {
        ForgetLocalConsent(id);
        if (!_ended.Add(id)) return;
        _endedOrder.Enqueue(id);
        while (_endedOrder.Count > 64) _ended.Remove(_endedOrder.Dequeue());
    }

    private async Task OnEndedAsync(Guid sessionId, string reason)
    {
        Task drain = Task.CompletedTask;
        await _gate.WaitAsync();
        try
        {
            MarkEnded(sessionId);
            AcknowledgeEnd(sessionId);
            _submitted.Forget(sessionId);
            if (_consentFor == sessionId) _consent?.Cancel();
            if (_runner?.Id == sessionId)
            {
                AgentLog.Info($"远程会话被结束：{reason}");
                drain = DetachRunner();
            }
        }
        finally
        {
            _gate.Release();
        }
        await drain;
    }

    /// <summary>本机用户要断开（红条按钮、快捷键、托盘菜单）：先停本地会话，再告诉服务端。</summary>
    public async Task DisconnectLocallyAsync()
    {
        Guid? id;
        ServerInfo? server;
        Task drain = Task.CompletedTask;
        await _gate.WaitAsync();
        try
        {
            id = _runner?.Id ?? _teardown.Replacement;
            _teardown.Invalidate();
            server = _server;
            if (id is { } running)
            {
                MarkEnded(running);
                try { SavePendingEnd(running); }
                catch (Exception ex) { AgentLog.Error("没能记下本次断开", ex); }
            }
            drain = DetachRunner();
        }
        finally
        {
            _gate.Release();
        }
        if (id is { } sessionId && server is not null) await EndRetiredSessionAsync(server, sessionId);
        await WaitForStopAsync(drain);
    }

    private async Task SetConnectionStateAsync(AgentState state, string detail)
    {
        await _gate.WaitAsync();
        try
        {
            _connectionState = (state, detail);
            if (_runner is null) _ui.SetState(state, detail);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task StopRunnerAsync(bool revoked = false)
    {
        Task drain = Task.CompletedTask;
        await _gate.WaitAsync();
        try
        {
            _teardown.Invalidate();
            _consent?.Cancel();
            if (revoked)
            {
                _server = null;
                if (_runner is { } runner) MarkEnded(runner.Id);
                if (_consentFor is { } pending) MarkEnded(pending);
                _connectionState = (AgentState.Registering, "设备已被移除，正在重新登记");
            }
            drain = DetachRunner();
        }
        finally
        {
            _gate.Release();
        }
        await WaitForStopAsync(drain);
    }

    private async Task WaitForStopAsync(Task drain)
    {
        if (_hooks.SessionFactory is null) { await drain; return; }
        try { await drain.WaitAsync(RunnerTeardown.StopTimeout); }
        catch (TimeoutException) { AgentLog.Warn("原来的工作进程还没有退出。"); }
    }

    private void RefreshSessionFeatures()
    {
        if (_hooks.Features is not null && !_options.Headless && Platform.Elevation.Current() == ElevationKind.Full && _hub is { } hub)
            _ = Task.Run(() => ReportAsync(hub));
    }

    private Task DetachRunner()
    {
        if (_runner is not { } runner) return _teardown.Drained;
        ForgetLocalConsent(runner.Id);
        _runner = null;
        RefreshSessionFeatures();
        _ui.ShowBanner(null);
        _ui.SetState(_connectionState.State, _connectionState.Detail);
        _telemetry?.SessionEnded();
        var drain = _teardown.DisposeOutsideGate(runner);
        // 服务模式也等工作进程交完这一份再唤醒；网络请求不占会话锁，不加入 drain。
        if (_finalJournal is not null) _ = drain.ContinueWith(_ => _finalSender?.Wake(), TaskScheduler.Default);
        return drain;
    }
}

/// <summary>随用户登录启动：HKCU\…\Run（不需要管理员权限）。</summary>
public static class Autostart
{
    private const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Name = "PrivateChatAgent";

    public static bool Enabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(Key);
            return key?.GetValue(Name) is string;
        }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(Key);
            if (value) key.SetValue(Name, $"\"{Environment.ProcessPath}\" --autostart");
            else key.DeleteValue(Name, throwOnMissingValue: false);
        }
    }

    /// <summary>第一次添加成功时默认打开自启（之后用户在托盘菜单里关掉的，不再自动打开）。</summary>
    public static void EnableOnFirstRegistration(string dataDir)
    {
        var marker = Path.Combine(dataDir, "autostart-initialized");
        if (File.Exists(marker)) return;
        try
        {
            Enabled = true;
            File.WriteAllText(marker, DateTime.Now.ToString("O"));
        }
        catch (Exception ex)
        {
            AgentLog.Warn($"设置开机自启失败：{ex.Message}");
        }
    }
}
