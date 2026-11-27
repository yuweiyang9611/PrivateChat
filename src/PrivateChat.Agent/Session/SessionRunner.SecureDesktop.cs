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

    internal void AnnounceLock(long until)
    {
        if (until <= Environment.TickCount64) return;
        lock (_desktop)
        {
            _gate!.AnnounceLock(until);
            if (_peer) ReportDesktop(_gate);
        }
        _pump?.RequestReleaseAll();
        _watch?.RequestRecheck();
    }

    internal void RestrictGrant(SecureDesktopGrant limit)
    {
        bool release;
        lock (_desktop)
        {
            _grant = _grant.Restrict(limit);
            _resendConfig = true;
            var gate = _gate!;
            var generation = gate.Generation;
            gate.Restrict();
            release = generation != gate.Generation;
            if (_peer) ReportDesktop(gate);
        }
        if (release) _pump?.RequestReleaseAll();
        _watch?.RequestRecheck();
    }

    private void TrackDesktop(DesktopGate gate)
    {
        if (string.Equals(gate.Name, DesktopPolicy.WinlogonDesktop, StringComparison.OrdinalIgnoreCase)) _winlogonObservedAt = Environment.TickCount64;
        var state = (gate.Kind, See: gate.Access.See && !gate.FollowFailed, Operate: gate.Access.Operate && !gate.FollowFailed && gate.FenceOpen);
        if (state == _reportedDesktop) return;
        var now = Environment.TickCount64;
        if (_reportedDesktop is { Kind: RemoteDesktopKind.SecurePrompt, See: true }) _uacViewedMs += now - _enteredAt;
        if (_reportedDesktop is { Kind: RemoteDesktopKind.SecurePrompt, Operate: true }) _uacOperateMs += now - _enteredAt;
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
            return report with { Secure = new((int)(ms / 1000), (int)(operate / 1000), 0, 0, false, false) };
        }
    }

    private bool PublishVideo(Line? line, bool lineOnly, uint ts, Video.EncodedFrame frame, int epoch)
    {
        if (_gate is null)
        {
            line?.Publisher.SendVideo(ts, frame.Data);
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
            if (Send(RemoteFrames.VideoFrame(ts, frame.IsKey, frame.Data))) return true;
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
                    lock (_desktop)
                        if (!_peer || _cts.IsCancellationRequested || packet.Line != _line || _gate!.Epoch != packet.Epoch || !_gate.CanSee()) continue;
                    if (packet.Audio) packet.Line.Publisher.SendAudio(packet.Timestamp, packet.Data);
                    else packet.Line.Publisher.SendVideo(packet.Timestamp, packet.Data);
                }
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested) { }
        });
    }

    private (int Epoch, bool Secure) AudioDesktop(Platform.IDesktopProbe? probe)
    {
        if (_gate is null) return (0, false);
        DesktopSnapshot observed;
        try { observed = probe!.Snapshot(); }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or System.ComponentModel.Win32Exception) { return (-1, false); }
        var kind = DesktopPolicy.Classify(observed);
        lock (_desktop)
        {
            if (_gate.Kind != kind || !string.Equals(_gate.Name, observed.Name, StringComparison.OrdinalIgnoreCase)
                || (_gate.SawConsentProcess && !observed.ConsentRunning) || !_gate.CanSee()) return (-1, false);
            return (_gate.Epoch, kind == RemoteDesktopKind.SecurePrompt);
        }
    }

    private bool PublishAudio(Line? line, uint timestamp, ReadOnlySpan<byte> packet, int epoch)
    {
        if (_gate is null)
        {
            if (line is null) return Send(RemoteFrames.Audio(timestamp, RemoteAudioCodec.Opus, Audio.AudioFormat.Channels, packet));
            line.Publisher.SendAudio(timestamp, packet.ToArray());
            return true;
        }
        lock (_desktop)
        {
            if (!_peer || epoch != _gate.Epoch || !_gate.CanSee()) return false;
            return line is null ? Send(RemoteFrames.Audio(timestamp, RemoteAudioCodec.Opus, Audio.AudioFormat.Channels, packet))
                : _mediaQueue!.Writer.TryWrite(new(line, epoch, timestamp, packet.ToArray(), true));
        }
    }

    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
}
