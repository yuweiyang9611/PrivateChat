using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent.Session;

public sealed partial class SessionRunner
{
    private readonly record struct LinePacket(Line Line, int Epoch, uint Timestamp, byte[] Data, bool Audio);
    private Channel<LinePacket>? _mediaQueue;
    private Task? _mediaTask;
    private SecureDesktopGrant _grant = SecureDesktopGrant.None;
    private (RemoteDesktopKind Kind, bool See, bool Operate)? _reportedDesktop;
    private long _uacViewedMs;
    private long _uacOperateMs;
    private long _enteredAt;
    private int _auditSequence;
    private long _lockMs;
    /// <summary>服务说的"按锁屏算"到了第几代（只认更新的）。</summary>
    private long _lockGeneration = -1;
    /// <summary>服务说先停一下安全界面（和服务器的连接断了、重连后的补发还没到）：平常桌面以外一律什么都不给。</summary>
    private bool _secureSuspended;
    /// <summary>服务送来的权限状态编号（只认更新的）。</summary>
    private long _authoritySeq = -1;
    /// <summary>租约到什么时候（Environment.TickCount64）：服务每秒续一次，过了就当作暂停。</summary>
    /// <summary>租约到什么时候：服务定的绝对时刻（SleepClock，两边共用）；一开始（还没收到）不限。</summary>
    private long _leaseExpires = long.MaxValue;
    /// <summary>服务说现在的上限是第几版；这边用上了的是第几版。用上的比服务说的旧：安全界面、锁屏先都不给，等新的上限到。</summary>
    private long _requiredRevision;
    private long _appliedRevision;
    /// <summary>中继发送队列里哪些是剪贴板（放行时的代数）：出队时再对一次。</summary>
    private readonly ConditionalWeakTable<byte[], StrongBox<int>> _clipboardFrames = new();
    /// <summary>平常桌面的画面、声音问服务的结果记这么久（安全界面、锁屏的每一帧都问）。</summary>
    private const int NormalApprovalMs = 100;
    /// <summary>平常桌面上服务最近一次批的：服务看的时刻（SleepClock）、那时的锁屏代数。</summary>
    private (long ObservedAt, long LockGeneration) _normalApproval = (LongAgo, -1);
    /// <summary>
    /// 最后交给传输的那一下（中继的 SendAsync、快速线路的 SendVideo / SendAudio）和收紧排成一队：交之前拿着它再对一次段号、能不能看；
    /// 收紧的一方改完 gate、放开 _desktop 之后也拿一下它（<see cref="MediaBarrier"/>）。这之后不会再有旧的一段的画面、声音交出去。
    /// 次序：先 _mediaLock 再 _desktop；拿着 _desktop 时不拿它。
    /// </summary>
    private readonly Lock _mediaLock = new();
    /// <summary>中继发送队列里哪些是画面、声音（属于哪一段）：出队时再对一次，过时的扔掉。</summary>
    private readonly ConditionalWeakTable<byte[], StrongBox<int>> _mediaEpochs = new();

    /// <summary>
    /// 这种界面上这次远程能不能看 / 操作（gate 用）：按服务给的上限（_grant）；服务说先停一下时平常桌面以外一律不给
    /// （原因说成"暂时看不到，正在重试"）。拿着 _desktop 锁调。
    /// </summary>
    private (DesktopAccess Access, RemoteDesktopReason Reason) DecideDesktop(RemoteDesktopKind kind, AgentSessionRequest request)
    {
        if (Suspended() && kind != RemoteDesktopKind.Normal) return (DesktopAccess.None, RemoteDesktopReason.CannotFollow);
        return (DesktopPolicy.Decide(kind, request.Mode, request.Consent, _grant), DesktopPolicy.Reason(kind, request.Mode, request.Consent, _grant));
    }

