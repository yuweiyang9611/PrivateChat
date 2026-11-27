using PrivateChat.Agent.Service;
using PrivateChat.Agent.Session;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent;

public sealed partial class AgentService
{
#if DEBUG
    internal bool ConnectedForSwitchTest => _hub is not null;
#endif
    private void TrackRequest(AgentSessionRequest request, long generation)
    {
        lock (_requests)
        {
            if (_updating) return;
            var task = OnRequestedAsync(request, generation);
            _requests.Add(task);
            _ = task.ContinueWith(done => { lock (_requests) _requests.Remove(done); }, TaskScheduler.Default);
        }
    }

    internal bool InSession => Volatile.Read(ref _runner) is not null;
    internal Guid? CurrentSessionId => Volatile.Read(ref _runner)?.Id;
    internal IDisposable SuspendRemoteInput() => _input.SuspendForLocalQuestion();
    internal string? OwnerSid => _config.OwnerSid;
    internal string SwitchDeviceName => _options.DeviceName;
    internal bool RetiredForHandover { get; private set; }

    internal async Task<(HandoverPayload? Payload, string? Refusal)> RetireForHandoverAsync(HandoverPreview? shown, CancellationToken ct)
    {
        if (!await _updateGate.WaitAsync(0, ct)) return (null, SwitchDecision.Refusal(false, false));
        ISessionHost? runner = null;
        ServerInfo? server = null;
        HandoverPayload payload;
        Task cancel = Task.CompletedTask;
        try
        {
            var result = await _registrationPoll.RetireAsync(_config, shown, _options.DeviceName, () => _updating, () =>
            {
                AgentLog.Info("开始断开原来的远程连接");
                if (_runner is { } active) SavePendingEnd(active.Id);
                RetiredForHandover = true;
                _updating = true;
                cancel = _consent?.CancelAsync() ?? Task.CompletedTask;
                server = _server;
                runner = _runner;
                _runner = null;
                if (runner is not null) MarkEnded(runner.Id);
            }, _gate, ct);
            if (result.Payload is null) return result;
            payload = result.Payload;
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
                await EndRetiredSessionAsync(server, runner.Id).WaitAsync(ct);
            }
        }
        await Task.WhenAll(settling, _teardown.Drained).WaitAsync(ct);
        await _submitted.SettleAsync(ct);
        return (payload with { RetiringSession = runner?.Id ?? payload.RetiringSession, PendingEnds = _config.PendingEnds?.ToArray() }, null);
    }
}
