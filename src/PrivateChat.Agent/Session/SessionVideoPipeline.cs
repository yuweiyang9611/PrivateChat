using System.Diagnostics;
using System.Runtime.InteropServices;
using PrivateChat.Agent.Platform;
using PrivateChat.Agent.Video;
using PrivateChat.Contracts.Remote;
using Line = PrivateChat.Agent.Session.SessionRealtimeCoordinator.Line;

namespace PrivateChat.Agent.Session;

// 音视频线程共享会话时钟、取消信号、两条线路和计数器。
internal sealed record SessionMediaContext(Stopwatch Clock, CancellationToken Stopped, NetworkEstimator Relay,
    SessionRealtimeCoordinator Realtime, SessionMediaCounters Counters, SessionTelemetry? Telemetry,
    Func<bool> Connected, Func<byte[], bool> Send, Func<IDesktopProbe?> CreateProbe);

internal readonly record struct VideoDesktopEpoch(int Epoch, string? Name, RemoteDesktopKind Kind);
internal readonly record struct VideoDesktopSnapshot(VideoDesktopEpoch Desktop, bool See, bool Allowed, bool Reporting, bool Stuck);

/// <summary>采集线程在这些边界上向会话核对桌面。快照只用于安排采集，发送时仍要再核对。</summary>
internal interface IVideoDesktopHost
{
    bool ServiceMode { get; }
    int PeerGeneration { get; }
    bool HasRecentViewerInput();
    SessionDisplayPowerHost? StartDisplayPower(bool realScreen);
    VideoDesktopSnapshot ReadServiceDesktop(long now);
    bool ConfirmAttachment(int epoch, bool attached, bool checkForeground, ref nint? foreground);
    bool SourceDenied { get; }
    bool CanRetryDeniedCapture(IDesktopAttacher attacher);
    void CaptureRecovered();
    void DesktopWatchStuck();
    bool UpdateTrayPower(int peer, TrayDesktopDecision decision, long now, ref bool active);
    bool ObserveTrayDesktop(int peer, TrayDesktopDecision decision);
    bool FrameStillShown(VideoDesktopEpoch desktop, IDesktopProbe? probe, nint? foreground, bool denied);
    bool ServiceConfirms(RemoteDesktopKind kind);
    bool NeedsFreshFrame(int epoch);
    bool MarkFreshFrame(int epoch, uint timestamp);
    bool PublishVideo(Line? line, bool lineOnly, uint timestamp, EncodedFrame frame, int epoch);
}

// 采集线程和声音线程写累计值。统计线程在每个 WS 连接上用自己的基线计算增量。
internal sealed class SessionMediaCounters
{
    private int _framesSent;
    private long _bytesSent;
    /// <summary>主路径上编过的帧：采集（含比较变化）、编码（含转 NV12）各用了多少 Stopwatch 刻度，一共几帧。统计线程每秒算平均。</summary>
    private long _captureTicks;
    private long _encodeTicks;
    private int _measuredFrames;
    /// <summary>采集线程写：自动档因为什么降了分辨率（<see cref="RemoteStatsFlags"/> 的低两位）、现在按每秒几帧发。</summary>
    private volatile int _autoFlags;
    private volatile int _fpsInUse;
    /// <summary>采集线程写，统计线程读（遥测）：现在编的画面多大（高 32 位是宽、低 32 位是高；没有编码器时是 0）。</summary>
    private long _encodedSize;
    public (int Frames, long Bytes, int Measured, long CaptureTicks, long EncodeTicks) ReadTotals() =>
        (Volatile.Read(ref _framesSent), Interlocked.Read(ref _bytesSent), Volatile.Read(ref _measuredFrames),
            Interlocked.Read(ref _captureTicks), Interlocked.Read(ref _encodeTicks));

    public long EncodedSize => Interlocked.Read(ref _encodedSize);
    public void SetSize(int width, int height) => Interlocked.Exchange(ref _encodedSize, ((long)width << 32) | (uint)height);
    public void SetFps(int fps) => _fpsInUse = fps;
    public void SetAutoFlags(RemoteStatsFlags flags) => _autoFlags = (int)flags;
    public void CountBytes(int bytes) => Interlocked.Add(ref _bytesSent, bytes);

    public void CountVideo(int bytes)
    {
        Interlocked.Increment(ref _framesSent);
        CountBytes(bytes);
    }

    public void MeasureFrame(long captureTicks, long encodeTicks)
    {
        Interlocked.Add(ref _captureTicks, captureTicks);
        Interlocked.Add(ref _encodeTicks, encodeTicks);
        Interlocked.Increment(ref _measuredFrames);
    }

    /// <summary>
    /// 这一秒里平均每编一帧，采集、编码各用了多久（0.1 ms），和统计里该带的标志：自动档降没降分辨率、为什么降；
    /// 编了至少 5 帧、而且采集加编码平均占了一帧时间的八成五以上，就是这台电脑忙不过来了（CpuBound）。
    /// </summary>
    public (int CaptureMs10, int EncodeMs10, RemoteStatsFlags Flags) FrameCost(int frames, long captureTicks, long encodeTicks)
    {
        var flags = (RemoteStatsFlags)_autoFlags;
        if (frames <= 0) return (0, 0, flags);
        var captureMs = captureTicks * 1000.0 / Stopwatch.Frequency / frames;
        var encodeMs = encodeTicks * 1000.0 / Stopwatch.Frequency / frames;
        if (frames >= 5 && _fpsInUse is > 0 and var fps && captureMs + encodeMs >= AutoResolution.BusyShare * 1000.0 / fps)
            flags |= RemoteStatsFlags.CpuBound;
        return ((int)Math.Round(captureMs * 10), (int)Math.Round(encodeMs * 10), flags);
    }
}