    /// <summary>
    /// 能在 UAC 上操作的远程（这次远程的上限够、点同意的勾了）：管理员权限的窗口也收它的键鼠，第 1 小步的过滤关掉（它本来就能替人点"是"）；
    /// 够不着的照旧挡。调低上限、先停一下时跟着变回去。拿着 _desktop 锁调（构造时不用）。
    /// </summary>
    private void UpdateElevatedFilter()
    {
        if (_service is not { } service) return;
        var operate = !Suspended() && DesktopPolicy.Decide(RemoteDesktopKind.SecurePrompt, Request.Mode, Request.Consent, _grant).Operate;
        if (service.Filter.UacAllowed == operate) return;
        service.Filter.UacAllowed = operate;
        AgentLog.Info(operate ? "这次远程能处理管理员确认：管理员权限的窗口也收它的键鼠" : "这次远程不能处理管理员确认：管理员权限的窗口不收它的键鼠");
    }

    /// <summary>服务说的"按锁屏算"（第几代、按不按）：只认比手里新的。</summary>
    internal void HoldLock(long generation, bool held)
    {
        bool release;
        lock (_desktop)
        {
            if (generation <= _lockGeneration) return;
            _lockGeneration = generation;
            var gate = _gate!;
            var before = gate.Generation;
            gate.HoldLock(held);
            release = before != gate.Generation;
            ReportDesktop(gate);
        }
        AgentLog.Info(held ? $"服务说这个会话锁上了（第 {generation} 代）：平常桌面、UAC 都先按锁屏算" : $"服务确认这个会话解锁了（第 {generation} 代）");
        Narrowed(release);
    }

    /// <summary>拿着 _desktop 锁：现在算不算暂停（服务说了暂停，或者租约过期了：服务那边卡住、管道堵住）。</summary>
    private bool Suspended() => _secureSuspended || SleepClock.Now > _leaseExpires || _appliedRevision < _requiredRevision;

    /// <summary>键鼠线程上、拿着 _desktop 锁：每一下之前按现在的权限（含租约）重新定管理员权限的窗口收不收。</summary>
    private void RefreshElevatedFilter() => UpdateElevatedFilter();

    /// <summary>
    /// 服务送来的权限状态（seq 只认更新的；同一个 seq 只续租约）：暂停 / 接着来、现在的上限是第几版、租约到哪个时刻（服务定的绝对时刻，
    /// 晚到的旧租约也不会把已经过期的再打开：它带的时刻早就过了）。
    /// </summary>
    internal void ApplyAuthority(long seq, bool suspended, long revision = 0, long expiresAt = long.MaxValue)
    {
        bool release = false, changed = false;
        lock (_desktop)
        {
            if (seq < _authoritySeq) return;
            _leaseExpires = expiresAt;
            if (seq > _authoritySeq)
            {
                _authoritySeq = seq;
                // 上限调低了、新的上限还在路上（revision 比用上的新）：先当暂停，等 restrict 到了再说
                if (revision > _requiredRevision) (_requiredRevision, changed) = (revision, true);
                if (_secureSuspended != suspended) (_secureSuspended, changed) = (suspended, true);
            }
            if (changed)
            {
                UpdateElevatedFilter();
                var gate = _gate!;
                var before = gate.Generation;
                gate.Restrict();
                release = before != gate.Generation;
                ReportDesktop(gate);
            }
        }
        if (!changed) return;
        AgentLog.Info(suspended ? "和服务器的连接断了：安全界面、锁屏先都不给，等重连后补发的请求用上" : "权限状态更新了（暂停已解除，或者上限在调低）");
        Narrowed(release);
    }

    /// <summary>开始时手里的上限是第几版（start 里带的、或者之前先到的 restrict 的）。</summary>
    internal void StartRevision(long revision)
    {
        lock (_desktop) (_appliedRevision, _requiredRevision) = (Math.Max(_appliedRevision, revision), Math.Max(_requiredRevision, revision));
    }

