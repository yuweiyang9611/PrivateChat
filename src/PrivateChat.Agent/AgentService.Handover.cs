using PrivateChat.Agent.Service;
using PrivateChat.Agent.Session;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent;

public sealed partial class AgentService
{
#if DEBUG
    internal bool ConnectedForSwitchTest => _hub is not null;
#endif
    private void TrackRequest(AgentSessionRequest request)
    {
        lock (_requests)
        {
            if (_updating) return;
            var task = OnRequestedAsync(request);
            _requests.Add(task);
            _ = task.ContinueWith(done => { lock (_requests) _requests.Remove(done); }, TaskScheduler.Default);
        }
    }

    internal string? OwnerSid => _config.OwnerSid;
    internal string SwitchDeviceName => _options.DeviceName;
    internal bool RetiredForHandover { get; private set; }

    internal async Task<(HandoverPayload? Payload, string? Refusal)> RetireForHandoverAsync(HandoverPreview? shown, CancellationToken ct)
    {
        if (!await _updateGate.WaitAsync(0, ct)) return (null, SwitchDecision.Refusal(false, false));
        ISessionHost? runner;
        ServerInfo? server;
        HandoverPayload payload;
        Task cancel;
        try
        {
            using var registration = await _registrationPoll.EnterAsync(ct);
            await _gate.WaitAsync(ct);
            try
            {
                if (SwitchDecision.Refusal(true, _updating) is { } reason) return (null, reason);
                payload = SwitchDecision.Snapshot(_config);
                if (shown != HandoverPreview.From(payload with { DeviceName = _options.DeviceName }))
                    return (null, "配对刚刚变了，请重新开始安装。");
                AgentLog.Info("开始断开原来的远程连接");
                RetiredForHandover = true;
                _updating = true;
                cancel = _consent?.CancelAsync() ?? Task.CompletedTask;
                server = _server;
                runner = _runner;
                _runner = null;
                if (runner is not null) MarkEnded(runner.Id);
            }
            finally { _gate.Release(); }
        }
        finally { _updateGate.Release(); }
        Task[] requests;
        lock (_requests) requests = _requests.ToArray();
        var settling = Task.WhenAll(requests.Append(cancel));
        if (runner is not null)
        {
            _ui.ShowBanner(null);
            await runner.DisposeAsync().AsTask().WaitAsync(ct);
            _telemetry?.SessionEnded();
            if (server is not null)
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(TimeSpan.FromSeconds(10));
                using var api = new ServerApi(server);
                try { await api.EndAsync(runner.Id, deadline.Token); }
                catch (Exception ex) { AgentLog.Warn($"通知服务器结束会话失败（{(ex is ServerException http ? ((int)http.Status).ToString() : ex.GetType().Name)}）"); }
            }
        }
        await settling.WaitAsync(ct);
        return (payload with { RetiringSession = runner?.Id }, null);
    }
}
