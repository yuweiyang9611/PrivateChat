using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using PrivateChat.Agent.Audio;
using PrivateChat.Agent.Input;
using PrivateChat.Agent.Platform;
using PrivateChat.Agent.Ui;
using PrivateChat.Agent.Video;
using PrivateChat.Contracts.Remote;
using Line = PrivateChat.Agent.Session.SessionRealtimeCoordinator.Line;

namespace PrivateChat.Agent.Session;

/// <summary>管理一次远程会话的数据连接、控制端、桌面权限和输入，协调音视频、快速线路与遥测的生命周期。</summary>
public sealed partial class SessionRunner : ISessionHost
{
    /// <summary>
    /// 没发过 SetVideo 的控制端（旧网页）在统计里看到的码率上限最多这么多：它按"目标码率低于上限的四成"提示网络较慢，
    /// 这样门槛是 2000 kbps，和新网页一样（以前流畅档报 2500、清晰档 6000）。
    /// </summary>
    private const int LegacyReportedMaxKbps = 5000;
    /// <summary>数据通道断了以后最多重连这么久（0.8.21 起 90 秒：弱网上整段中断常有几十秒，服务器那边也等 90 秒，RemoteService.AgentAbsentTimeout）。</summary>
    private static readonly TimeSpan ReconnectWindow = TimeSpan.FromSeconds(90);

    /// <summary>设成 off 就不用快速线路（画面和声音只走中继）。</summary>
    public const string RealtimeSwitchVariable = "PRIVATECHAT_AGENT_REALTIME";
    /// <summary>自动化测试用（只在 PRIVATECHAT_AGENT_TEST=1 时生效）：快速线路上故意丢掉这个比例的画面包，看重发管不管用。</summary>
    public const string TestRtpDropVariable = "PRIVATECHAT_AGENT_TEST_RTP_DROP";
    /// <summary>自动化测试用（只在 PRIVATECHAT_AGENT_TEST=1 时生效）：快速线路上每隔这么多秒丢掉一个画面包，而且不补发（谁也补不回来的包）。</summary>
    public const string TestRtpLoseVariable = "PRIVATECHAT_AGENT_TEST_RTP_LOSE_EVERY";
    /// <summary>
    /// 自动化测试用（只在 PRIVATECHAT_AGENT_TEST=1 时生效）：装成一台编码很慢的电脑——每编一帧多等这么多毫秒 × 这一帧的像素数 ÷ 1280×720
    /// （算在编码用时里，最多 1000 ms）。编码的活随像素数变：分辨率降一级就省一截。
    /// </summary>
    public const string TestEncodeDelayVariable = "PRIVATECHAT_AGENT_TEST_ENCODE_DELAY_MS";
    /// <summary>
    /// 自动化测试用（只在 PRIVATECHAT_AGENT_TEST=1 时生效）：装成一台截屏很慢的电脑——每截一次屏多等这么多毫秒（算在采集用时里，最多 1000 ms），
    /// 不管截多大。像 GDI 截屏：按原始尺寸截、缩小还要另外缩放，降分辨率省不了它（桌面复制在显卡上缩放，不会这样）。
    /// </summary>
    public const string TestCaptureDelayVariable = "PRIVATECHAT_AGENT_TEST_CAPTURE_DELAY_MS";

    private volatile AgentSessionRequest _request;
    private readonly NormalDesktopGuard _desktop;
    private readonly ServerInfo _server;
    private readonly ServerApi _api;
    private readonly HttpMessageInvoker? _invoker;
    private readonly HttpMessageInvoker _socketInvoker;
    private readonly InputController _input;
    private readonly IAgentUi _ui;
    /// <summary>服务模式才有（见 <see cref="ServiceSession"/>）；普通模式 null。</summary>
    private readonly ServiceSession? _service;
    /// <summary>服务模式："管理员权限的窗口不能操作"最多这么久提醒一次。</summary>
    private const int ElevatedNoticeMs = 10_000;
    private long _elevatedNoticeAt = -ElevatedNoticeMs;
    /// <summary>服务模式：键鼠在这个线程（remote-input）上注入，Start 时建；普通模式 null（和以前一样在收数据的线程上注入）。</summary>
    private InputPump? _pump;
    /// <summary>服务模式："键鼠没送进去"最多这么久记一次日志。</summary>
    private const int InputFailedLogMs = 10_000;
    private long _inputFailedLogAt = -InputFailedLogMs;
    private int _inputFailures;
    private int _inputFailureReported;
    private readonly CancellationTokenSource _cts = new();
    private readonly TaskCompletionSource<string> _finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly NetworkEstimator _net = new(SessionVideoPipeline.MinKbps, VideoSettings.Auto.MaxKbps, SessionVideoPipeline.StartKbps);
    private readonly ConcurrentDictionary<uint, long> _pings = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private Thread? _video;
    private Thread? _audio;
    private Task? _main;
    private volatile SessionDisplayPowerHost? _displayPower;
    private long _lastViewerInputAt = long.MinValue;