    /// <summary>服务调低的上限（revision：第几版）。</summary>
    internal void RestrictGrant(SecureDesktopGrant limit, long revision = 0)
    {
        bool release;
        lock (_desktop)
        {
            _grant = _grant.Restrict(limit);
            if (revision > _appliedRevision) _appliedRevision = revision;
            if (revision > _requiredRevision) _requiredRevision = revision;
            UpdateElevatedFilter();
            _resendConfig = true;
            var gate = _gate!;
            var generation = gate.Generation;
            gate.Restrict();
            release = generation != gate.Generation;
            ReportDesktop(gate);
        }
        Narrowed(release);
    }

    /// <summary>gate 刚收紧过（在 _desktop 锁外调）：排着的键鼠作废、按着的松开；交到一半的画面、声音交完；请 desktop-watch 再看一次。</summary>
    private void Narrowed(bool release)
    {
        if (release) _pump?.RequestReleaseAll();
        MediaBarrier();
        _watch?.RequestRecheck();
    }

    /// <summary>等正在交给传输的那一份交完（之后再交的都会对上新的段号）。在 _desktop 锁外调。</summary>
    private void MediaBarrier()
    {
        if (_gate is null) return;
        // 快速线路上留着准备补发的包也作废（对面要重发收紧之前的包时不再发出去；画面会要关键帧）
        lock (_mediaLock) _line?.Publisher.ForgetSentPackets();
    }

    /// <summary>中继：剪贴板放进发送队列时记下放行时的代数（出队时 gate 不再放行这个代数就扔掉）。拿着 _desktop 锁调。</summary>
    private bool SendClipboard(byte[] frame, int generation)
    {
        _clipboardFrames.AddOrUpdate(frame, new StrongBox<int>(generation));
        return Send(frame);
    }

    /// <summary>中继：画面、声音放进发送队列时记下是哪一段的。</summary>
    private bool SendMedia(byte[] frame, int epoch)
    {
        _mediaEpochs.AddOrUpdate(frame, new StrongBox<int>(epoch));
        return Send(frame);
    }

    /// <summary>
    /// 服务模式的中继发送：画面、声音出队时拿着 _mediaLock 再对一次段号、能不能看，过时的扔掉（返回 null）；别的帧照常发。
    /// SendAsync 在锁里起头（交给 WebSocket），在锁外等它发完。
    /// </summary>
    private ValueTask? HandOff(ClientWebSocket socket, byte[] frame, CancellationToken ct)
    {
        if (_clipboardFrames.TryGetValue(frame, out var generation))
        {
            // 和画面一样：对代数和交给 WebSocket 在 _mediaLock 里一起做，收紧（MediaBarrier）之后不会再交出旧代数的剪贴板
            lock (_mediaLock)
            {
                lock (_desktop)
                    if (!_peer || !_gate!.CanUseClipboard(generation.Value)) return null;
                return socket.SendAsync(frame.AsMemory(), WebSocketMessageType.Binary, true, ct);
            }
        }
        if (!_mediaEpochs.TryGetValue(frame, out var epoch)) return socket.SendAsync(frame.AsMemory(), WebSocketMessageType.Binary, true, ct);
        lock (_mediaLock)
        {
            lock (_desktop)
                if (!_peer || _gate!.Epoch != epoch.Value || !_gate.CanSee()) return null;
            return socket.SendAsync(frame.AsMemory(), WebSocketMessageType.Binary, true, ct);
        }
    }

    private void TrackTelemetryDesktop(DesktopGate gate)
    {
        if (!gate.Known) return;
        var reason = !gate.Access.See && gate.Reason == RemoteDesktopReason.None ? RemoteDesktopReason.Unknown : gate.Reason;
        TrackTelemetryDesktop(gate.Epoch, gate.Kind, reason);
    }

    // 调用方持有 _desktop。轮询不变时只比较类别，不进入遥测锁。
    private void TrackTelemetryDesktop(int epoch, RemoteDesktopKind kind, RemoteDesktopReason reason)
    {
        if (_telemetry is null || _telemetryDesktop == (epoch, kind, reason)) return;
        var transition = _telemetryDesktop is { } old && (old.Epoch != epoch || old.Kind != kind);
        _telemetryDesktop = (epoch, kind, reason);
        _telemetry.DesktopSegment(kind, reason, transition);
    }