internal sealed class SessionVideoPipeline(SessionMediaContext media, IVideoDesktopHost desktop, Func<IFrameSource> createSource,
    Func<IReadOnlyList<ValidatedEncoder>> validatedEncoders, Func<IDesktopAttacher?> createAttacher,
    IReadOnlySet<string>? validatedOutputs, Func<int> relayRtt, Func<RemoteFeatures> features, Action<string> finish)
{
    /// <summary>
    /// 帧率按画质设置的发（最高 30）：画面不动时不发，变化大时码率预算不够也会少发；控制端跟不上时它会请这边少发（MaxFps）。
    /// 控制端得先说一声它会这么做（连上后发一个 MaxFps），才按设置的帧率发；没说过的（还没更新的旧网页）照旧按以前流畅 / 清晰两档的帧率：
    /// 画面长边不超过 1280 时 20 帧，再大 15 帧。旧网页在慢设备上跟不上 30 帧又说不出来，中继线路会把它的确认来得晚当成网络堵，码率越压越低。
    /// </summary>
    private const int LegacyFps = 20, LegacyLargeFps = 15, LegacyLargeAbove = 1280;
    internal const int MinKbps = VideoBitrateDefaults.MinKbps;
    internal const int StartKbps = VideoBitrateDefaults.StartKbps;
    /// <summary>编码器不接受"按质量"时的老办法：变化停止后这么久里继续出帧，让固定码率的编码器把画质补上来（按时间算，不随帧率变）。</summary>
    private const int FallbackRefineMs = 400;
    /// <summary>控制端请求的每秒最多几帧（MaxFps）：-1 = 它没说过（旧网页，按老帧率），0 = 不限，其余是上限。换了控制端就作废。</summary>
    private volatile int _clientMaxFps = -1;
    /// <summary>后台关出错的硬件编码器超过这么久还没关完：记一笔。</summary>
    private const int DisposeSlowMs = 5000;
    /// <summary>
    /// 桌面复制建不起来、用着出了错，ScreenCapture 退回 GDI 后的名字的开头（"GDI（桌面复制不能用：DuplicateOutput1：…）"，见 Video/ScreenCaptures.cs）。
    /// 没验证过、强制 GDI 的名字不是这个开头（那不算出错）。
    /// </summary>
    private const string DdaFallbackPrefix = "GDI（桌面复制不能用";
    private volatile bool _announce;
    private volatile bool _keyRequested;
    private volatile bool _reconfigure;
    private volatile int _monitor = -1;
    /// <summary>画质设置：控制端什么都没说时是自动档。</summary>
    private volatile VideoSettings _settings = VideoSettings.Auto;
    /// <summary>这次会话里收到过 SetVideo：之后的 SetQuality 不理（新网页两个都发，后者是给老被控端看的）。</summary>
    private volatile bool _videoSettingsSeen;
    private volatile ScreenInfo? _current;
    private volatile bool _resendConfig;
    /// <summary>这个控制端在 ViewerHello 里说的（RemoteViewerFeatures）；换了控制端清掉，等新来的自己说。</summary>
    private volatile int _viewerFeatures;
    /// <summary>本地画指针要从头发（换了控制端、它又说了一遍 ViewerHello）。采集线程看到后清掉。</summary>
    private volatile bool _cursorReset;

    public VideoSettings Settings => _settings;
    public bool SettingsSeen => _videoSettingsSeen;
    public ScreenInfo? CurrentScreen => _current;
    public int MonitorIndex { get => _monitor; set => _monitor = value; }
    public void ResetFrameLimit() => _clientMaxFps = -1;
    public void RequestReconfigure() => _reconfigure = true;
    public void RequestKeyFrame() => _keyRequested = true;
    public void ResendConfig() => _resendConfig = true;

    public void AnnounceToPeer()
    {
        _announce = true;
        _keyRequested = true;
        _videoSettingsSeen = false;
    }

    /// <summary>换了控制端（或者它走了）：它说过的功能作废（本地画指针先停，照旧画进画面），等新来的说 ViewerHello。</summary>
    public void ResetViewer()
    {
        _viewerFeatures = 0;
        _cursorReset = true;
    }

    /// <summary>控制端说了它能做什么（ViewerHello，每次连上都说一遍）。说了 LocalCursor 的，指针由它自己画（见 LocalCursorPolicy）。</summary>
    public void SetViewerFeatures(RemoteViewerFeatures features)
    {
        var local = (features & RemoteViewerFeatures.LocalCursor) != 0;
        if (local != ((_viewerFeatures & (int)RemoteViewerFeatures.LocalCursor) != 0))
            AgentLog.Info(local ? "控制端自己画鼠标指针：改发指针的形状和位置，指针不再画进画面" : "控制端不自己画鼠标指针：指针画进画面");
        _viewerFeatures = (int)features;
        _cursorReset = true;
    }

    public void SetVideo(ControlFrame.SetVideo v)
    {
        var video = VideoSettings.From(v);
        _videoSettingsSeen = true;
        // 网页每次重连都把设置再发一遍：没变就沿用电脑负载的判断，网络降档由采集线程按新连接重判。
        if (video == _settings)
        {
            AgentLog.Info($"画质没变：{video.Name}");
            return;
        }
        _settings = video;
        _reconfigure = true;
        AgentLog.Info($"画质改成 {video.Name}：{video.Summary}");
    }

    public void SetQuality(ControlFrame.SetQuality q)
    {
        // 新网页先发 SetVideo、再发它给老被控端看（老的不认识 SetVideo）：收到过 SetVideo 就以那个为准
        if (_videoSettingsSeen) return;
        _settings = VideoSettings.FromLegacy(q.Preset);
        _reconfigure = true;
    }

    public void LimitFps(ControlFrame.MaxFps m)
    {
        var before = _clientMaxFps;
        if (m.Fps != before)
            AgentLog.Info(m switch
            {
                { Fps: 0 } => before < 0 ? "控制端跟不上时会说：按最高 30 帧发" : "控制端跟上了，帧率不再按它限制",
                _ when before > 0 && m.Fps > before => $"控制端缓过来了，放开到每秒最多 {m.Fps} 帧",
                _ => $"控制端解码跟不上，请这边每秒最多发 {m.Fps} 帧",
            });
        _clientMaxFps = m.Fps;
        media.Telemetry?.OnMaxFps(before, m.Fps);
        // 要得比之前少：之前那些"确认来得晚"是它在排队解码，不是网络堵——因此降的码率补回来
        if (m.Fps > 0 && (before <= 0 || m.Fps < before)) media.Relay.ReceiverWasBehind(media.Clock.ElapsedMilliseconds);
    }

    // 每次启动的截屏缓冲区和编码器只属于这个线程，退出时一起释放。
    public void Run() => new CaptureLoop(this, media, desktop, createSource, validatedEncoders, createAttacher,
        validatedOutputs, relayRtt, features, finish).Run();

    private sealed class CaptureLoop(SessionVideoPipeline controls, SessionMediaContext media, IVideoDesktopHost desktop, Func<IFrameSource> createSource,
        Func<IReadOnlyList<ValidatedEncoder>> validatedEncoders, Func<IDesktopAttacher?> createAttacher,
        IReadOnlySet<string>? validatedOutputs, Func<int> relayRtt, Func<RemoteFeatures> features, Action<string> finish)
    {
        // 下面这些状态只在 remote-video 线程上读写。
        private IFrameSource _source = null!;
        private bool _realScreen;
        private SessionDisplayPowerHost? _displayPower;
        private IDesktopAttacher? _videoDesktop;
        private IDesktopProbe? _videoProbe;
        private VideoDesktopEpoch _desktopEpoch = new(-1, null, RemoteDesktopKind.Unknown);
        private readonly CaptureSubmissions? _submissions = desktop.ServiceMode ? new() : null;
        private uint _traySession;
        private nint? _foreground;
        private long _retryAttachAt;
        private bool _watchStuck;
        private long _lastDesktopCheck = -10_000;
        private int _lastCheckedPeer = -1;
        private bool _trayPowerActive;
        private bool _secure;
        private readonly CaptureDenialWarning _denialWarning = new();
        private int _denials;
        private string? _lastProblem;
        private bool _workerDdaFailed;
        private bool _workerEncoderFailed;

        private IVideoEncoder? _encoder;
        private QualityPlanner? _planner;
        private VideoSettings? _built;
        private bool _softwareOnly;
        private bool _rebuildWanted;
        private string? _encoderNote;
        private string _pipelineCapture = "";
        private IReadOnlyList<ScreenInfo> _announced = [];
        private readonly AutoResolution _auto = new();
        private VideoSettings? _autoFor;
        private ScreenInfo? _autoScreen;
        private Line? _lastLine;
        private IRateController? _lastNet;
        private int _lastQuality;
        private int _fallbackRefine;
        private int _encodeDelayMs;
        private int _captureDelayMs;

        // 只和格式、步长都相同的上一帧比较。被拒的一次采集也可能改写来源缓冲区。
        private byte[] _previous = [];
        private FrameFormat _previousFormat = FrameFormat.Bgra;
        private int _previousStride;
        private bool _hasPrevious;
        private bool[] _changed = [];
        private bool _changedLastTime;
        private CapturedFrame? _lastFrame;
        private (ScreenInfo Screen, int Width, int Height)? _lastTarget;
        private bool _lastFrameOverwritten;
        private byte[] _nv12 = [];
        private bool _nv12Valid;
        private double _nextDue;
        private long _lastChangeAt = -10_000;
        private long _lastSentAt = -10_000;
        private uint _lastTimestamp;
        private bool _needEpochKey;
        private int _forcedFrames;
        private long _freshAt;
        // 本地画指针（见 LocalCursorPolicy）：现在怎么给、往控制端发什么
        private readonly LocalCursorSender _cursor = new();
        private LocalCursorMode _cursorMode = LocalCursorMode.Off;
        /// <summary>报指针时出了意外的错：这次远程里指针都画进画面（InVideo），不让它把采集带崩。</summary>
        private bool _cursorBroken;

        public void Run()
        {
            _encodeDelayMs = TestDelayMs(SessionRunner.TestEncodeDelayVariable);
            if (_encodeDelayMs > 0) AgentLog.Info($"测试：每编一帧多等 {_encodeDelayMs} ms × 像素数 ÷ 1280×720，最多 1000 ms（{SessionRunner.TestEncodeDelayVariable}，装成编码很慢的电脑）");
            _captureDelayMs = TestDelayMs(SessionRunner.TestCaptureDelayVariable);
            if (_captureDelayMs > 0) AgentLog.Info($"测试：每截一次屏多等 {_captureDelayMs} ms，不管截多大（{SessionRunner.TestCaptureDelayVariable}，装成截屏很慢的电脑）");
            // 系统计时器默认 15.6 ms 一跳，Sleep(几毫秒) 会睡到下一跳：每帧都晚到下一跳，30 fps 实际只有二十出头。会话期间调到 1 ms
            var fineTimer = timeBeginPeriod(1) == 0;
            try
            {
                _source = createSource();
                _videoDesktop = createAttacher();
                // 抓的是真屏幕（GDI、桌面复制）才查锁屏；测试画面不查。
                // 服务模式不在这里查：desktop-watch 线程每 50 ms 看一次（控制台换了会话也在那里看），这里只读 _gate
                _realScreen = _source.IsRealScreen;
                _displayPower = desktop.StartDisplayPower(_realScreen);
                _traySession = _realScreen && !desktop.ServiceMode ? ConsoleSession.CurrentProcessSession() : ConsoleSession.None;
                if (_realScreen && desktop.ServiceMode) _videoProbe = media.CreateProbe();
                while (!media.Stopped.IsCancellationRequested) RunFrame();
            }
            catch (Exception ex)
            {
                AgentLog.Error("采集 / 编码出错", ex);
                media.Telemetry?.OnError($"采集 / 编码出错：{ex.Message}");
                media.Send(RemoteFrames.Status(RemoteStatusCode.CaptureFailed, ex.Message));
                Thread.Sleep(300); // 让这条状态先发出去
                finish("采集失败");
            }
            finally
            {
                if (_cursor.ShapesSent > 0 || _cursor.PositionsSent > 0)
                    AgentLog.Info($"本地画指针：这次远程发了 {_cursor.ShapesSent} 个指针形状、{_cursor.PositionsSent} 次指针位置");
                _displayPower?.Dispose();
                if (fineTimer) timeEndPeriod(1);
                // 这里抛出去就是整个程序崩掉（线程上没人接）：显卡驱动关的时候出错也只记一笔
                DisposeQuietly(_encoder, "编码器");
                DisposeQuietly(_source, "截屏");
                DisposeQuietly(_videoDesktop, "桌面");
            }
        }

        private void RunFrame()
        {
            if (!media.Connected())
            {
                _displayPower?.Clear();
                _videoDesktop?.ReturnToOriginal();
                DisposeQuietly(_encoder, "编码器");
                _encoder = null;
                media.Counters.SetSize(0, 0);
                _hasPrevious = false;
                _denialWarning.ResetInterval();
                _cursor.Reset();
                Thread.Sleep(50);
                return;
            }
            // 第一份 VideoConfig 就要说清这次能不能走快速线路：控制端选了快速线路时只等那条线路的画面，
            // 不先从中继出画面再换过去。问服务器一般几百毫秒；问不到也最多等 2 秒，之后问到了再补发一次配置
            if (media.Realtime.WaitingForProbe)
            {
                Thread.Sleep(20);
                return;
            }

            var settings = controls._settings;
            // 离开了自动档：忘掉它是按哪份设置排的级，之后再切回自动档从最大的一级重新开始（放在这里：下面几处提前 continue 的轮次也算看到了）
            if (!settings.AutoResolution) _autoFor = null;
            // 控制端说它跟不上时按它说的帧率发；它没说过会说（旧网页）就按以前的帧率发（看现在编的画面有多大）。
            // 编码器按设置的帧率建，不跟着变：按质量编码时那只是名义上的帧率（极少数只能按固定码率编的电脑上，
            // 发得比名义帧率少时每帧还是按名义帧率分码率，实际码率会低一些）
            var longSide = _encoder is null ? 0 : Math.Max(_encoder.Width, _encoder.Height);
            var fps = controls._clientMaxFps switch
            {
                < 0 => Math.Min(settings.Fps, longSide <= LegacyLargeAbove ? LegacyFps : LegacyLargeFps),
                0 => settings.Fps,
                var cap => Math.Min(cap, settings.Fps),
            };
            media.Counters.SetFps(fps);
            var frameInterval = 1000.0 / fps;
            // 码率预算、在途帧数按整毫秒算就够了
            var frameMs = (int)Math.Round(frameInterval);
            var now = media.Clock.ElapsedMilliseconds;
            if (now < _nextDue)
            {
                // 两帧之间也看一眼指针（本地画指针时控制端那边的指针跟得上，不受帧率、码率限制）
                if (!_secure) UpdateCursor(now);
                Thread.Sleep((int)Math.Min(Math.Ceiling(_nextDue - now), 20));
                return;
            }
            _nextDue = Math.Max(_nextDue + frameInterval, now);

            // 锁屏 / UAC 提示：截不到桌面（GDI 截到黑屏，桌面复制被拒），告诉控制端原因
            var peer = desktop.PeerGeneration;
            var peerChanged = _lastCheckedPeer != peer;
            if (peerChanged)
            {
                _lastCheckedPeer = peer;
                // 重连会复用中继的 NetworkEstimator；让 CanCapture 也按换线路处理，只退回网络造成的降档。
                _lastNet = null;
                _denialWarning.ResetInterval();
            }

            if (desktop.ServiceMode)
            {
                if (!UpdateServiceDesktop(settings, now)) return;
            }
            else if (peerChanged || now - _lastDesktopCheck >= 1000 || (_displayPower is not null && _trayPowerActive != desktop.HasRecentViewerInput()))
            {
                if (!UpdateTrayDesktop(peer, now)) return;
            }
            if (_secure)
            {
                KeepPausedLineAlive(settings, now);
                return;
            }
            // 采集之前：要不要把指针画进画面这一帧就按新的来，"画在画面里"也先于这一帧告诉控制端
            UpdateCursor(now);

            var line = media.Realtime.Current;
            var lineOnly = line is { Confirmed: true };
            IRateController net = lineOnly ? line!.Rate : media.Relay;
            var context = new FrameContext(settings, line, lineOnly, net, now, frameInterval, frameMs);
            if (CanCapture(context)) CaptureFrame(context);
        }

        private bool UpdateServiceDesktop(VideoSettings settings, long now)
        {
            var snapshot = desktop.ReadServiceDesktop(now);
            var (epoch, name, kind) = snapshot.Desktop;
            var see = snapshot.See;
            if (_desktopEpoch.Epoch != epoch)
            {
                _desktopEpoch = snapshot.Desktop;
                _source.DesktopChanged(epoch, kind);
                if (!string.Equals(name, DesktopPolicy.WinlogonDesktop, StringComparison.OrdinalIgnoreCase)) _foreground = null;
                _retryAttachAt = 0;
                _forcedFrames = 0;
                _hasPrevious = _nv12Valid = false;
                _needEpochKey = controls._keyRequested = true;
                // 换了一段界面：指针的形状、位置从头发（这一段要是画进画面，UpdateCursor 会告诉控制端）
                _cursor.Reset();
                // 软件编码器可能晚一轮才交出上一帧。换段时清掉旧段的缓存。
                if (_encoder is { IsHardware: false } oldEncoder)
                {
                    _encoder = new H264Encoder(oldEncoder.Width, oldEncoder.Height, oldEncoder.Fps, settings.MaxKbps, quality: 30);
                    DisposeQuietly(oldEncoder, "软件编码器");
                }
            }
            var stale = snapshot.Allowed && !see;
            if (!see) _videoDesktop!.ReturnToOriginal();
            else if (now >= _retryAttachAt)
            {
                bool Attached() => _videoDesktop!.EnsureAttached(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase))
                    && string.Equals(_videoDesktop.Current, name, StringComparison.OrdinalIgnoreCase);
                var attached = Attached();
                if (!attached && _encoder is { IsHardware: true } hardware && _videoDesktop is DesktopFollower { Busy: true })
                {
                    media.Telemetry?.OnError("硬件编码器占用桌面，改用软件编码器");
                    _softwareOnly = true;
                    DisposeQuietly(hardware, "硬件编码器");
                    _encoder = null;
                    attached = Attached();
                }
                if (!desktop.ConfirmAttachment(epoch, attached, kind != RemoteDesktopKind.Normal && _realScreen, ref _foreground)) return false;
                if (!attached)
                {
                    _retryAttachAt = now + 1000;
                    see = false;
                }
            }
            else see = false;
            if (snapshot.Stuck && !_watchStuck)
            {
                _watchStuck = true;
                desktop.DesktopWatchStuck();
            }
            // 本来能看，只是 desktop-watch 太久没看：这一轮不采不发（画面停在上一帧），也不当成暂停——控制端那边没盖上"已暂停"，
            // 快速线路保活的那一帧（可能是黑的，见 _lastFrameOverwritten）发出去它会看到；它再看一次就接着采，不用从关键帧重来
            if (stale)
            {
                _denialWarning.ResetInterval();
                return false;
            }
            var s = !see || (_secure && snapshot.Reporting);
            // 系统说是平常的桌面、桌面复制还说被拒（被拒时先暂停，见 FrameStillShown）：它得再采一次才知道现在能不能用了
            // （每秒一次；采到的不要，恢复后从整幅比较重新开始）
            var deniedOnly = s && desktop.CanRetryDeniedCapture(_videoDesktop!);
            if (deniedOnly && now - _lastDesktopCheck >= 1000 && _lastTarget is { } retry)
            {
                _lastDesktopCheck = now;
                // 按最近一次采的那样再采（被拒的那一帧也算：第一帧就被拒时还没有要了的帧）；来源的缓冲区换成了这一次的
                _lastFrameOverwritten = true;
                var target = RetryCapture(retry);
                if (validatedOutputs is not null && _source.Name.StartsWith(DdaFallbackPrefix, StringComparison.Ordinal))
                    NoteWorkerDdaFailure(target);
                // DuplicateOutput 成功并不保证拿到了画面。未取到本段的真帧，或试采期间系统又锁上了，继续暂停。
                if (ScreenCaptures.Recovered(_source, epoch) && desktop.CanRetryDeniedCapture(_videoDesktop!))
                    desktop.CaptureRecovered();
            }
            WarnIfSourceStaysDenied(deniedOnly && desktop.SourceDenied, now);
            if (s != _secure) SetSecure(s);
            return true;
        }

        private bool UpdateTrayDesktop(int peer, long now)
        {
            _lastDesktopCheck = now;
            // 输入桌面不是普通桌面（UAC、Ctrl+Alt+Del）、锁屏标志不是明确解锁（Windows 11 锁屏幕布有时桌面仍叫 Default），
            // 或 PromptOnSecureDesktop=0 时前台是 consent.exe，都按安全界面暂停（关着失效）；再加上桌面复制被拒（E_ACCESSDENIED）
            var lockState = _realScreen ? ConsoleSession.Lock(_traySession) : ConsoleSession.LockState.Unknown;
            bool? unlocked = lockState switch
            {
                ConsoleSession.LockState.Unlocked => true,
                ConsoleSession.LockState.Locked => false,
                _ => null,
            };
            var desktopName = _realScreen ? InputDesktop.Name() : null;
            var consentState = string.Equals(desktopName, InputDesktop.Default, StringComparison.OrdinalIgnoreCase)
                ? SystemDesktopProbe.ProbeForegroundConsent(_traySession) : ForegroundConsentState.Unknown;
            TrayDesktopDecision Evaluate(bool denied) => TrayDesktopPolicy.Evaluate(_realScreen, desktopName, unlocked, consentState, denied);
            var decision = Evaluate(false);
            // 读取 SecureDesktop 可能触发 DuplicateOutput，只在明确允许的桌面上问。
            if (_realScreen && decision.Allowed && _source.SecureDesktop) decision = Evaluate(true);
            if (!desktop.UpdateTrayPower(peer, decision, now, ref _trayPowerActive)) return false;
            // 系统已经不锁屏了、桌面复制还说被拒：它得再采一次才知道现在能不能用了（采到的不要；解锁后从整幅比较重新开始）
            if (_secure && decision.Denied && _lastTarget is { } retry)
            {
                _lastFrameOverwritten = true;
                RetryCapture(retry);
                decision = Evaluate(_source.SecureDesktop);
            }
            // 普通模式里读取 SecureDesktop 也可能触发一次 DuplicateOutput 重试。
            ObserveCapture(_source);
            var s = !decision.Allowed;
            if (!desktop.ObserveTrayDesktop(peer, decision)) return false;
            WarnIfSourceStaysDenied(decision.Denied, now);
            if (s != _secure) SetSecure(s);
            return true;
        }

        private void KeepPausedLineAlive(VideoSettings settings, long now)
        {
            // 锁屏期间不采集。快速线路上隔一阵把锁屏前的那一帧再编一次发出去（内容没变，很小），不然轨道会被 Cloudflare 回收。
            // 对面要关键帧（丢的包补不回来了）、或者这条线路是锁屏期间才接上的（那头的解码器是空的）：马上发，而且编成关键帧，
            // 不然后面这些帧它一帧都解不出来，过一会儿就当线路断了
            if (media.Realtime.Current is { } held && _encoder is not null && _nv12Valid)
            {
                var wantKey = controls._keyRequested || !ReferenceEquals(held, _lastLine);
                if (wantKey || now - _lastSentAt >= SessionRealtimeCoordinator.LineKeepAliveMs)
                {
                    if (wantKey)
                    {
                        _lastLine = held;
                        controls._keyRequested = false;
                    }
                    var again = Math.Max((uint)now, _lastTimestamp + 1);
                    try
                    {
                        if (wantKey) _encoder.RequestKeyFrame();
                        if (_encoder.Encode(_nv12.AsSpan(0, _encoder.Width * _encoder.Height * 3 / 2), TimeSpan.FromMilliseconds(again)) is { } same)
                        {
                            _lastTimestamp = again;
                            if (_submissions is not null && same.CaptureTicks != TimeSpan.FromMilliseconds(again).Ticks) return;
                            held.Publisher.SendVideo(again, same.Data);
                            _lastSentAt = now;
                        }
                    }
                    catch (Exception ex) when (_encoder.IsHardware)
                    {
                        // 锁屏期间还得接着保活：先换上同样大小的软件编码器（下一次保活是关键帧），解锁后再照常重建一遍
                        var (heldWidth, heldHeight, heldFps) = (_encoder.Width, _encoder.Height, _encoder.Fps);
                        HardwareEncoderFailed(_encoder, ex);
                        _encoder = null;
                        _encoder = new H264Encoder(heldWidth, heldHeight, heldFps, _built?.MaxKbps ?? settings.MaxKbps, quality: 30);
                        media.Counters.SetSize(heldWidth, heldHeight);
                        _rebuildWanted = true;
                    }
                }
            }
        }

        /// <summary>
        /// 本地画指针（见 LocalCursorPolicy）：按控制端说过的、现在在哪种界面上、来源报不报得了指针定怎么给，告诉来源画不画进画面；
        /// 不画的时候看一眼指针，把形状和位置发给控制端（LocalCursorSender 管发什么、多久发一次）。
        /// Cursor 帧走中继的控制通道（和剪贴板、统计一样），画面在快速线路上时也是。还没采过画面（不知道画面多大）时不发。
        /// </summary>
        private void UpdateCursor(long now)
        {
            if (controls._cursorReset)
            {
                controls._cursorReset = false;
                _cursor.Reset();
            }
            var normalDesktop = !desktop.ServiceMode || _desktopEpoch.Kind == RemoteDesktopKind.Normal;
            var mode = LocalCursorPolicy.Decide((RemoteViewerFeatures)controls._viewerFeatures, normalDesktop, _source.ReportsPointer && !_cursorBroken);
            if (mode != _cursorMode)
            {
                if (mode == LocalCursorMode.InVideo || _cursorMode == LocalCursorMode.InVideo)
                    AgentLog.Info(mode == LocalCursorMode.InVideo
                        ? $"本地画指针：{(normalDesktop ? $"截屏（{_source.Name}）报不了指针" : "Windows 安全界面 / 锁屏上")}，指针照旧画进画面"
                        : "本地画指针：回到平常的桌面，指针不再画进画面");
                _cursorMode = mode;
                _source.SetLocalPointer(mode == LocalCursorMode.Local);
            }
            if (_lastTarget is not { } target)
            {
                _cursor.Reset();
                return;
            }
            try
            {
                if (mode == LocalCursorMode.Local) _source.PollPointer(target.Screen, target.Width, target.Height);
                _cursor.Update(mode, _source.Pointer, now, media.Send);
            }
            catch (Exception ex)
            {
                // 下一轮按 InVideo：指针画回画面里，并告诉控制端别自己画
                _cursorBroken = true;
                AgentLog.Error("本地画指针出错，这次远程改回把指针画进画面", ex);
                media.Telemetry?.OnError($"本地画指针出错：{ex.GetType().Name}：{ex.Message}");
            }
        }

        private bool CanCapture(FrameContext context)
        {
            var (settings, line, _, net, now, frameInterval, frameMs) = context;
            if (!ReferenceEquals(line, _lastLine))
            {
                // 线路变了：新线路那头的解码器是空的，回到中继时那边也早就不同步了，都从关键帧开始
                _lastLine = line;
                controls._keyRequested = true;
                if (line is null) media.Relay.ForgetInFlight();
            }
            if (!ReferenceEquals(net, _lastNet))
            {
                // 码率改由另一条线路的那一套来定：之前那条线路"一直很慢"的结论不作数了，自动档因为网络慢降的分辨率退回去重新判断
                _lastNet = net;
                if (settings.AutoResolution && settings == _autoFor && _auto.OnNetworkChanged(frameInterval, now) is { } back)
                {
                    AgentLog.Info(back);
                    media.Telemetry?.OnAutoStep(SessionTelemetry.AutoStep.Network);
                }
            }

            net.Tick(now);
            if (net.Stalled(now))
            {
                // 最早那帧十秒都没确认：控制端多半丢了它，从关键帧重新开始
                net.ForgetInFlight();
                controls._keyRequested = true;
                media.Telemetry?.OnStall();
            }
            // 码率预算用完了、或者前面的帧还堵在路上：先不采，等一等（延迟不累积）
            return net.CanSend(now, frameMs);
        }

        private void CaptureFrame(FrameContext context)
        {
            var (settings, line, _, net, now, frameInterval, _) = context;
            var screens = _source.Screens();
            var screen = ScreenCaptures.SelectScreen(screens, controls._monitor);
            if (screen is null) return; // 拔插时可能短暂没有任何输出
            var (width, height) = CaptureSize(settings, screen, net, frameInterval, now);
            // 快速线路刚接通、控制端还没在上面出画面：先编小一点（见 LineStart）
            if (line is { Confirmed: false }) (width, height) = LineStart.Size((width, height), screen.Bounds.Width, screen.Bounds.Height);

            // 采集（含比较变化）、编码（含转 NV12）各用了多久：统计里报给控制端，自动档据此判断这台电脑忙不忙得过来。
            // 先采集、再（需要时）重建编码器：桌面复制第一次采集时才知道这块显示器接在哪张卡上（编码器挑同一张卡上的），
            // 日志里也要写这一帧实际是怎么截的（桌面复制建不起来、这一帧已经退回 GDI 的话写的是 GDI）
            var captureStart = Stopwatch.GetTimestamp();
            var frame = Capture(_source, screen, width, height);
            // 测试钩子：截屏慢，截多大都一样慢
            if (_captureDelayMs > 0) Thread.Sleep(_captureDelayMs);
            var captureTicks = Stopwatch.GetTimestamp() - captureStart;
            _lastTarget = (screen, width, height);
            if (validatedOutputs is not null && _source.Name.StartsWith(DdaFallbackPrefix, StringComparison.Ordinal))
                NoteWorkerDdaFailure(screen);
            if (_submissions is not null && !FrameStillShown(_realScreen && _source.SecureDesktop))
            {
                // 这一帧不要：它的变化区域没比过，下一帧整幅重新比较；它盖掉了 _lastFrame 的内容（见 _lastFrameOverwritten）
                _hasPrevious = false;
                _lastFrameOverwritten = true;
                return;
            }
            _lastFrame = frame;
            _lastFrameOverwritten = false;
            var captureName = _source.Name;
            ObserveCaptureName(screen, captureName);

            var firstContent = _submissions is not null && _source.ContentEpoch == _desktopEpoch.Epoch && desktop.NeedsFreshFrame(_desktopEpoch.Epoch);
            ConfigureEncoder(settings, screens, screen, width, height, captureName, line, net);
            EncodeFrame(context, frame, width, height, captureTicks, firstContent);
        }

        private (int Width, int Height) CaptureSize(VideoSettings settings, ScreenInfo screen, IRateController net, double frameInterval, long now)
        {
            if (settings.AutoResolution)
            {
                // 自动档：换了设置或屏幕就从最大的一级重新排；之后网络持续很慢降一级、够快了再升回去（见 AutoResolution）
                if (settings != _autoFor || screen != _autoScreen)
                {
                    _auto.Reset(screen.Bounds.Width, screen.Bounds.Height, settings);
                    (_autoFor, _autoScreen) = (settings, screen);
                }
                // 画面在不在动：上一次采集时变了，或者最近 300 ms 里变过（和下面的 sustained 一样）
                var moving = _changedLastTime || now - _lastChangeAt < 300;
                if (_auto.OnNetwork(net.TargetKbps, moving, frameInterval, now) is { } step)
                {
                    AgentLog.Info(step);
                    media.Telemetry?.OnAutoStep(SessionTelemetry.AutoStep.Network);
                }
            }
            media.Counters.SetAutoFlags(settings.AutoResolution ? _auto.Flags : 0);
            return settings.AutoResolution ? _auto.Size : settings.Box(screen.Bounds.Width, screen.Bounds.Height);
        }

        private void ObserveCaptureName(ScreenInfo screen, string captureName)
        {
            if (_pipelineCapture.Length > 0 && captureName != _pipelineCapture && screen == controls._current)
            {
                // 同一块显示器上截屏方式变了：桌面复制出错（显卡驱动重置、同时复制桌面的程序太多……），这次远程退回了 GDI
                // （换了显示器时变了不算：那块可能本来就没验证过桌面复制）
                if (captureName != ScreenCapture.TemporaryGdi && _pipelineCapture != ScreenCapture.TemporaryGdi)
                {
                    AgentLog.Warn($"截屏改用 {captureName}（之前是 {_pipelineCapture}）");
                    media.Telemetry?.OnError($"截屏改用 {captureName}");
                }
                _pipelineCapture = captureName;
                if (_encoder is not null) media.Telemetry?.SetPipeline(_encoder.Name, _encoder.QualityMode, _pipelineCapture);
            }
        }

        private void ConfigureEncoder(VideoSettings settings, IReadOnlyList<ScreenInfo> screens, ScreenInfo screen, int width, int height,
            string captureName, Line? line, IRateController net)
        {
            if (_rebuildWanted || _encoder is null || _planner is null || controls._reconfigure || controls._announce || !ReferenceEquals(settings, _built)
                || _encoder.Width != width || _encoder.Height != height || _encoder.Fps != settings.Fps || screen != controls._current)
            {
                controls._reconfigure = false;
                _rebuildWanted = false;
                _built = settings;
                // 先关旧的再建新的（GeForce 上同时开着的硬件编码会话有上限）；建不起来抛出时 finally 里别再关一次
                DisposeQuietly(_encoder, "编码器");
                _encoder = null;
                _encoder = CreateEncoder(width, height, settings, screen);
                // 这次远程第一次采集、刚换了显示器时桌面复制就建不起来（同时复制桌面的程序太多、视频处理器建不起来……），
                // 上面"同一块显示器上变了"那一处不管（之前没记过、或者是另一块显示器）：在这里记进遥测的出错。
                // 名字和上次记的一样就不再记（中途退回的上面已经记过；退回后整个这次远程都是这个名字，换显示器、重连都不变）。
                // 日志不用再写：ScreenCapture 退回时记过原因，下面"编码 …"那一行最后也写着截屏方式
                if (captureName != _pipelineCapture && captureName.StartsWith(DdaFallbackPrefix, StringComparison.Ordinal))
                    media.Telemetry?.OnError($"截屏改用 {captureName}");
                _pipelineCapture = captureName;
                media.Counters.SetSize(width, height);
                media.Telemetry?.SetPipeline(_encoder.Name, _encoder.QualityMode, _pipelineCapture);
                _planner = new QualityPlanner(width, height, settings.Ceiling);
                _changed = new bool[FrameTiles.Count(width, height)];
                media.Relay.SetMax(settings.MaxKbps);
                line?.Rate.SetMax(settings.MaxKbps);
                net.ForgetInFlight();
                controls._current = screen;
                _hasPrevious = false;
                _nv12Valid = false;
                controls._resendConfig = false;
                media.Send(RemoteFrames.VideoConfig(new VideoConfigFrame(RemoteVideoCodec.H264, width, height, settings.Fps, screen.Index, features())));
                // 换了显示器、分辨率：指针的形状和位置跟着新配置重新发
                _cursor.Reset();
                if (controls._announce || !screens.SequenceEqual(_announced))
                {
                    media.Send(RemoteFrames.Monitors([.. screens.Select(s => new MonitorInfo(s.Index, s.Bounds.Width, s.Bounds.Height, s.IsPrimary))]));
                    _announced = screens;
                }
                controls._announce = false;
                controls._keyRequested = true;
                var normal = settings.AutoResolution ? _auto.Size : settings.Box(screen.Bounds.Width, screen.Bounds.Height);
                var lowered = line is { Confirmed: false } && (width, height) != normal ? "（快速线路刚接通，先发小画面）"
                    : !settings.AutoResolution ? "" : _auto.Reason switch
                {
                    AutoResolutionReason.Network => "（网络慢，降了分辨率）",
                    AutoResolutionReason.Cpu => "（电脑忙不过来，降了分辨率）",
                    _ => "",
                };
                // 编码器、截屏方式加在最后（e2e 按前面那一截认这一行）
                AgentLog.Info($"编码 {width}x{height} {settings.Fps} fps，码率上限 {settings.MaxKbps} kbps，显示器 {screen.Index}，画质 {settings.Name}{lowered}" +
                    (_encoder.QualityMode ? "" : "（这台电脑的编码器不支持按质量，用固定码率）") + $"，编码器 {_encoder.Name}，截屏 {_pipelineCapture}");
            }
            else if (controls._resendConfig)
            {
                // 问到服务器有快速线路时第一份配置已经发出去了（问得太慢，没等到）：补发一次，控制端才知道有这条线路
                controls._resendConfig = false;
                AgentLog.Info("补发一次画面配置：服务器有快速线路");
                media.Send(RemoteFrames.VideoConfig(new VideoConfigFrame(RemoteVideoCodec.H264, width, height, settings.Fps, screen.Index, features())));
            }
        }

        private bool FrameStillShown(bool denied) => desktop.FrameStillShown(_desktopEpoch, _videoProbe, _foreground, denied);

        private readonly record struct FrameContext(VideoSettings Settings, Line? Line, bool LineOnly, IRateController Rate,
            long Now, double IntervalMs, int FrameMs);

        private readonly record struct FramePlan(bool Key, bool Sustained, bool Refining, int Quality, bool ForceFresh, bool Learn, int? Bitrate);

        private void EncodeFrame(FrameContext context, CapturedFrame frame, int width, int height, long captureTicks, bool firstContent)
        {
            var now = context.Now;
            // 比较变化（算在采集里）。来源说了哪些块可能变了就只比那几块（桌面复制）；没有上一帧时整幅都算变了，用不着它
            var diffStart = Stopwatch.GetTimestamp();
            if (frame.Format != _previousFormat || frame.Stride != _previousStride) _hasPrevious = false;
            var nv12Frame = frame.Format == FrameFormat.Nv12;
            var length = nv12Frame ? width * height * 3 / 2 : frame.Stride * frame.Height;
            ReadOnlySpan<byte> current = frame.Data.AsSpan(0, length);
            ReadOnlySpan<byte> before = _hasPrevious ? _previous.AsSpan(0, length) : default;
            ReadOnlySpan<bool> hint = _hasPrevious && frame.ChangedHint is { } given && given.Length == _changed.Length ? given : default;
            var changedTiles = nv12Frame
                ? FrameTiles.DiffNv12(before, current, width, height, _changed, hint)
                : FrameTiles.Diff(before, current, width, height, frame.Stride, _changed, hint);
            captureTicks += Stopwatch.GetTimestamp() - diffStart;
            _changedLastTime = changedTiles > 0;
            if (PlanFrame(context, firstContent, changedTiles) is not { } plan) return;
            if (changedTiles > 0)
            {
                _lastChangeAt = now;
                if (_previous.Length < length) _previous = new byte[length];
                current.CopyTo(_previous);
                (_previousFormat, _previousStride) = (frame.Format, frame.Stride);
                _hasPrevious = true;
            }

            // 编码器的输入：桌面复制在显卡上已经转好了 NV12（BT.709、16–235，和编码器的输入类型一样），直接编；BGRA 在这里转（算在编码里）
            var size = width * height * 3 / 2;
            var convertStart = Stopwatch.GetTimestamp();
            ReadOnlySpan<byte> input;
            if (nv12Frame)
            {
                input = current;
                _nv12Valid = false; // _nv12 里不是这一帧了（进锁屏时再从最后一帧拷）
            }
            else
            {
                if (_nv12.Length < size) _nv12 = new byte[size];
                Nv12.FromBgra(frame.Bgra, frame.Stride, width, height, _nv12);
                input = _nv12.AsSpan(0, size);
                _nv12Valid = true;
            }
            var encodeTicks = Stopwatch.GetTimestamp() - convertStart;
            // 时间戳也是这一帧的编号：控制端按它确认，必须一帧比一帧大
            var ts = Math.Max((uint)media.Clock.ElapsedMilliseconds, _lastTimestamp + 1);
            var encodeStart = Stopwatch.GetTimestamp();
            EncodedFrame? output;
            var outputContent = false;
            var activeEncoder = _encoder!;
            try
            {
                if (plan.Key)
                {
                    controls._keyRequested = false;
                    activeEncoder.RequestKeyFrame();
                }
                if (plan.Bitrate is { } kbps) activeEncoder.SetBitrate(kbps);
                activeEncoder.SetQuality(plan.Quality);
                if (_submissions is null) output = activeEncoder.Encode(input, TimeSpan.FromMilliseconds(ts));
                else
                {
                    _lastTimestamp = ts;
                    output = _submissions.Encode(activeEncoder, input, ts, _desktopEpoch.Epoch, _source.ContentEpoch == _desktopEpoch.Epoch, out ts, out outputContent);
                }
            }
            catch (Exception ex) when (activeEncoder.IsHardware)
            {
                // 这一帧不发了；下一轮马上重建成软件编码器（不等出错的那个关完），从关键帧开始
                HardwareEncoderFailed(activeEncoder, ex);
                _encoder = null;
                return;
            }
            _lastQuality = plan.Quality;
            // 测试钩子：编码的活随像素数变，1280×720 上多等的就是设的那么多
            if (_encodeDelayMs > 0)
                Thread.Sleep((int)Math.Min(Math.Round(_encodeDelayMs * ((double)width * height / (1280 * 720))), 1000));
            encodeTicks += Stopwatch.GetTimestamp() - encodeStart;
            TrackFrameCost(context, changedTiles, plan.Sustained, captureTicks, encodeTicks);
            if (output is not { } encoded)
            {
                // 硬件编码器这一帧没等到（超时、它没要输入）：这一帧已经记成了 _previous，下一轮比出来没变化，
                // 画面不动（画质也补到顶了、中继上没有保活）就一直不再编，控制端一直看不到这次的变化。
                // 下一轮整幅编一个关键帧重发（硬件编码器自己也会强制关键帧，画质规划按关键帧算）；连着几次这样它会抛出、换软件编码器。
                // 软件编码器的 null 不一样：输出下一次调用时就出来了
                if (activeEncoder.IsHardware) controls._keyRequested = true;
                return;
            }
            if (_submissions is null) _lastTimestamp = ts;
            // 两条线路都按"中继上这一帧的大小"记账（6 字节帧头 + 数据），画质规划学到的东西换线路后还能用
            var bytes = 6 + encoded.Data.Length;
            if (activeEncoder.QualityMode && plan.Learn)
            {
                if (plan.Refining) _planner!.LearnRefine(plan.Quality, bytes);
                else _planner!.Learn(plan.Quality, _changed, changedTiles, plan.Key || encoded.IsKey, plan.Sustained, bytes);
            }
            DeliverFrame(context, ts, encoded, bytes, outputContent, plan.ForceFresh);
        }

        private FramePlan? PlanFrame(FrameContext context, bool firstContent, int changedTiles)
        {
            var (settings, line, _, net, now, frameInterval, frameMs) = context;
            var key = controls._keyRequested || _needEpochKey || firstContent;
            // 快速线路刚接通、控制端还没在上面出画面（见 LineStart）：每帧都卡在小预算里，也不补清晰（确认后按正常大小重建，补了也白补）
            var starting = line is { Confirmed: false };
            var sustained = now - _lastChangeAt < 300;
            var refining = false;
            var quality = 0;
            // 快速线路上屏幕不动也要隔一阵发一帧（内容没变，编出来很小），不然 Cloudflare 会把这条轨道回收掉
            var forceFresh = _forcedFrames > 0 && now - _freshAt >= (_forcedFrames == 2 ? 150 : 550 + Math.Clamp(Math.Max(relayRtt(), line?.Rate.LastRttMs ?? 0), 0, 3000));
            var keepAlive = (line is not null && now - _lastSentAt >= SessionRealtimeCoordinator.LineKeepAliveMs) || forceFresh;
            var learn = true;
            int? bitrate = null;
            if (_encoder!.QualityMode)
            {
                if (key || changedTiles > 0)
                {
                    var budget = net.ChangeBudget(now, sustained && !key, frameMs);
                    quality = _planner!.Plan(_changed, changedTiles, key, sustained, starting ? LineStart.Budget(budget) : budget, net.Credit(now));
                }
                else if (!starting && now - _lastChangeAt >= 150 && net.InFlight == 0
                    && _planner!.Refine(net.Credit(now), force: net.Idle(now) && now - _lastSentAt >= 1000) is { } to)
                {
                    // 画面停了：等前面的帧都确认了（线路是空的）再补清晰，一步一步来
                    quality = to;
                    refining = true;
                }
                else if (keepAlive)
                {
                    quality = _lastQuality;
                    learn = false;
                }
                else return null;
            }
            else
            {
                if (changedTiles == 0 && _fallbackRefine <= 0 && !key && !keepAlive) return null;
                _fallbackRefine = changedTiles > 0 ? (int)Math.Ceiling(FallbackRefineMs / frameInterval) : Math.Max(0, _fallbackRefine - 1);
                bitrate = Math.Clamp(starting ? LineStart.Kbps(net.TargetKbps) : net.TargetKbps, MinKbps, settings.MaxKbps);
            }
            return new FramePlan(key, sustained, refining, quality, forceFresh, learn, bitrate);
        }

        private void TrackFrameCost(FrameContext context, int changedTiles, bool sustained, long captureTicks, long encodeTicks)
        {
            var (settings, line, _, _, now, frameInterval, _) = context;
            media.Counters.MeasureFrame(captureTicks, encodeTicks);
            // 自动档只看画面持续在动时的帧：偶尔一帧（打字、鼠标）慢一点不要紧。
            // 电脑忙降了一级、或者降了发现没快多少又退回去：下一轮按新的大小重建编码器
            var rungBefore = _auto.Rung;
            // 快速线路刚接通时编的是小画面（见 LineStart），量到的用时不是自动档这一级的
            if (settings.AutoResolution && changedTiles > 0 && sustained && line is not { Confirmed: false }
                && _auto.OnFrameCost((captureTicks + encodeTicks) * 1000.0 / Stopwatch.Frequency, frameInterval, now) is { } cpuStep)
            {
                AgentLog.Info(cpuStep);
                media.Counters.SetAutoFlags(_auto.Flags);
                // 降到了更小的一级是"电脑忙降的"，回到了更大的一级是"降了没用退回去"
                media.Telemetry?.OnAutoStep(_auto.Rung > rungBefore ? SessionTelemetry.AutoStep.Cpu : SessionTelemetry.AutoStep.CpuUndo);
            }
        }

        private void DeliverFrame(FrameContext context, uint ts, EncodedFrame encoded, int bytes, bool outputContent, bool forceFresh)
        {
            var (_, line, lineOnly, net, now, _, _) = context;
            if (_submissions is not null && (_needEpochKey && !encoded.IsKey ||
                !desktop.ServiceConfirms(_desktopEpoch.Kind)))
            {
                controls._keyRequested = true;
                return;
            }
            if (_submissions is not null && !FrameStillShown(false))
            {
                controls._keyRequested = true;
                _hasPrevious = false;
                return;
            }
            if (!desktop.PublishVideo(line, lineOnly, ts, encoded, _desktopEpoch.Epoch)) return;
            _needEpochKey = false;
            if (forceFresh) _forcedFrames--;
            if (_submissions is not null && outputContent && encoded.IsKey && desktop.MarkFreshFrame(_desktopEpoch.Epoch, ts))
            {
                _freshAt = now;
                _forcedFrames = 2;
            }
            net.OnSent(ts, bytes, now);
            _lastSentAt = now;
            media.Counters.CountVideo(bytes);
            media.Realtime.FrameSent();
        }

        private void ObserveCapture(IFrameSource current)
        {
            if (media.Telemetry is null) return;
            var problem = current.LastProblem;
            var count = current.CaptureDeniedCount;
            if (problem is not null && (problem != _lastProblem || count != _denials))
                media.Telemetry.CaptureProblem(problem, count - _denials);
            (_lastProblem, _denials) = (problem, count);
        }

        private ScreenInfo RetryCapture((ScreenInfo Screen, int Width, int Height) retry)
        {
            var target = _source is ScreenCapture source
                ? source.DenialTarget(source.Screens(), controls._monitor, retry.Screen)
                : retry.Screen;
            _lastTarget = (target, retry.Width, retry.Height);
            Capture(_source, target, retry.Width, retry.Height);
            return target;
        }

        private CapturedFrame Capture(IFrameSource current, ScreenInfo target, int width, int height)
        {
            try
            {
                var frame = current.Capture(target, width, height);
                ObserveCapture(current);
                return frame;
            }
            catch (Exception ex)
            {
                media.Telemetry?.CaptureProblem(current.LastProblem ?? $"{ex.GetType().Name}：{Telemetry.HResults.Explain(ex)}", current.CaptureDeniedCount - _denials);
                throw;
            }
        }

        private void NoteWorkerDdaFailure(ScreenInfo screen)
        {
            if (_workerDdaFailed || validatedOutputs is null || screen.DeviceName is not { } name || !validatedOutputs.Contains(name)) return;
            _workerDdaFailed = true;
            media.Telemetry?.OnError("去特权后桌面复制不能用");
        }

        private void NoteWorkerEncoderFailure()
        {
            if (_workerEncoderFailed) return;
            _workerEncoderFailed = true;
            media.Telemetry?.OnError("去特权后硬件编码不能用");
        }

        // 建编码器：这次远程里硬件出过错就直接用软件的；否则按探测验证过的挑（同一张显卡上的优先），挑不上是软件的（note 说为什么）
        private IVideoEncoder CreateEncoder(int width, int height, VideoSettings settings, ScreenInfo screen)
        {
            if (_softwareOnly) return new H264Encoder(width, height, settings.Fps, settings.MaxKbps, quality: 30);
            var validated = validatedEncoders();
            // 桌面复制第一次采集之后才知道这块显示器接在哪张卡上；不知道是 0
            var vendor = (_source as IAdapterAwareSource)?.AdapterVendorId(screen) ?? 0;
            var created = VideoEncoders.Create(width, height, settings.Fps, settings.MaxKbps, validated, vendor, out var note);
            if (note != _encoderNote)
            {
                _encoderNote = note;
                if (note is not null)
                {
                    AgentLog.Info($"编码器：{note}");
                    // 探测验证过的硬件编码器这次起不来才是要查的问题（没有验证过的、用环境变量指定了软件编码器的都不算；
                    // 和 VideoEncoders 认环境变量的写法一样，software / sw 都算）
                    var forcedSoftware = EncoderChoice.ParseSwitch(Environment.GetEnvironmentVariable(VideoEncoders.SwitchVariable)) == EncoderSwitch.Software;
                    if (!created.IsHardware && validated.Count > 0 && !forcedSoftware)
                    {
                        media.Telemetry?.OnError($"硬件编码器没用上：{note}");
                        if (validatedOutputs is not null && validated.Any(v => v.QualityMode || v.PerFrameQp))
                            NoteWorkerEncoderFailure();
                    }
                }
            }
            return created;
        }

        // 进 / 出锁屏（安全桌面、服务模式下看不了的界面）
        private void SetSecure(bool s)
        {
            _secure = s;
            if (s)
            {
                // 留下锁屏前的最后一帧给快速线路保活：桌面复制给的 NV12 是来源的缓冲区（下一次采集就变了），拷一份。
                // BGRA 的来源编每一帧时已经转在 _nv12 里了。服务模式下那块缓冲区被没要的帧盖掉了：保活发黑的（Y 16、UV 128）
                if ((_submissions is not null || _lastFrameOverwritten) && _encoder is not null)
                {
                    var luma = _encoder.Width * _encoder.Height;
                    if (_nv12.Length < luma * 3 / 2) _nv12 = new byte[luma * 3 / 2];
                    _nv12.AsSpan(0, luma).Fill(16);
                    _nv12.AsSpan(luma, luma / 2).Fill(128);
                    _nv12Valid = true;
                }
                else if (_lastFrame is { Format: FrameFormat.Nv12 } kept && _encoder is not null && kept.Width == _encoder.Width && kept.Height == _encoder.Height)
                {
                    var keptSize = kept.Width * kept.Height * 3 / 2;
                    if (_nv12.Length < keptSize) _nv12 = new byte[keptSize];
                    kept.Data.AsSpan(0, keptSize).CopyTo(_nv12);
                    _nv12Valid = true;
                }
            }
            else
            {
                controls._keyRequested = true;
                // 锁屏期间可能为了让桌面复制重试采过（那几次的变化提示没用上）：整幅重新比较
                _hasPrevious = false;
            }
        }

        // 只在普通桌面连续被拒时重建，仍被拒就退避；同一场远程里遥测只提醒一次。
        private void WarnIfSourceStaysDenied(bool deniedWhileUnlocked, long now)
        {
            var action = _denialWarning.Observe(deniedWhileUnlocked, now);
            if (!action.Retry) return;
            AgentLog.Warn($"系统没在锁屏，截屏（{_source!.Name}）仍被拒，已等待 {action.DelaySeconds} 秒，第 {action.RetryAttempt} 次重新枚举显卡输出");
            if (action.Warn) media.Telemetry?.OnError("系统没在锁屏，桌面复制却一直被拒");
            if (_lastTarget is { } target) NoteWorkerDdaFailure(target.Screen);
            _source.RetryAfterDenial();
        }

        // 硬件编码器出错（驱动出错、超时）：记下原因，这个编码器本进程里不再选，这次远程之后只用软件编码器；不结束远程，下一帧是关键帧。
        // 出错的那个放到后台线程上关：连着超时多半是它在驱动里卡住了，关它（END_OF_STREAM、ShutdownObject）也可能卡住，
        // 在采集线程上关就一直建不了软件编码器、画面停住。之后采集线程不会再碰它（MF 的对象在线程池的 MTA 线程上关没问题）
        private void HardwareEncoderFailed(IVideoEncoder failed, Exception ex)
        {
            var reason = ex is EncoderFailedException ? ex.Message : $"{ex.GetType().Name}：{ex.Message}";
            if (ex is EncoderFailedException) AgentLog.Warn($"硬件编码器 {failed.Name} 出错，这次远程改用软件编码器：{reason}");
            else AgentLog.Error($"硬件编码器 {failed.Name} 出了意外的错，这次远程改用软件编码器", ex);
            media.Telemetry?.OnError($"硬件编码器 {failed.Name} 出错，改用软件编码器：{reason}");
            if (validatedOutputs is not null && validatedEncoders().Any(v => EncoderChoice.BaseName(v.Name) == EncoderChoice.BaseName(failed.Name)))
                NoteWorkerEncoderFailure();
            VideoEncoders.MarkFailed(failed.Name, reason);
            _softwareOnly = true;
            DisposeInBackground(failed, $"出错的硬件编码器 {failed.Name}");
            media.Counters.SetSize(0, 0);
            controls._keyRequested = true;
        }

        /// <summary>测试用的"多等多少毫秒"钩子（见 <see cref="SessionRunner.TestEncodeDelayVariable"/>、<see cref="SessionRunner.TestCaptureDelayVariable"/>）：没开就是 0，最多 1000。</summary>
        private static int TestDelayMs(string variable)
            => Environment.GetEnvironmentVariable("PRIVATECHAT_AGENT_TEST") == "1"
                && int.TryParse(Environment.GetEnvironmentVariable(variable), System.Globalization.CultureInfo.InvariantCulture, out var ms) && ms > 0
                ? Math.Min(ms, 1000) : 0;

        /// <summary>关掉编码器 / 截屏：硬件编码器、桌面复制关的时候驱动可能出错，记一笔就算了。</summary>
        private static void DisposeQuietly(IDisposable? disposable, string what)
        {
            if (disposable is null) return;
            try
            {
                disposable.Dispose();
            }
            catch (Exception ex)
            {
                AgentLog.Warn($"关掉{what}时出错：{ex.Message}");
            }
        }

        /// <summary>在线程池上关（出错的硬件编码器：关它可能卡在驱动里，别让采集线程等）；5 秒还没关完记一笔，之后关完了再记一笔。</summary>
        private static void DisposeInBackground(IDisposable disposable, string what)
        {
            var dispose = Task.Run(() => DisposeQuietly(disposable, what));
            _ = Task.Run(async () =>
            {
                if (await Task.WhenAny(dispose, Task.Delay(DisposeSlowMs)) == dispose) return;
                AgentLog.Warn($"关掉{what}过了 {DisposeSlowMs / 1000} 秒还没关完（多半卡在显卡驱动里）：远程照常用软件编码器");
                await dispose;
                AgentLog.Info($"{what}关完了");
            });
        }

        [DllImport("winmm.dll")] private static extern int timeBeginPeriod(int milliseconds);
        [DllImport("winmm.dll")] private static extern int timeEndPeriod(int milliseconds);
    }
}
