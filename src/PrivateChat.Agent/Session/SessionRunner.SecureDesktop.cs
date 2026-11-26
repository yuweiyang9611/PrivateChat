using System.Runtime.InteropServices;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent.Session;

public sealed partial class SessionRunner
{
    private readonly Lock _publication = new();
    private SecureDesktopGrant _grant = SecureDesktopGrant.None;
    private (RemoteDesktopKind Kind, bool See, bool Operate)? _reportedDesktop;
    private long _uacViewedMs;
    private long _enteredAt;

    internal void RestrictGrant(SecureDesktopGrant limit)
    {
        lock (_publication)
        {
            lock (_desktop)
            {
                _grant = _grant.Restrict(limit);
                var gate = _gate!;
                var generation = gate.Generation;
                gate.Restrict();
                if (generation != gate.Generation) _pump?.RequestReleaseAll();
                if (_peer) ReportDesktop(gate);
            }
        }
        _watch?.RequestRecheck();
    }

    private void TrackDesktop(DesktopGate gate)
    {
        var state = (gate.Kind, See: gate.Access.See && !gate.FollowFailed, Operate: gate.Access.Operate && !gate.FollowFailed);
        if (state == _reportedDesktop) return;
        var now = Environment.TickCount64;
        if (_reportedDesktop is { Kind: RemoteDesktopKind.SecurePrompt, See: true }) _uacViewedMs += now - _enteredAt;
        _reportedDesktop = state;
        _enteredAt = now;
        if (_service?.ReportDesktop is { } report) _ = report(gate.Generation, state.Kind, state.See, state.Operate);
    }

    private AgentSessionTelemetry BuildTelemetry(SessionTelemetry telemetry, bool final)
    {
        var report = telemetry.Build(final);
        if (_service is null) return report;
        lock (_desktop)
        {
            var ms = _uacViewedMs + (_reportedDesktop is { Kind: RemoteDesktopKind.SecurePrompt, See: true } ? Environment.TickCount64 - _enteredAt : 0);
            return report with { Secure = new((int)(ms / 1000), 0, 0, 0, false, false) };
        }
    }

    private bool PublishVideo(Line? line, bool lineOnly, uint ts, Video.EncodedFrame frame, int epoch)
    {
        if (_gate is null) return Publish();
        lock (_publication)
        {
            lock (_desktop)
                if (!_peer || _gate.Epoch != epoch || !_gate.CanSee()) return false;
            return Publish();
        }

        bool Publish()
        {
            line?.Publisher.SendVideo(ts, frame.Data);
            if (VerboseLine && line is not null && frame.IsKey)
                AgentLog.Info($"快速线路：发了一个关键帧，{frame.Data.Length} 字节（时间戳 {ts}）");
            if (lineOnly) return true;
            var packet = RemoteFrames.VideoFrame(ts, frame.IsKey, frame.Data);
            if (_gate is null)
            {
                if (Send(packet)) return true;
            }
            else lock (_desktop)
            {
                if (!_peer || _gate.Epoch != epoch || !_gate.CanSee()) return false;
                if (Send(packet)) return true;
            }
            _keyRequested = true;
            _telemetry?.OnRelaySendDrop();
            return false;
        }
    }

    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
}