    private void TrackDesktop(DesktopGate gate)
    {
        TrackTelemetryDesktop(gate);
        if (string.Equals(gate.Name, DesktopPolicy.WinlogonDesktop, StringComparison.OrdinalIgnoreCase)) _winlogonObservedAt = Environment.TickCount64;
        var state = (gate.Kind, See: gate.Access.See && !gate.FollowFailed, Operate: gate.Access.Operate && !gate.FollowFailed && gate.FenceOpen);
        if (state == _reportedDesktop) return;
        var now = Environment.TickCount64;
        if (_reportedDesktop is { Kind: RemoteDesktopKind.SecurePrompt, See: true }) _uacViewedMs += now - _enteredAt;
        if (_reportedDesktop is { Kind: RemoteDesktopKind.SecurePrompt, Operate: true }) _uacOperateMs += now - _enteredAt;
        if (_reportedDesktop is { Kind: RemoteDesktopKind.LockScreen, See: true }) _lockMs += now - _enteredAt;
        _reportedDesktop = state;
        _enteredAt = now;
        if (_service?.ReportDesktop is { } report) _ = report(_auditSequence++, state.Kind, state.See, state.Operate);
    }

    private AgentSessionTelemetry BuildTelemetry(SessionTelemetry telemetry, bool final)
    {
        var report = telemetry.Build(final);
        if (_service is null) return report;
        lock (_desktop)
        {
            var ms = _uacViewedMs + (_reportedDesktop is { Kind: RemoteDesktopKind.SecurePrompt, See: true } ? Environment.TickCount64 - _enteredAt : 0);
            var operate = _uacOperateMs + (_reportedDesktop is { Kind: RemoteDesktopKind.SecurePrompt, Operate: true } ? Environment.TickCount64 - _enteredAt : 0);
            var locked = _lockMs + (_reportedDesktop is { Kind: RemoteDesktopKind.LockScreen, See: true } ? Environment.TickCount64 - _enteredAt : 0);
            // 重新锁屏是服务在这次远程结束之后做的，这里还不知道：记在事件日志和给电脑前的人的提示里
            return report with { Secure = new((int)(ms / 1000), (int)(operate / 1000), (int)(locked / 1000), _sasPresses, _secureOutcome.UnlockedByRemote, _secureOutcome.Relocked) };
        }
    }

    private bool PublishVideo(Line? line, bool lineOnly, uint ts, Video.EncodedFrame frame, int epoch)
    {
        if (_gate is null)
        {
            if (line is not null)
            {
                line.Publisher.SendVideo(ts, frame.Data);
                _telemetry?.VideoSent();
            }
            if (VerboseLine && line is not null && frame.IsKey) AgentLog.Info($"快速线路：发了一个关键帧，{frame.Data.Length} 字节（时间戳 {ts}）");
            return lineOnly || Relay();
        }
        lock (_desktop)
        {
            if (!_peer || _gate.Epoch != epoch || !_gate.CanSee()) return false;
            if (line is not null && !_mediaQueue!.Writer.TryWrite(new(line, epoch, ts, frame.Data, false)))
            {
                _keyRequested = true;
                if (lineOnly) return false;
            }
            return lineOnly || Relay();
        }

        bool Relay()
        {
            if (SendMedia(RemoteFrames.VideoFrame(ts, frame.IsKey, frame.Data), epoch)) return true;
            _keyRequested = true;
            _telemetry?.OnRelaySendDrop();
            return false;
        }
    }

