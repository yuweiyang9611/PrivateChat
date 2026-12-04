using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using PrivateChat.Agent.Input;
using PrivateChat.Agent.Platform;
using PrivateChat.Agent.Video;
using PrivateChat.Contracts.Remote;
using HardwareInfo = PrivateChat.Agent.Telemetry.HardwareInfo;
using Line = PrivateChat.Agent.Session.SessionRealtimeCoordinator.Line;

namespace PrivateChat.Agent.Session;

/// <summary>
/// 服务模式（SYSTEM 工作进程里）才有的东西，普通模式是 null（和以前一样）。
/// Filter：管理员权限的窗口不收远程的按下、滚轮、文字、特殊键（和 InputController 里的是同一个）；OwnSession：工作进程所在的 Windows 会话；
/// Attacher：键鼠线程（<see cref="InputPump"/>）挂在哪个桌面上，在那个线程上建（真注入时是 DesktopFollower，键鼠只写日志、测试画面时是假的）；
/// Probe：desktop-watch 线程怎么看这台电脑现在的样子（真屏幕是 SystemDesktopProbe，测试画面一直是平常的桌面，测试钩子按文件来）；
/// Grant：这次远程在锁屏、UAC 上最多能到哪一步（服务定的，之后只会被服务调低）。
/// ConfirmSecureFrame / ConfirmDesktopFrame：安全界面、锁屏上的每一帧发之前问服务（按种类；后一个优先）；ReportDesktop：报给服务这次的桌面状态（事件日志、剪贴板核对）；
/// SendSas：请服务按 Ctrl+Alt+Del（带着按的时候是第几次桌面状态）；Presence：看电脑前的人有没有动真的键鼠（在那个线程上建）；
/// NotifyService：锁屏那边要告诉服务的通知（远程替人解了锁、之后有人用了）。
/// </summary>
public sealed record ServiceSession(InputTargetFilter Filter, uint OwnSession, Func<IDesktopAttacher> Attacher, IDesktopProbe Probe, SecureDesktopGrant Grant,
    Func<CancellationToken, bool>? ConfirmSecureFrame = null, Func<int, RemoteDesktopKind, bool, bool, Task>? ReportDesktop = null,
    Func<int, long, CancellationToken, Task<string?>>? SendSas = null, Func<RemoteDesktopKind, CancellationToken, FrameApproval>? ConfirmDesktopFrame = null,
    Func<IPresenceSource>? Presence = null, Action<string, System.Text.Json.Nodes.JsonObject>? NotifyService = null,
    Func<long, CancellationToken, LockPermit?>? AnnounceLockOperation = null)
{
    /// <summary>真服务的工作进程用去特权令牌；这里记完整令牌探测通过的显示器（开发模式为 null）。</summary>
    internal IReadOnlySet<string>? FullTokenValidatedOutputs { get; init; }
}

/// <summary>服务批一帧画面的回答：批不批、服务那时的锁屏代数、服务看的时刻（SleepClock）。</summary>
public readonly record struct FrameApproval(bool See, long LockGeneration, long ObservedAt);

/// <summary>服务给的锁屏操作许可：编号、到期时刻（Session.SleepClock，两边共用的含睡眠时钟，服务定的）。</summary>
public readonly record struct LockPermit(bool Ok, long Permit, long ExpiresAt);