    private bool HasRecentViewerInput() =>
        SessionDisplayPower.HasRecentViewerInput(Volatile.Read(ref _lastViewerInputAt), Environment.TickCount64);

    private volatile Connection? _connection;
    private volatile bool _peer;
    private volatile bool _secureDesktop;
    private volatile int _lineRttMs;
    private uint _pingSequence;
    private uint _clipboardSeq;
    private string? _clipboardText;
    /// <summary>正在写的剪贴板：之后的键鼠要等它写完（Ctrl+V 紧跟在剪贴板帧后面，不等就会粘出旧内容）。</summary>
    private Task _clipboardWrite = Task.CompletedTask;
    /// <summary>这次远程的遥测汇总；环境变量 PRIVATECHAT_AGENT_TELEMETRY=off 时是 null（不收集、不上报）。</summary>
    private readonly SessionTelemetry? _telemetry;
    private (int Epoch, RemoteDesktopKind Kind, RemoteDesktopReason Reason)? _telemetryDesktop;
    private readonly SessionTelemetryReporter? _reporter;
    private readonly SessionRealtimeCoordinator _realtime;
    private readonly SessionAudioPipeline _audioPipeline;
    private readonly SessionVideoPipeline _videoPipeline;
    private readonly SessionMediaCounters _counters = new();

    private sealed class Connection(ClientWebSocket socket)
    {
        public ClientWebSocket Socket { get; } = socket;
        public Channel<byte[]> Outgoing { get; } = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(64) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    }

    public SessionRunner(AgentSessionRequest request, ServerInfo server,
        Func<IFrameSource> sourceFactory, Func<IReadOnlyList<ValidatedEncoder>> validatedEncoders, Func<IAudioSource> audioFactory,
        InputController input, IAgentUi ui, ServiceSession? service = null, Action<Guid, AgentSessionTelemetry>? saveFinal = null)
    {
        _request = request;
        _desktop = new NormalDesktopGuard(request.Mode);
        _server = server;
        _api = new ServerApi(server);
        _invoker = AgentTransport.CreateInvoker(new Uri(server.Url));
        // 数据通道的 WebSocket：自带 TLS 时经 _invoker；系统 TLS 时经 SystemWebSocketInvoker（TCP 由我们建，设了 TCP_MAXRT，
        // 断网 90 秒以内连接不被系统掐掉；服务器那边对这条连接的 Ping 超时也是 90 秒）
        _socketInvoker = _invoker ?? AgentTransport.SystemWebSocketInvoker;
        _input = input;
        _ui = ui;
        _service = service;
        _telemetry = SessionTelemetry.Disabled || saveFinal is null ? null : new SessionTelemetry(AgentService.Version,
            agentMode: _service is null ? "user" : "service", tlsMode: _invoker is null ? "system" : "managed");
        if (service is not null)
        {
            service.Filter.Blocked += OnElevatedBlocked;
            _grant = service.Grant;
            _gate = new DesktopGate(request.Mode, kind => DecideDesktop(kind, request));
            UpdateElevatedFilter();
            _gate.Stale += OnGateStale;
            _gate.StaleDropped += OnStaleDropped;
        }
        if (_telemetry is not null)
            _reporter = new SessionTelemetryReporter(_api.PutSessionTelemetryAsync, Id, _telemetry, BuildTelemetry, saveFinal!, _cts.Token);
        _realtime = new SessionRealtimeCoordinator(_api, () => Id, _clock, _net, _telemetry, _cts.Token,
            () => _peer, (state, generation, detail) => Send(RemoteFrames.Transport(state, generation, detail)));
        var media = new SessionMediaContext(_clock, _cts.Token, _net, _realtime, _counters, _telemetry, MediaConnected, Send, CreateCaptureProbe);
        _videoPipeline = new SessionVideoPipeline(media, this, sourceFactory, validatedEncoders, () => service?.Attacher(),
            service?.FullTokenValidatedOutputs, () => _lineRttMs, Features, Finish);
        _realtime.ConfigChanged += _videoPipeline.ResendConfig;
        _realtime.KeyFrameRequested += _videoPipeline.RequestKeyFrame;
        _audioPipeline = new SessionAudioPipeline(media, audioFactory, AudioDesktop, service is null ? null : ServiceConfirms, PublishAudio);
    }

