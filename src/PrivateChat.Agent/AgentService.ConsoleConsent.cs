using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent;

public sealed partial class AgentService
{
    private async Task SettleActiveConsentAsync(AgentSessionRequest request, CancellationTokenSource consent, bool? answer, uint? console)
    {
        ServerInfo? server;
        await _gate.WaitAsync();
        try
        {
            if (_activeConsent == request.SessionId) _activeConsent = null;
            if (_ended.Contains(request.SessionId) || _updating) return;
            if (ReferenceEquals(_consent, consent) && answer == true && !consent.IsCancellationRequested
                && console == Platform.ConsoleSession.ActiveId())
            {
                StartRunner(request, console);
                return;
            }
            MarkEnded(request.SessionId);
            server = _server;
        }
        finally { _gate.Release(); }
        if (server is not null) await EndRetiredSessionAsync(server, request.SessionId);
    }

    private async Task EndRetiredSessionAsync(ServerInfo server, Guid session)
    {
        try
        {
            using var api = new ServerApi(server);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await api.EndAsync(session, deadline.Token);
            await _gate.WaitAsync();
            try
            {
                MarkEnded(session);
                if (_config.RetiredSession == session)
                {
                    _config.RetiredSession = null;
                    _config.Save(_options.DataDir);
                }
            }
            finally { _gate.Release(); }
        }
        catch (Exception ex) { AgentLog.Warn($"通知服务器结束会话失败（{ex.GetType().Name}）"); }
    }
}