public sealed partial class SessionRunner : IVideoDesktopHost
{
    /// <summary>
    /// 服务模式：现在在哪种界面上、这次远程能不能看 / 操作，只有这一份（<see cref="DesktopGate"/>）；普通模式 null（还是 <see cref="_desktop"/>）。
    /// 两种模式都用 _desktop 这把锁：服务模式下 gate 只在这把锁里改、读。
    /// </summary>
    private readonly DesktopGate? _gate;
    /// <summary>服务模式：每 50 ms 看一眼输入桌面、告诉 _gate 的线程（desktop-watch），Start 时建。</summary>
    private DesktopWatch? _watch;
    /// <summary>服务模式：桌面复制说被拒（安全桌面），系统却说是平常的桌面：先停下，等采集线程再采成功（采集线程写，desktop-watch 读）。</summary>
    private volatile bool _sourceDenied;
    /// <summary>服务模式："desktop-watch 太久没看了"最多这么久记一次日志；遥测里每次远程只记一笔（都只在 _desktop 锁里碰）。</summary>
    private const int GateStaleLogMs = 10_000;
    private long _gateStaleLogAt = -GateStaleLogMs;
    private int _gateStaleTimes;
    private bool _gateStaleReported;
    /// <summary>服务模式："对方电脑忙，刚才的操作没送到"最多这么久提醒一次（desktop-watch 太久没看时没发出去的键鼠）。</summary>
    private const int StaleNoticeMs = 10_000;
    private long _staleNoticeAt = -StaleNoticeMs;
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
            _videoPipeline.ResendConfig();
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
        lock (_mediaLock) _realtime.Current?.Publisher.ForgetSentPackets();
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
        // 中继码率控制降了几次、线路空着没降几次（码率控制自己记着，见 NetworkEstimator.IdleShare）
        var report = telemetry.Build(final) with { RelayRate = new(_net.Decreases, _net.IdleHolds) };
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