    private bool MediaConnected() => _peer && _connection is not null;
    private IDesktopProbe? CreateCaptureProbe() =>
        _service?.Probe is SystemDesktopProbe ? new SystemDesktopProbe(_service.OwnSession) : _service?.Probe;

    public Guid Id => _request.SessionId;
    public AgentSessionRequest Request { get => _request; set => _request = value; }

    /// <summary>会话自己结束了（服务端关闭、连不上），值是原因。</summary>
    public Task<string> Finished => _finished.Task;

    public void Start()
    {
        _clipboardSeq = _ui.ClipboardSequence;
        if (_service is { } service)
        {
            StartMediaSender();
            StartDesktopWatch(service);
            StartInputPump(service);
        }
        _main = Task.Run(RunAsync);
        _video = new Thread(_videoPipeline.Run) { IsBackground = true, Name = "remote-video" };
        _video.Start();
        _audio = new Thread(_audioPipeline.Run) { IsBackground = true, Name = "remote-audio" };
        _audio.Start();
        _reporter?.Start();
    }

    internal void Finish(string reason) => _finished.TrySetResult(reason);

    /// <summary>
    /// 遥测：这台电脑到服务器的连接用的是哪种密钥交换（后量子迁移第 0 期，见 <see cref="KeyExchange"/>）。
    /// 等开头最忙的几秒过去再问，不和连数据通道、出第一帧抢；量不到就是 null。
    /// </summary>
    private async Task MeasureKeyExchangeAsync(SessionTelemetry telemetry, CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            var kex = await _api.GetKeyExchangeAsync(ct);
            telemetry.SetKeyExchange(kex);
            AgentLog.Info($"到服务器的连接用的密钥交换：{kex ?? "没量到（不经 Cloudflare 或出错）"}");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            AgentLog.Warn($"量密钥交换出错：{ex.Message}");
        }
    }

    // ---- 连接 ----

    private async Task RunAsync()
    {
        var ct = _cts.Token;
        var lastUp = DateTime.UtcNow;
        var delay = 500;
        // 新服务器在会话请求里带着线路能力，老服务器仍需要单独询问。
        _ = _realtime.ProbeRealtimeAsync(_request, ct);
        if (_telemetry is { } telemetry) _ = MeasureKeyExchangeAsync(telemetry, ct);
        var connectedBefore = false;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var socket = new ClientWebSocket();
                socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
                socket.Options.CollectHttpResponseDetails = true;
                _server.Apply(socket.Options);
                try
                {
                    // 系统没有 TLS 1.3 时经程序自带的 TLS 1.3 连（_invoker 不为空）
                    await socket.ConnectVia(_server.WebSocketUri($"/ws/remote/{Id}/agent"), _socketInvoker, ct);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    var status = socket.HttpStatusCode;
                    socket.Dispose();
                    if (status is HttpStatusCode.NotFound or HttpStatusCode.Conflict or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                    {
                        Finish("ended");
                        return;
                    }
                    if (DateTime.UtcNow - lastUp > ReconnectWindow)
                    {
                        _telemetry?.OnError("数据通道 90 秒都没连上，会话结束");
                        Finish("连不上服务器");
                        return;
                    }
                    AgentLog.Warn($"远程数据通道连接失败，{delay} ms 后重试：{ex.Message}");
                    _telemetry?.OnError($"数据通道连接失败：{ex.Message}");
                    await Task.Delay(delay, ct);
                    delay = Math.Min(delay * 2, 5000);
                    continue;
                }

                if (connectedBefore) _telemetry?.OnWsReconnect();
                connectedBefore = true;
                delay = 500;
                AgentLog.Info($"远程数据通道已连接：{Id}");
                var connection = new Connection(socket);
                _connection = connection;
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var sender = SendLoopAsync(connection, linked.Token);
                var stats = StatsLoopAsync(linked.Token);
                WebSocketCloseStatus? closed = null;
                try
                {
                    closed = await ReceiveLoopAsync(socket, ct);
                    if (!ct.IsCancellationRequested) _telemetry?.OnWsClosed($"closed:{(closed is { } status ? (int)status : 0)}");
                }
                catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException)
                {
                    AgentLog.Warn($"远程数据通道断开：{ex.Message}");
                    if (!ct.IsCancellationRequested)
                    {
                        _telemetry?.OnError($"数据通道断开：{ex.Message}");
                        _telemetry?.OnWsClosed($"error:{(ex is WebSocketException ws ? ws.WebSocketErrorCode.ToString() : ex.GetType().Name)}");
                    }
                }
                _connection = null;
                SetPeer(false);
                await linked.CancelAsync();
                await Task.WhenAll(sender, stats);
                socket.Dispose();
                lastUp = DateTime.UtcNow;
                if ((int?)closed is RelayCloseCodes.Ended or RelayCloseCodes.Replaced)
                {
                    Finish("ended");
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AgentLog.Error("远程会话出错", ex);
            _telemetry?.OnError($"远程会话出错：{ex.Message}");
        }
        finally
        {
            Finish("stopped");
        }
    }

    private async Task SendLoopAsync(Connection c, CancellationToken ct)
    {
        try
        {
            await foreach (var frame in c.Outgoing.Reader.ReadAllAsync(ct))
            {
                if (_gate is null) await c.Socket.SendAsync(frame, WebSocketMessageType.Binary, true, ct);
                // 服务模式：画面、声音出队时再对一次段号（收紧之前排进去的扔掉，见 HandOff）
                else if (HandOff(c.Socket, frame, ct) is { } send) await send;
                else continue;
                if (frame.Length > 0)
                {
                    if (frame[0] == (byte)RemoteFrameType.VideoFrame) _telemetry?.VideoSent();
                    else if (frame[0] == (byte)RemoteFrameType.Audio) NoteAudioSent();
                }
            }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException or ObjectDisposedException)
        {
            // 接收循环会发现连接断了
        }
    }

    /// <summary>放进当前连接的发送队列；队列满（网络发不动）或没连着时返回 false。</summary>
    private bool Send(byte[] frame) => _connection?.Outgoing.Writer.TryWrite(frame) ?? false;

    private async Task<WebSocketCloseStatus?> ReceiveLoopAsync(ClientWebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        while (true)
        {
            var count = 0;
            ValueWebSocketReceiveResult r;
            do
            {
                if (count == buffer.Length)
                {
                    if (buffer.Length >= 4 * RemoteFrames.MaxTextBytes) throw new WebSocketException("控制端发来的消息太大");
                    Array.Resize(ref buffer, buffer.Length * 2);
                }
                r = await socket.ReceiveAsync(buffer.AsMemory(count), ct);
                if (r.MessageType == WebSocketMessageType.Close) return socket.CloseStatus;
                count += r.Count;
            } while (!r.EndOfMessage);

            if (r.MessageType == WebSocketMessageType.Text)
            {
                try
                {
                    var notice = JsonSerializer.Deserialize<RelayNotice>(buffer.AsSpan(0, count), JsonSerializerOptions.Web);
                    if (notice?.Type == "peer") SetPeer(notice.Connected);
                }
                catch (JsonException) { }
                continue;
            }
            var frame = RemoteFrames.ParseControl(buffer.AsSpan(0, count));
            // 在等待剪贴板和判断桌面能否接收输入之前记时，显示器睡着时第一下键鼠也能请求唤醒。
            if (_peer && SessionDisplayPower.IsViewerInput(_request.Mode, frame))
                Volatile.Write(ref _lastViewerInputAt, Environment.TickCount64);
            // 服务模式：打的字（可能是密码）、剪贴板的内容解出来以后就把收数据的缓冲清掉，不留在内存里
            if (_gate is not null && frame is ControlFrame.Text or ControlFrame.Clipboard) Array.Clear(buffer, 0, count);
            // 收到时桌面状态的样子（服务模式还有段号、围栏）：在等剪贴板写完之前取，之后来的 DesktopSeen 不会放过这之前的点击
            var stamp = Stamp();
            if (frame is not (null or ControlFrame.FrameAck or ControlFrame.Pong or ControlFrame.Clipboard or ControlFrame.ReleaseAll) && !_clipboardWrite.IsCompleted)
                await Task.WhenAny(_clipboardWrite, Task.Delay(1000, ct));
            Handle(frame, stamp);
        }
    }

    /// <summary>现在桌面状态的样子（普通模式只有代数，段号 0、围栏开着）。</summary>
    private GateStamp Stamp()
    {
        if (_gate is null) return new GateStamp(_desktop.Generation, 0, true);
        lock (_desktop) return _gate.Snapshot();
    }

    private void SetPeer(bool connected)
    {
        // 换了一条连接（或者对面走了）：在途的帧不会再确认，线路的往返时间也要重新量
        _net.ResetPath();
        _pings.Clear();
        _lineRttMs = 0;
        // 控制端被新标签页替换时，中继会直接通知新对端已连接。
        _audioPipeline.Reset();
        // 帧率限制是上一个控制端要的（它的设备慢）；新来的会不会说、要不要限，等它自己说
        _videoPipeline.ResetFrameLimit();
        // 本地画指针也是上一个控制端说的：新来的说了 ViewerHello 才用，没说（老网页）就照旧画进画面
        _videoPipeline.ResetViewer();
        lock (_desktop)
        {
            _desktop.ResetPeer();
            if (connected) _telemetry?.PeerConnected();
            if (_gate is null && _telemetryDesktop.HasValue)
            {
                _telemetry?.DesktopSegment(null, RemoteDesktopReason.None, false);
                _telemetryDesktop = null;
            }
            if (_gate is { } gate)
            {
                // 服务模式：新来的控制端还没说过 ViewerHello、什么都没看过
                gate.ResetPeer();
                TrackDesktop(gate);
                // 控制端不在时这台电脑上复制的不发给新来的（可能是密码）：和普通模式换控制端时一样，只同步之后新复制的
                _clipboardSeq = _ui.ClipboardSequence;
                _clipboardText = null;
            }
            _peer = false;
            Volatile.Write(ref _lastViewerInputAt, long.MinValue);
            _displayPower?.Clear();
            if (_pump is null) _input.ReleaseAll();
        }
        // 服务模式：全部松开交给键鼠线程（在锁外说：它注入时也拿这把锁）
        _pump?.RequestReleaseAll();
        // 快速线路是上一个控制端要的：先回到中继，新来的想用会再说
        _realtime.StopRealtime(null);
        if (connected)
        {
            _videoPipeline.AnnounceToPeer();
            // 服务模式："管理员权限的窗口不能操作"对新来的控制端重新提醒
            if (_service is { } service)
            {
                service.Filter.ResetNotice();
                Interlocked.Exchange(ref _elevatedNoticeAt, -ElevatedNoticeMs);
                Interlocked.Exchange(ref _staleNoticeAt, -StaleNoticeMs);
            }
        }
        _peer = connected;
        AgentLog.Info(connected ? "控制端已连上，开始发画面" : "控制端不在，暂停采集");
        // 第一帧画面发出去之前先量一下线路：关键帧很大，它自己的往返时间里大半是传输时间，当不了基准
        if (connected) Ping();
    }

    private void Ping()
    {
        var sequence = Interlocked.Increment(ref _pingSequence);
        _pings[sequence] = _clock.ElapsedMilliseconds;
        if (!Send(RemoteFrames.Ping(sequence))) _pings.TryRemove(sequence, out _);
    }

    // ---- 控制端发来的帧 ----

    private void Handle(ControlFrame? frame, GateStamp stamp)
    {
        var generation = stamp.Generation;
        switch (frame)
        {
            case null:
                return;
            case ControlFrame.ViewerHello or ControlFrame.DesktopSeen:
                // 本地画指针两种模式都用得上
                if (frame is ControlFrame.ViewerHello hello) _videoPipeline.SetViewerFeatures(hello.Features);
                // 别的只有服务模式才用得上；普通模式和老版本一样不理（老版本根本不认识这两种帧）
                if (_gate is { } gate) OnViewerFrame(gate, frame);
                return;
            case ControlFrame.FrameAck ack:
                _net.OnAck(ack.TimestampMs, _clock.ElapsedMilliseconds);
                return;
            case ControlFrame.Pong pong:
                if (_pings.TryRemove(pong.Sequence, out var sentAt))
                {
                    var now = _clock.ElapsedMilliseconds;
                    _lineRttMs = (int)(now - sentAt);
                    _net.OnProbe(_lineRttMs, now);
                }
                return;
            case ControlFrame.RequestKeyFrame:
                // 控制端丢掉了解码器里的帧，不会再确认它们：在途的清空，马上发关键帧
                _net.ForgetInFlight();
                _videoPipeline.RequestKeyFrame();
                _telemetry?.OnKeyFrameRequested();
                if (SessionRealtimeCoordinator.VerboseLine) AgentLog.Info("快速线路：控制端经控制通道要关键帧");
                return;
            case ControlFrame.SetVideo v:
                _videoPipeline.SetVideo(v);
                return;
            case ControlFrame.SetQuality q:
                _videoPipeline.SetQuality(q);
                return;
            case ControlFrame.MaxFps m:
                _videoPipeline.LimitFps(m);
                return;
            case ControlFrame.SelectMonitor m:
                if (_gate is { } monitorGate)
                {
                    lock (_desktop)
                    {
                        if (_videoPipeline.MonitorIndex != m.Index && monitorGate.Kind != RemoteDesktopKind.Normal && monitorGate.BumpEpoch())
                            _pump?.RequestReleaseAll();
                        _videoPipeline.MonitorIndex = m.Index;
                        if (_peer) ReportDesktop(monitorGate);
                    }
                }
                else _videoPipeline.MonitorIndex = m.Index;
                _videoPipeline.RequestReconfigure();
                return;
            case ControlFrame.SetAudio a:
                _audioPipeline.SetEnabled(a.On);
                return;
            case ControlFrame.SetTransport t:
                _realtime.SetTransport(t.Transport);
                return;
            case ControlFrame.ReceiverReport r:
                _realtime.ReceiverReport(r);
                return;
        }

        if (_pump is { } pump)
        {
            if (frame is ControlFrame.SpecialKey { Id: RemoteSpecialKey.CtrlAltDel }) RequestSecureAttention(stamp);
            else PostInput(pump, frame, stamp);
            return;
        }
        lock (_desktop)
        {
            if (frame is ControlFrame.ReleaseAll) _input.ReleaseAll();
            else if (_peer && !_cts.IsCancellationRequested && _desktop.CanControl(generation)) HandleInput(frame, generation);
            else if (frame is ControlFrame.MouseMove or ControlFrame.MouseButton or ControlFrame.Wheel or ControlFrame.Key
                or ControlFrame.Text or ControlFrame.SpecialKey) _telemetry?.OnInputDropped();
        }
    }

    /// <summary>
    /// 服务模式：键鼠带着收到时的样子（代数、段号、围栏）交给键鼠线程，按收到的顺序注入（那边拿着锁再看一次能不能发）。
    /// 剪贴板还在这里写：之后的键鼠在收数据的线程上等它写完才交过去，Ctrl+V 粘出来的是新内容。
    /// </summary>
    private void PostInput(InputPump pump, ControlFrame frame, GateStamp stamp)
    {
        if (frame is ControlFrame.Text text)
        {
            lock (_desktop)
            {
                if (_gate!.Generation != stamp.Generation) { _telemetry?.OnInputDropped(); return; }
                if (_gate.TextTooLong(text.Value))
                {
                    _telemetry?.OnInputDropped();
                    Send(RemoteFrames.Status(RemoteStatusCode.Unsupported, "这个界面上一次最多输入 256 个字"));
                    return;
                }
            }
        }
        switch (frame)
        {
            case ControlFrame.Clipboard c:
                lock (_desktop)
                {
                    if (stamp.FenceOpen && _peer && !_cts.IsCancellationRequested && ClipboardAllowed(stamp.Generation)) _clipboardWrite = WriteClipboardAsync(c.Value, stamp.Generation);
                }
                break;
            case ControlFrame.MouseMove or ControlFrame.MouseButton or ControlFrame.Wheel or ControlFrame.Key or ControlFrame.Text
                or ControlFrame.SpecialKey or ControlFrame.ReleaseAll:
                pump.Post(new InputItem(frame, stamp.Generation, stamp.Epoch, stamp.FenceOpen));
                break;
        }
    }

    /// <summary>服务模式：在键鼠线程上、拿着 _desktop 锁调的（只是 SendInput，不等东西）。</summary>
    private InputApplied ApplyInput(ControlFrame frame)
    {
        RefreshElevatedFilter();
        // InputController 把权限过滤和零滚动等空操作都视为已处理。应送到系统的操作查实际投递数，每次被挡都记一笔。
        var result = InputApplied.Blocked;
        var delivered = false;
        _input.ApplyRemote(() =>
        {
            var before = _input.Delivered;
            var ok = frame is ControlFrame.Text t ? _input.Text(t.Value) : Inject(frame);
            delivered = _input.Delivered > before;
            if (!ok) result = InputApplied.Failed;
            else if (delivered || !IsOperation(frame) || frame is ControlFrame.Wheel { Dx: 0, Dy: 0 } or ControlFrame.Key { ScanCode: 0 }
                     or ControlFrame.Text { Value.Length: 0 }) result = InputApplied.Sent;
        });
        if (result == InputApplied.Sent) NoteDelivered(frame, delivered);
        return result;
    }

    /// <summary>同上，文字以外的。返回 false = 系统没全收下。</summary>
    private bool Inject(ControlFrame frame)
    {
        switch (frame)
        {
            case ControlFrame.ReleaseAll:
                return _input.TryReleaseAll();
            case ControlFrame.MouseMove m:
                return _videoPipeline.CurrentScreen is not { } screen || _input.MouseMove(screen.Bounds, m.X, m.Y);
            case ControlFrame.MouseButton b:
                return _input.MouseButton(b.Button, b.Down);
            case ControlFrame.Wheel w:
                return _input.Wheel(w.Dx, w.Dy);
            case ControlFrame.Key k:
                return _input.Key(k.ScanCode, k.Down);
            case ControlFrame.SpecialKey s:
                if (!_input.Special(s.Id, out var delivered)) Send(RemoteFrames.Status(RemoteStatusCode.Unsupported, "Ctrl+Alt+Del 只能在那台电脑上按"));
                return delivered;
            default:
                return true;
        }
    }

    private void HandleInput(ControlFrame frame, int generation)
    {
        if (frame is ControlFrame.Clipboard c)
        {
            _input.ApplyRemote(() => _clipboardWrite = WriteClipboardAsync(c.Value, generation));
            return;
        }
        var sent = false;
        if (!_input.ApplyRemote(() => sent = frame is ControlFrame.Text t ? _input.Text(t.Value) : Inject(frame)) || !sent)
            _telemetry?.OnInputDropped();
    }

    private bool CanUseClipboard(int generation)
    {
        lock (_desktop) return _peer && !_cts.IsCancellationRequested && ClipboardAllowed(generation);
    }

    /// <summary>拿着 _desktop 锁调：普通模式看 NormalDesktopGuard；服务模式只在平常的桌面上（<see cref="DesktopGate.CanUseClipboard"/>）。</summary>
    private bool ClipboardAllowed(int generation) => _gate?.CanUseClipboard(generation) ?? _desktop.CanControl(generation);

    private async Task WriteClipboardAsync(string text, int generation)
    {
        try
        {
            // 调用方已持有桌面状态锁；读剪贴板的轮询可能比写完后的 continuation 更早拿到新文字。
            _clipboardText = text;
            await _ui.WriteClipboardAsync(text, () => CanUseClipboard(generation));
            lock (_desktop)
            {
                if (!ClipboardAllowed(generation)) return;
                _clipboardSeq = _ui.ClipboardSequence; // 自己写的不再同步回去
            }
        }
        catch (Exception ex)
        {
            AgentLog.Warn($"写剪贴板失败：{ex.Message}");
        }
    }

    // ---- 统计、探测、剪贴板 ----

    private async Task StatsLoopAsync(CancellationToken ct)
    {
        using var process = Process.GetCurrentProcess();
        var cpuBefore = process.TotalProcessorTime;
        var wallBefore = _clock.Elapsed;
        var (framesBefore, bytesBefore, measuredBefore, captureBefore, encodeBefore) = _counters.ReadTotals();
        var tick = 0;
        var lastTarget = 0;
        Line? lastLine = null;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(500, ct);
                if (_peer && _request.Mode == RemoteSessionMode.Control) await SyncClipboardAsync();
                if (_peer)
                {
                    // 没回来的探测包只留最近的（老版本网页不回 Pong）
                    var now = _clock.ElapsedMilliseconds;
                    foreach (var (sequence, sentAt) in _pings)
                        if (now - sentAt > 30_000) _pings.TryRemove(sequence, out _);
                    Ping();
                    _realtime.CheckRealtime();
                }
                if (++tick % 2 != 0) continue;

                process.Refresh();
                var cpu = process.TotalProcessorTime;
                var wall = _clock.Elapsed;
                var (frames, bytes, measured, captureTicks, encodeTicks) = _counters.ReadTotals();
                var seconds = Math.Max(0.001, (wall - wallBefore).TotalSeconds);
                var cpuPercent = (int)((cpu - cpuBefore).TotalSeconds / seconds / Environment.ProcessorCount * 100);
                // 画面走哪条线路，码率和往返时间就报哪条的
                var line = _realtime.Current is { Confirmed: true } confirmed ? confirmed : null;
                IRateController net = line is not null ? line.Rate : _net;
                if (!ReferenceEquals(line, lastLine))
                {
                    lastLine = line;
                    lastTarget = 0;
                }
                var target = net.TargetKbps;
                if (_peer)
                {
                    // 往返时间：探测包量到的线路延迟；老版本网页不回探测包，就用最近一帧画面从发出到确认的时间
                    var rtt = line is not null ? line.Rate.LastRttMs : _lineRttMs > 0 ? _lineRttMs : _net.LastRttMs;
                    var (captureMs10, encodeMs10, flags) = _counters.FrameCost(measured - measuredBefore, captureTicks - captureBefore, encodeTicks - encodeBefore);
                    // 没发过 SetVideo 的是旧网页：它按"目标码率低于上限的四成"提示网络较慢，上限 8000 时 3200 kbps 以下都算慢，
                    // 而画面不动时目标码率不往上涨，快网上也常年显示网络较慢。报给它的上限最多 5000：门槛是 2000 kbps，和新网页一样
                    var max = _videoPipeline.SettingsSeen ? net.MaxKbps : Math.Min(net.MaxKbps, LegacyReportedMaxKbps);
                    var sentFps = (int)Math.Round((frames - framesBefore) / seconds);
                    var sentKbps = (int)((bytes - bytesBefore) * 8 / 1000 / seconds);
                    Send(RemoteFrames.Stats(new StatsFrame(sentFps, sentKbps, cpuPercent, rtt, target, max, captureMs10, encodeMs10, flags)));
                    if (_telemetry is { } telemetry)
                    {
                        // 这一秒一帧没编：采集、编码用时没有量到（不是 0 ms）
                        var costed = measured > measuredBefore;
                        var size = _counters.EncodedSize;
                        telemetry.Sample(new SessionSecond(sentFps, sentKbps, target, costed ? captureMs10 / 10.0 : null, costed ? encodeMs10 / 10.0 : null,
                            cpuPercent, rtt, (flags & RemoteStatsFlags.CpuBound) != 0, line is not null, _videoPipeline.Settings,
                            (int)(size >> 32), (int)(size & 0xFFFF_FFFF), _secureDesktop));
                    }
                    // 码率明显变了记一笔：事后看日志能知道当时网络怎么样
                    if (lastTarget == 0 || Math.Abs(target - lastTarget) > lastTarget / 3)
                    {
                        AgentLog.Info($"网络：目标码率 {target} kbps（上限 {net.MaxKbps}），线路往返 {net.MinRttMs} ms{(line is not null ? "（快速线路）" : "")}");
                        lastTarget = target;
                    }
                }
                (cpuBefore, wallBefore, framesBefore, bytesBefore) = (cpu, wall, frames, bytes);
                (measuredBefore, captureBefore, encodeBefore) = (measured, captureTicks, encodeTicks);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>这台电脑上复制了新文字 → 发给控制端。会话开始前剪贴板里已有的内容不发（可能是密码）。</summary>
    private async Task SyncClipboardAsync()
    {
        int generation;
        lock (_desktop)
        {
            generation = _gate?.Generation ?? _desktop.Generation;
            if (!CanUseClipboard(generation)) return;
            var seq = _ui.ClipboardSequence;
            if (seq == _clipboardSeq) return;
            _clipboardSeq = seq;
        }
        try
        {
            var text = await _ui.ReadClipboardAsync(() => CanUseClipboard(generation));
            lock (_desktop)
            {
                if (!CanUseClipboard(generation) || string.IsNullOrEmpty(text) || text == _clipboardText) return;
                _clipboardText = text;
                var clip = RemoteFrames.Clipboard(text);
                if (_gate is null) Send(clip);
                else SendClipboard(clip, generation);
            }
        }
        catch (Exception ex)
        {
            AgentLog.Warn($"读剪贴板失败：{ex.Message}");
        }
    }

    private RemoteFeatures Features()
        => RemoteFeatures.Audio | RemoteFeatures.AdaptiveBitrate | RemoteFeatures.VideoSettings | RemoteFeatures.LocalCursor
            | (_realtime.Offered ? RemoteFeatures.Realtime : RemoteFeatures.None)
            | SecureAttentionFeature();

    private void NoteAudioSent() => _telemetry?.OnAudioSent(AudioFormat.FrameSamples * 1000 / AudioFormat.SampleRate);

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        _displayPower?.Dispose();
        _realtime.StopRealtime(null); // 最后一份遥测要包含刚才取消的接通尝试。
        if (_pump is { } pump)
        {
            // 服务模式：键鼠线程先把按着的都松开再退出；最多等 1 秒（SendInput 卡住了就不等它了）。在线程池上等，不占调用的线程
            pump.RequestReleaseAll();
            if (!await Task.Run(() => pump.Complete(TimeSpan.FromSeconds(1))))
                AgentLog.Warn($"键鼠线程（{InputPump.ThreadName}）1 秒内没退出，不等它了");
        }
        else _input.ReleaseAll();
        // 键鼠队列收尾丢掉的输入也进最后一份。落盘和后面的清理并行，发送交给常驻进程。
        var telemetry = _reporter?.ReportFinalAsync() ?? Task.CompletedTask;
        if (_watch is { } watch)
        {
            if (!await Task.Run(() => watch.Stop(TimeSpan.FromSeconds(1))))
                AgentLog.Warn($"{DesktopWatch.ThreadName} 线程 1 秒内没退出，不等它了");
            AgentLog.Info($"这次远程在各种界面上的时间：{watch.Summary()}");
        }
        StopLockScreen();
        if (_connection?.Socket is { State: WebSocketState.Open } socket)
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", timeout.Token);
            }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException) { }
        }
        if (_main is not null) await Task.WhenAny(_main, Task.Delay(3000));
        _video?.Join(TimeSpan.FromSeconds(3));
        _audio?.Join(TimeSpan.FromSeconds(3));
        _mediaQueue?.Writer.TryComplete();
        if (_mediaTask is { } media) await Task.WhenAny(media, Task.Delay(3000));
        // 只等有时间上限的本地收尾，不等回网。
        await telemetry;
        _api.Dispose();
        Finish("stopped");
    }
}
