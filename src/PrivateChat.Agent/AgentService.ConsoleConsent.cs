using PrivateChat.Agent.Session;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent;

public sealed partial class AgentService
{
    // 正在问电脑前的账户时（_activeConsent）收到的补发：只收紧档位和勾选；记下最新的是哪一代连接上收到的。拿着 _gate 读写。
    private AgentSessionRequest? _activeReplay;
    private long _activeGeneration = -1;

    private void BeginActiveConsent(long generation)
    {
        _activeReplay = null;
        _activeGeneration = generation;
    }

    private void TightenActiveConsent(AgentSessionRequest request, long generation)
    {
        if (!request.Active) return;
        _activeReplay = _activeReplay is { } old ? request with
        {
            AllowUac = old.AllowUac && request.AllowUac,
            SecureDesktopLevel = SecureDesktopGrant.LowerServerLevel(old.SecureDesktopLevel, request.SecureDesktopLevel),
        } : request;
        _activeGeneration = generation;
    }

    private async Task SettleActiveConsentAsync(AgentSessionRequest request, CancellationTokenSource consent, Ui.ConsentAnswer? answer, uint? console, Service.ConsoleLogin? login)
    {
        ServerInfo? server;
        await _gate.WaitAsync();
        try
        {
            var replay = _activeConsent == request.SessionId ? _activeReplay : null;
            if (_activeConsent == request.SessionId)
            {
                _activeConsent = null;
                _activeReplay = null;
            }
            if (_ended.Contains(request.SessionId) || _updating) return;
            if (ReferenceEquals(_consent, consent) && answer?.Accept == true && !consent.IsCancellationRequested
                && SameConsole(console, login) && _runner is null && _teardown.Drained.IsCompletedSuccessfully)
            {
                if (replay is not null)
                    request = request with
                    {
                        AllowUac = request.AllowUac && replay.AllowUac,
                        SecureDesktopLevel = SecureDesktopGrant.LowerServerLevel(request.SecureDesktopLevel, replay.SecureDesktopLevel),
                    };
                _startGeneration = _activeGeneration;
                StartRunner(request, console, login);
                return;
            }
            SavePendingEnd(request.SessionId);
            MarkEnded(request.SessionId);
            server = _server;
        }
        finally { _gate.Release(); }
        if (server is not null) await EndRetiredSessionAsync(server, request.SessionId);
    }

    internal async Task<Service.ConsoleLogin?> AskNewLoginAsync(AgentSessionRequest request, Service.ConsoleLogin login)
    {
        var session = SessionConsole;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        bool? answer = null;
        try
        {
            if (session.HasValue && _ui is Service.HelperBridgeUi bridge)
            {
                while (!login.Authorizes(login) && session == Platform.ConsoleSession.ActiveId())
                {
                    await Task.Delay(100, deadline.Token);
                    login = _hooks.ConsoleIdentity!(session.Value) ?? login;
                }
                if (login.Authorizes(login) && SameConsole(session, login))
                    answer = (await bridge.AskConsentAsync(request with { ExpiresInSeconds = 30 }, false, session.Value, deadline.Token))?.Accept;
            }
        }
        catch (Exception ex) { AgentLog.Warn($"没有收到本机同意（{ex.GetType().Name}）"); }
        ServerInfo? server;
        await _gate.WaitAsync();
        try
        {
            if (_runner?.Id != request.SessionId) return null;
            if (!deadline.IsCancellationRequested && answer == true && SameConsole(session, login)) return login;
            SavePendingEnd(request.SessionId);
            MarkEnded(request.SessionId);
            server = _server;
            _ = DetachRunner();
        }
        finally { _gate.Release(); }
        // 先回复工作进程，不能在它正在等待回复的管道上等它退出。
        if (server is not null) _ = EndRetiredSessionAsync(server, request.SessionId);
        return null;
    }

    private bool SameConsole(uint? session, Service.ConsoleLogin? login) => session is null ||
        session == Platform.ConsoleSession.ActiveId() && _hooks.ConsoleIdentity?.Invoke(session.Value) == login;

    private void SavePendingEnd(Guid session)
    {
        _config.RememberEnd(session);
        _config.Save(_options.DataDir);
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
                AcknowledgeEnd(session);
            }
            finally { _gate.Release(); }
        }
        catch (Exception ex) { AgentLog.Warn($"通知服务器结束会话失败（{ex.GetType().Name}）"); }
    }

    private void AcknowledgeEnd(Guid session)
    {
        if (!_config.MustEnd(session)) return;
        _config.AcknowledgeEnd(session);
        _config.Save(_options.DataDir);
    }

    private async Task DrainPendingEndsAsync(ServerInfo server)
    {
        List<Guid> pending;
        await _gate.WaitAsync();
        try
        {
            pending = [.. _config.PendingEnds ?? []];
            if (_config.RetiredSession is { } last) pending.Add(last);
        }
        finally { _gate.Release(); }
        foreach (var session in pending)
        {
            if (!ReferenceEquals(_server, server) || _stopping.IsCancellationRequested) break;
            await EndRetiredSessionAsync(server, session);
        }
    }
}