    bool IVideoDesktopHost.PublishVideo(Line? line, bool lineOnly, uint ts, EncodedFrame frame, int epoch)
    {
        if (_gate is null)
        {
            if (line is not null)
            {
                line.Publisher.SendVideo(ts, frame.Data);
                _telemetry?.VideoSent();
            }
            if (SessionRealtimeCoordinator.VerboseLine && line is not null && frame.IsKey) AgentLog.Info($"快速线路：发了一个关键帧，{frame.Data.Length} 字节（时间戳 {ts}）");
            return lineOnly || Relay();
        }
        lock (_desktop)
        {
            if (!_peer || _gate.Epoch != epoch || !_gate.CanSee()) return false;
            if (line is not null && !_mediaQueue!.Writer.TryWrite(new(line, epoch, ts, frame.Data, false)))
            {
                _videoPipeline.RequestKeyFrame();
                if (lineOnly) return false;
            }
            return lineOnly || Relay();
        }

        bool Relay()
        {
            if (SendMedia(RemoteFrames.VideoFrame(ts, frame.IsKey, frame.Data), epoch)) return true;
            _videoPipeline.RequestKeyFrame();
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
                            if (!_peer || _cts.IsCancellationRequested || packet.Line != _realtime.Current || _gate!.Epoch != packet.Epoch || !_gate.CanSee()) continue;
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

    /// <summary>
    /// 服务模式：ViewerHello（这个控制端跟不跟着走：之后才给它发 Desktop 帧）、DesktopSeen（它画出了这一段的新画面）。
    /// 画面确认（FrameAck）不算"画出来了"：它只管码率。
    /// </summary>
    private void OnViewerFrame(DesktopGate gate, ControlFrame frame)
    {
        GateControl result;
        lock (_desktop)
        {
            result = gate.OnControl(frame);
            if (_peer) ReportDesktop(gate);
        }
        // 能不能看变了（新的一段）：排着的输入都作废了，按着的也松开（锁外说）
        if (result == GateControl.Changed) _pump?.RequestReleaseAll();
        if (frame is ControlFrame.ViewerHello h)
            AgentLog.Info((h.Features & RemoteViewerFeatures.FollowsDesktop) == 0 ? "控制端说它不跟着对方电脑的界面走"
                : (h.Features & RemoteViewerFeatures.AcksDesktop) != 0 ? "控制端认得对方电脑的界面，画出新画面会说（DesktopSeen）"
                : "控制端认得对方电脑的界面（锁屏、UAC 时告诉它在哪种界面上、为什么停了；它不回 DesktopSeen，安全界面上不给它看）");
    }

    /// <summary>服务模式：有变化就报给控制端（拿着 _desktop 锁调；Send 只往发送队列里放）。</summary>
    private void ReportDesktop(DesktopGate gate)
    {
        if (!_peer)
        {
            TrackTelemetryDesktop(gate);
            return;
        }
        TrackDesktop(gate);
        gate.Report(
            f => Send(RemoteFrames.Desktop(f)),
            see => Send(RemoteFrames.Status(see ? RemoteStatusCode.Ok : RemoteStatusCode.SecureDesktop, see ? "" : DesktopGate.PausedText)));
    }

    /// <summary>
    /// 服务模式：起 desktop-watch 线程。生效了（新的一段）：拿着锁记剪贴板的账、报给控制端；锁外请键鼠线程全部松开。
    /// 控制台换了会话（切换用户、远程桌面接管）连着两次：告诉控制端原因，结束这次远程。
    /// </summary>
    private void StartDesktopWatch(ServiceSession service)
    {
        var gate = _gate!;
        var grant = service.Grant;
        AgentLog.Info($"锁屏、管理员确认（UAC）时：这次远程最多到 {grant.Effective}（服务器 {grant.ServerLevel?.ToString() ?? "没说"}，本机上限 {grant.LocalCeiling}，" +
            $"这个版本 {grant.Cap}{(grant.CapOperate ? "" : "，只能看")}）；输入桌面每 {DesktopWatch.IntervalMs} ms 看一次（{DesktopWatch.ThreadName}）");
        StartLockScreen(service);
        var watch = new DesktopWatch(service.Probe, _desktop, gate, service.OwnSession, () => _sourceDenied,
            (before, after, applied) =>
            {
                if (applied)
                {
                    _secureDesktop = after != RemoteDesktopKind.Normal;
                    // 只同步回到平常桌面之后新复制的内容
                    if (before != RemoteDesktopKind.Normal && after == RemoteDesktopKind.Normal) _clipboardSeq = _ui.ClipboardSequence;
                    if (before != after) _clipboardText = null;
                }
                ReportDesktop(gate);
            },
            // 排着的键鼠代数对不上了，都会丢掉；按着的松开（只在允许的桌面上发，不在就等回到那里）；交到一半的画面、声音交完
            () =>
            {
                _pump?.RequestReleaseAll();
                MediaBarrier();
            },
            detail =>
            {
                const string reason = "这台电脑换了用户或被远程桌面接管，远程结束了";
                AgentLog.Warn($"{detail}：切换了用户或被远程桌面接管，结束远程");
                _telemetry?.OnError($"{detail}，结束远程");
                _ = Task.Run(async () =>
                {
                    // 服务器只记"被控端结束"，原因要先告诉控制端（新旧网页都把 Unsupported 显示成一条提示）
                    if (Send(RemoteFrames.Status(RemoteStatusCode.Unsupported, reason))) await Task.Delay(300); // 让这条状态先发出去
                    Finish(reason);
                });
            });
        watch.Note += note => AgentLog.Info(note);
        if (_telemetry is { } telemetry)
        {
            watch.UnknownCause += telemetry.OnUnknownDesktop;
            watch.UnknownCauseEntered += telemetry.OnUnknownCause;
        }
        watch.BeforeObserve = ObserveLockScreen;
        watch.Error += ex =>
        {
            AgentLog.Error("desktop-watch 看输入桌面时出错（先当认不出来、暂停）", ex);
            _telemetry?.OnError($"desktop-watch 出错：{ex.Message}");
        };
        _watch = watch;
        watch.Start();
    }

    private void StartInputPump(ServiceSession service)
    {
        var pump = new InputPump(
            () =>
            {
                var attacher = service.Attacher();
                AgentLog.Info($"键鼠在单独的线程（{InputPump.ThreadName}）上注入，这个线程在桌面 {attacher.Current ?? "（读不到名字）"} 上");
                return attacher;
            },
            _desktop,
            // 拿着锁看：控制模式、现在能操作、代数和段号都没变、收到时围栏开着（安全界面上还要挂在同一个桌面上）
            (item, attached) => _peer && !_cts.IsCancellationRequested && !_quiesced && _gate!.CanApply(item, attached) && InputStillShown(item),
            ApplyInput,
            InputFailed,
            // 全部松开一直能在 Default 上发；允许操作的安全桌面（Target）上也能
            name => string.Equals(name, InputDesktop.Default, StringComparison.OrdinalIgnoreCase))
        {
            // 每个输入之前跟到现在允许操作的那个桌面上（UAC、Ctrl+Alt+Del、锁屏；平常的桌面就是 Default）；哪里都不让操作时回到原来的桌面
            Target = () => _gate!.Access.Operate && !_gate.FollowFailed ? _gate.Name : null,
            // 锁屏上的操作先问服务（它记下来才让做）；全部松开只在现在确实允许的界面上发
            BeforeApply = PrepareInput,
            ReleaseAllowed = ReleaseAllowedHere,
        };
        if (_telemetry is not null) pump.Dropped += _telemetry.OnInputDropped;
        pump.Overflowed += () =>
        {
            AgentLog.Warn("键鼠排队满了（这台电脑处理不过来），丢掉了一段文字");
            Send(RemoteFrames.Status(RemoteStatusCode.Unsupported, "对方电脑忙，刚才的字没打完，请再发一次"));
        };
        pump.Stuck += () =>
        {
            const string reason = "对方电脑上的键鼠处理卡住了";
            AgentLog.Warn($"键鼠排队一直满着（{InputPump.StuckMs / 1000} 秒），键鼠线程卡住了，结束远程");
            _telemetry?.OnError($"键鼠排队一直满着 {InputPump.StuckMs / 1000} 秒，结束远程");
            // 在收数据的线程上触发的：不在这里等
            _ = Task.Run(async () =>
            {
                if (Send(RemoteFrames.Status(RemoteStatusCode.Unsupported, reason))) await Task.Delay(300); // 让这条状态先发出去
                Finish(reason);
            });
        };
        pump.Error += ex =>
        {
            AgentLog.Error("键鼠线程处理一个输入时出错（跳过它接着处理）", ex);
            _telemetry?.OnError($"键鼠线程出错：{ex.Message}");
        };
        pump.Note += note => AgentLog.Info($"键鼠：{note}");
        _pump = pump;
        pump.Start();
    }

    /// <summary>
    /// 服务模式：键鼠没送进系统（在键鼠线程上、锁外调的）。多半是输入桌面刚换了（锁屏、UAC），请 desktop-watch 马上看一次，不等下一个 50 ms；
    /// 记日志（最多 10 秒一条）。没锁屏、平常的桌面上也送不进去才是要查的问题：遥测里记一笔（每次远程一笔）。
    /// Windows 11 锁屏的幕布在平常的桌面上（输入桌面还叫 Default，见 HardwareInfo.SessionLocked），锁着屏时不算。
    /// </summary>
    private void InputFailed()
    {
        _watch?.RequestRecheck();
        var count = Interlocked.Increment(ref _inputFailures);
        var now = _clock.ElapsedMilliseconds;
        var last = Interlocked.Read(ref _inputFailedLogAt);
        if (now - last < InputFailedLogMs || Interlocked.CompareExchange(ref _inputFailedLogAt, now, last) != last) return;
        var desktop = InputDesktop.Name();
        var locked = HardwareInfo.SessionLocked();
        AgentLog.Warn($"键鼠没送进系统（SendInput 没全收下，这次远程第 {count} 次），现在的输入桌面：{desktop ?? "打不开（安全桌面）"}{(locked ? "，锁着屏" : "")}");
        if (desktop == InputDesktop.Default && !locked && Interlocked.Exchange(ref _inputFailureReported, 1) == 0)
            _telemetry?.OnError("平常的桌面上键鼠没送进系统（SendInput 没全收下）");
    }

    /// <summary>
    /// 服务模式：desktop-watch 太久没看了（<see cref="DesktopGate.Stale"/>，拿着 _desktop 锁、在问 gate 的线程上触发；每一回只触发一次）。
    /// 这时画面、键鼠、剪贴板都先停（按认不出来算），等它再看一次就恢复。日志最多 10 秒一条；遥测里每次远程记一笔
    /// （平常不该有：哪台电脑上有，服务器上看得到）。
    /// </summary>
    private void OnGateStale(long ageMs)
    {
        _gateStaleTimes++;
        if (!_gateStaleReported)
        {
            _gateStaleReported = true;
            _telemetry?.OnError($"{DesktopWatch.ThreadName} 太久没看输入桌面（{ageMs} ms，超过 {DesktopGate.FreshMs} ms），画面、键鼠先停了一下");
        }
        var now = _clock.ElapsedMilliseconds;
        if (now - _gateStaleLogAt < GateStaleLogMs) return;
        _gateStaleLogAt = now;
        AgentLog.Warn($"{DesktopWatch.ThreadName} 已经 {ageMs} ms 没看输入桌面了（超过 {DesktopGate.FreshMs} ms，这次远程第 {_gateStaleTimes} 次）：" +
            "先当认不出来，画面、键鼠、剪贴板都停，等它再看一次");
    }

    /// <summary>
    /// 服务模式：一个键鼠只因为 desktop-watch 太久没看没发出去（<see cref="DesktopGate.StaleDropped"/>，在键鼠线程上、拿着 _desktop 锁调的；移动不算）。
    /// 松开没送到：那个键在对方电脑上还按着，马上请键鼠线程全部松开一次（只在允许的桌面上发），不等 desktop-watch 再看。
    /// 都告诉控制端一声（新旧网页都把 Unsupported 显示成一条提示），最多 10 秒一次：不然它点了没反应、字没打完，也不知道为什么。
    /// </summary>
    private void OnStaleDropped(bool release)
    {
        if (release) _pump?.RequestReleaseAll();
        var now = _clock.ElapsedMilliseconds;
        var last = Interlocked.Read(ref _staleNoticeAt);
        if (now - last < StaleNoticeMs || Interlocked.CompareExchange(ref _staleNoticeAt, now, last) != last) return;
        Send(RemoteFrames.Status(RemoteStatusCode.Unsupported, "对方电脑忙，刚才的操作没送到，请再试一次"));
    }

    /// <summary>
    /// 服务模式：desktop-watch 卡死了（<see cref="DesktopGate.WatchStuck"/>，采集线程发现的，只调一次）。画面、键鼠一直停着，
    /// 控制端那边也没有"已暂停"，不会自己好：告诉控制端原因，结束这次远程（和键鼠线程卡住一样；重新连接会起一个新的）。
    /// </summary>
    void IVideoDesktopHost.DesktopWatchStuck()
    {
        const string reason = "对方电脑卡住了，这次远程结束了，请重新连接";
        AgentLog.Warn($"{DesktopWatch.ThreadName} 一直没按时看输入桌面（{DesktopGate.StuckMs / 1000} 秒），卡死了，结束远程");
        _telemetry?.OnError($"{DesktopWatch.ThreadName} 一直没按时看输入桌面 {DesktopGate.StuckMs / 1000} 秒，结束远程");
        // 在采集线程上发现的：不在这里等
        _ = Task.Run(async () =>
        {
            if (Send(RemoteFrames.Status(RemoteStatusCode.Unsupported, reason))) await Task.Delay(300); // 让这条状态先发出去
            Finish(reason);
        });
    }

    /// <summary>
    /// 服务模式：管理员权限的窗口（任务管理器、提权的命令行、PromptOnSecureDesktop=0 时平常桌面上的 UAC 提示）挡掉了一个输入。
    /// 也可能是 consent.exe 在跑（UAC 提示出来了），这时落在哪个窗口上都挡，提醒换一句。
    /// 告诉控制端（新旧网页都把 Unsupported 显示成一条提示），最多 10 秒一次；同一个窗口 filter 只报一次。在键鼠线程（remote-input）上、拿着 _desktop 锁调的。
    /// </summary>
    private void OnElevatedBlocked(TargetInfo target)
    {
        var uac = target.IsConsent || target.ConsentRunning;
        AgentLog.Info(target.ConsentRunning && !target.IsConsent
            ? $"UAC 提示（consent.exe）在跑，远程的键鼠先都不收（落在 {target.Image ?? "认不出来的窗口"} 上）"
            : $"管理员权限的窗口不收远程的键鼠：{target.Image ?? "认不出来的窗口"}（{target.Integrity}{(target.IsConsent ? "，UAC 提示" : "")}）");
        var now = _clock.ElapsedMilliseconds;
        var last = Interlocked.Read(ref _elevatedNoticeAt);
        if (now - last < ElevatedNoticeMs || Interlocked.CompareExchange(ref _elevatedNoticeAt, now, last) != last) return;
        Send(RemoteFrames.Status(RemoteStatusCode.Unsupported, uac
            ? "电脑上弹出了管理员确认，处理完之前这次远程不能操作，请对方在电脑上点"
            : "这是管理员权限的窗口，这次远程不能操作它，请对方在电脑上点"));
    }

    bool IVideoDesktopHost.ServiceMode => _gate is not null;
    int IVideoDesktopHost.PeerGeneration => _desktop.PeerGeneration;
    bool IVideoDesktopHost.HasRecentViewerInput() => HasRecentViewerInput();
    bool IVideoDesktopHost.SourceDenied => _sourceDenied;
    bool IVideoDesktopHost.ServiceConfirms(RemoteDesktopKind kind) => ServiceConfirms(kind);

    SessionDisplayPowerHost? IVideoDesktopHost.StartDisplayPower(bool realScreen) =>
        _displayPower = SessionDisplayPowerHost.ForScreen(realScreen, _telemetry is { } t ? t.OnDisplayWakeAttempt : null);

    VideoDesktopSnapshot IVideoDesktopHost.ReadServiceDesktop(long now)
    {
        var gate = _gate!;
        lock (_desktop)
        {
            var see = gate.CanTryCapture();
            var allowed = gate.Access.See;
            var reporting = gate.ReportPending;
            var stuck = gate.WatchStuck();
            var desktop = new VideoDesktopEpoch(gate.Epoch, gate.Name, gate.Kind);
            _displayPower?.Update(_peer && HasRecentViewerInput(), !_quiesced && _watch!.NormalForDisplayPower(see), _sourceDenied, now);
            return new(desktop, see, allowed, reporting, stuck);
        }
    }

    bool IVideoDesktopHost.ConfirmAttachment(int epoch, bool attached, bool checkForeground, ref nint? foreground)
    {
        var gate = _gate!;
        bool release, epochChanged;
        lock (_desktop)
        {
            if (gate.Epoch != epoch) return false;
            var generation = gate.Generation;
            if (!attached) gate.ReportFollowFailure();
            else if (gate.FollowFailed) gate.FollowRecovered();
            else if (checkForeground)
            {
                var window = GetForegroundWindow();
                if (foreground.HasValue && window != foreground) gate.ReconfirmForeground();
                foreground = window;
            }
            release = gate.Generation != generation;
            ReportDesktop(gate);
            epochChanged = gate.Epoch != epoch;
        }
        if (release)
        {
            _pump?.RequestReleaseAll();
            MediaBarrier();
        }
        return !epochChanged;
    }

    bool IVideoDesktopHost.CanRetryDeniedCapture(IDesktopAttacher attacher)
    {
        lock (_desktop)
            return _sourceDenied && !_quiesced && !_gate!.LockHeld && _watch!.ProbeSaysNormal
                && string.Equals(attacher.Current, InputDesktop.Default, StringComparison.OrdinalIgnoreCase);
    }

    void IVideoDesktopHost.CaptureRecovered()
    {
        _sourceDenied = false;
        _watch!.RequestRecheck();
    }

    bool IVideoDesktopHost.UpdateTrayPower(int peer, TrayDesktopDecision decision, long now, ref bool active)
    {
        lock (_desktop)
        {
            if (!_peer || peer != _desktop.PeerGeneration) return false;
            active = HasRecentViewerInput();
            _displayPower?.Update(active, !decision.Locked, decision.Denied, now);
            return true;
        }
    }

    bool IVideoDesktopHost.ObserveTrayDesktop(int peer, TrayDesktopDecision decision)
    {
        var s = !decision.Allowed;
        lock (_desktop)
        {
            if (!_peer || peer != _desktop.PeerGeneration) return false;
            if (_desktop.Observe(s))
            {
                if (s) _input.ReleaseAll();
                // 只同步恢复普通桌面之后新复制的内容。
                else _clipboardSeq = _ui.ClipboardSequence;
                _clipboardText = null;
            }
            TrackTelemetryDesktop(_desktop.Generation, decision.Kind, decision.Reason);
            _secureDesktop = s;
            _desktop.Report(blocked => Send(RemoteFrames.Status(
                blocked ? RemoteStatusCode.SecureDesktop : RemoteStatusCode.Ok, blocked ? "对方电脑在锁屏或系统安全提示界面" : "")));
            return true;
        }
    }

    // 服务模式：这一帧采完了还能发吗（采之前是第 captureEpoch 段）。桌面复制说被拒了（安全桌面）、段变了、看不了了：不编不发，
    // 不会把刚换上来的安全界面发出去。被拒时请 desktop-watch 马上看一次（系统要是说还是平常的桌面，就当认不出来、先暂停）
    bool IVideoDesktopHost.FrameStillShown(VideoDesktopEpoch desktop, IDesktopProbe? videoProbe, nint? foreground, bool denied)
    {
        var gate = _gate!;
        var (captureEpoch, captureNameExpected, epochKind) = desktop;
        if (denied)
        {
            if (!_sourceDenied)
            {
                _sourceDenied = true;
                _watch!.RequestRecheck();
            }
            return false;
        }
        _sourceDenied = false;
        if (videoProbe is not null)
        {
            // Winlogon 既可能是确认窗口，也可能已经是锁屏。采集线程只核对，不放宽 desktop-watch 的决定。
            var observed = videoProbe.Snapshot();
            lock (_desktop)
                // UAC：这个线程挂在 Winlogon 上，前台（键鼠落到的）也要是 consent.exe 的；对不上就盖住、重新确认
                if (gate.SawConsentProcess && !observed.ConsentRunning || gate.TopWindow != 0 && observed.TopWindow != gate.TopWindow
                    || epochKind == RemoteDesktopKind.SecurePrompt && gate.RequiresConsentForeground && !videoProbe.InputTarget(observed).Consent)
                {
                    _watch!.RequestRecheck();
                    return false;
                }
            if (DesktopPolicy.Classify(observed) != epochKind || !string.Equals(observed.Name, captureNameExpected, StringComparison.OrdinalIgnoreCase))
            {
                _watch!.RequestRecheck();
                return false;
            }
        }
        if (foreground.HasValue && epochKind == RemoteDesktopKind.SecurePrompt && GetForegroundWindow() != foreground)
        {
            var revoked = false;
            lock (_desktop)
            {
                if (gate.Epoch == captureEpoch)
                {
                    gate.ReconfirmForeground();
                    revoked = true;
                    ReportDesktop(gate);
                }
            }
            _pump?.RequestReleaseAll();
            if (revoked) MediaBarrier();
            _watch!.RequestRecheck();
            return false;
        }
        lock (_desktop) return _peer && gate.CanSee() && gate.Epoch == captureEpoch;
    }

    bool IVideoDesktopHost.NeedsFreshFrame(int epoch)
    {
        lock (_desktop) return _gate!.Epoch == epoch && _gate.ViewerAcks && !_gate.FreshTimestamp.HasValue;
    }

    bool IVideoDesktopHost.MarkFreshFrame(int epoch, uint timestamp)
    {
        lock (_desktop)
        {
            if (_gate!.Epoch != epoch || !_gate.ViewerAcks || _gate.FreshTimestamp.HasValue) return false;
            _gate.MarkFresh(timestamp);
            ReportDesktop(_gate);
            return true;
        }
    }

    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
}