    private void StartMediaSender()
    {
        _mediaQueue = Channel.CreateBounded<LinePacket>(new BoundedChannelOptions(8) { SingleReader = true });
        _mediaTask = Task.Run(async () =>
        {
            try
            {
                await foreach (var packet in _mediaQueue.Reader.ReadAllAsync(_cts.Token))
                {
                    // 对段号和交给快速线路排成一队（见 _mediaLock）：收紧之后不会再有旧的一段交出去
                    lock (_mediaLock)
                    {
                        lock (_desktop)
                            if (!_peer || _cts.IsCancellationRequested || packet.Line != _line || _gate!.Epoch != packet.Epoch || !_gate.CanSee()) continue;
                        if (packet.Audio)
                        {
                            packet.Line.Publisher.SendAudio(packet.Timestamp, packet.Data);
                            NoteAudioSent();
                        }
                        else
                        {
                            packet.Line.Publisher.SendVideo(packet.Timestamp, packet.Data);
                            _telemetry?.VideoSent();
                        }
                    }
                }
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested) { }
        });
    }

    /// <summary>
    /// 安全界面、锁屏上的这一帧画面（这一包声音）发之前问服务：它按自己手里的上限（和锁屏通知）再批一次。问不到、超时都不发。
    /// </summary>
    private bool ServiceConfirms(RemoteDesktopKind kind)
    {
        if (_service!.ConfirmDesktopFrame is { } confirm)
        {
            // 平常的桌面：服务看的时刻（不是这边收到回答的时刻）100 ms 以内、锁屏代数还是那时的，就不再问
            if (kind == RemoteDesktopKind.Normal)
                lock (_desktop)
                    if (SleepClock.Now - _normalApproval.ObservedAt < NormalApprovalMs && _normalApproval.LockGeneration == _lockGeneration) return true;
            var answer = confirm(kind, _cts.Token);
            if (kind == RemoteDesktopKind.Normal)
                lock (_desktop) _normalApproval = answer.See ? (answer.ObservedAt, answer.LockGeneration) : (LongAgo, -1);
            return answer.See;
        }
        return kind == RemoteDesktopKind.Normal || (kind == RemoteDesktopKind.SecurePrompt && _service.ConfirmSecureFrame?.Invoke(_cts.Token) == true);
    }

    /// <summary>声音这一包属于哪一段；Secure：是安全界面、锁屏上的（要问服务），平常桌面上是 null。</summary>
    private (int Epoch, RemoteDesktopKind? Secure) AudioDesktop(Platform.IDesktopProbe? probe)
    {
        if (_gate is null) return (0, null);
        DesktopSnapshot observed;
        try { observed = probe!.Snapshot(); }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or System.ComponentModel.Win32Exception) { return (-1, null); }
        var kind = DesktopPolicy.Classify(observed);
        lock (_desktop)
        {
            if (_gate.Kind != kind || !string.Equals(_gate.Name, observed.Name, StringComparison.OrdinalIgnoreCase)
                || (_gate.SawConsentProcess && !observed.ConsentRunning) || (_gate.TopWindow != 0 && observed.TopWindow != _gate.TopWindow)
                || !_gate.CanSee()) return (-1, null);
            return (_gate.Epoch, kind == RemoteDesktopKind.Normal ? null : kind);
        }
    }

    private bool PublishAudio(Line? line, uint timestamp, ReadOnlySpan<byte> packet, int epoch)
    {
        if (_gate is null)
        {
            if (line is null) return Send(RemoteFrames.Audio(timestamp, RemoteAudioCodec.Opus, Audio.AudioFormat.Channels, packet));
            line.Publisher.SendAudio(timestamp, packet.ToArray());
            NoteAudioSent();
            return true;
        }
        lock (_desktop)
        {
            if (!_peer || epoch != _gate.Epoch || !_gate.CanSee()) return false;
            return line is null ? SendMedia(RemoteFrames.Audio(timestamp, RemoteAudioCodec.Opus, Audio.AudioFormat.Channels, packet), epoch)
                : _mediaQueue!.Writer.TryWrite(new(line, epoch, timestamp, packet.ToArray(), true));
        }
    }

    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
}
