using PrivateChat.Agent.Service;
using PrivateChat.Agent.Session;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent;

public sealed partial class AgentService
{
    private string ConsentFile => Path.Combine(_options.DataDir, "secure-consent");
    private LocalConsentRecord? _localConsent;
    private AgentSessionRequest? _deferredActive;

    // 持有 _gate 时读写。即使文件删除失败，旧文件也没有对应的内存记录，不能授权。
    private void ClearLocalConsent()
    {
        if (_hooks.LocalCeiling is null) return;
        _localConsent = null;
        _deferredActive = null;
        try
        {
            File.Delete(ConsentFile);
            File.Delete(ConsentFile + ".tmp");
        }
        catch (DirectoryNotFoundException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AgentLog.Warn($"清除本机勾选记录失败：{ex.Message}");
        }
    }

    private void ForgetLocalConsent(Guid id)
    {
        if (_localConsent?.SessionId == id) ClearLocalConsent();
    }

    private async Task<bool?> RecordLocalConsentAsync(AgentSessionRequest request, Ui.ConsentAnswer answer, CancellationTokenSource consent)
    {
        if (_hooks.LocalCeiling is null) return false;
        await _gate.WaitAsync();
        try
        {
            if (_ended.Contains(request.SessionId) || consent.IsCancellationRequested || _consent != consent) return null;
            ClearLocalConsent();
            if (!answer.Accept || !answer.AllowUac || !OfferUac(request)) return false;
            _localConsent = new(request.SessionId, request.Mode, DateTimeOffset.UtcNow, LocalConsentRecord.CurrentBoot);
            _localConsent.Save(ConsentFile);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ClearLocalConsent();
            AgentLog.Warn($"没有保存本机勾选结果，这次只允许平常桌面：{ex.Message}");
            return false;
        }
        finally { _gate.Release(); }
    }

    private bool DeferConsentReplay(AgentSessionRequest request)
    {
        if (_localConsent?.SessionId != request.SessionId || !request.Active) return false;
        _deferredActive = _deferredActive is { } old ? request with
        {
            AllowUac = old.AllowUac && request.AllowUac && old.Mode == request.Mode && old.Consent == request.Consent,
            SecureDesktopLevel = SecureDesktopGrant.LowerServerLevel(old.SecureDesktopLevel, request.SecureDesktopLevel),
        } : request;
        return true;
    }

    private AgentSessionRequest CheckLocalConsent(AgentSessionRequest request)
    {
        if (!request.AllowUac || request.Consent != RemoteConsentType.Prompt || _hooks.LocalCeiling is null) return request;
        try
        {
            return request with { AllowUac = _localConsent is { } saved && saved.Matches(request, DateTimeOffset.UtcNow)
                && _consent?.IsCancellationRequested == false && LocalConsentRecord.Read(ConsentFile) == saved };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return request with { AllowUac = false };
        }
    }

    private async Task ClearAfterConsentAsync(CancellationTokenSource consent)
    {
        await _gate.WaitAsync();
        try { if (_consent == consent) ClearLocalConsent(); }
        finally { _gate.Release(); }
    }

    private bool OfferUac(AgentSessionRequest request) => request.Mode == RemoteSessionMode.Control
        && _hooks.LocalCeiling is { } read && SecureDesktopGrant.ForSession(request, read()).Effective >= SecureDesktopLevel.UacWhenAsked;

    // 已开始的补发请求可能比 HTTP 同意应答先到。同一会话两个来源都只能收紧。
    private async Task ApplyConsentResultAsync(AgentSessionRequest request, SessionInfo info, bool checkedLocally, CancellationToken ct)
    {
        var level = SecureDesktopGrant.LowerServerLevel(request.SecureDesktopLevel, info.SecureDesktopLevel);
        var allowed = checkedLocally && info.AllowUac;
        if (_deferredActive is { } active && active.SessionId == request.SessionId)
        {
            level = SecureDesktopGrant.LowerServerLevel(level, active.SecureDesktopLevel);
            allowed &= active.AllowUac && active.Mode == request.Mode && active.Consent == request.Consent;
        }
        if (_runner is { } running && running.Id == request.SessionId)
            await RestrictRunningAsync(running, running.Request with
            {
                SecureDesktopLevel = SecureDesktopGrant.LowerServerLevel(running.Request.SecureDesktopLevel, level),
                AllowUac = running.Request.AllowUac && allowed,
            });
        else if (!_ended.Contains(request.SessionId) && !ct.IsCancellationRequested)
            StartRunner(request with { Active = true, SecureDesktopLevel = level, AllowUac = allowed });
    }

    private async Task RestrictRunningAsync(ISessionHost running, AgentSessionRequest request)
    {
        running.Request = request;
        if (running is WorkerSessionHost worker && _hooks.LocalCeiling is { } read)
            await worker.RestrictAsync(SecureDesktopGrant.ForSession(request, read()));
    }

    internal async Task LocalCeilingChangedAsync(SecureDesktopLevel saved)
    {
        var target = Volatile.Read(ref _runner);
        await _gate.WaitAsync();
        try
        {
            if (target is WorkerSessionHost worker && target == _runner)
                await worker.RestrictAsync(SecureDesktopGrant.ForSession(worker.Request, saved));
        }
        finally { _gate.Release(); }
        if (_hub is { } hub) await ReportAsync(hub);
    }
}
