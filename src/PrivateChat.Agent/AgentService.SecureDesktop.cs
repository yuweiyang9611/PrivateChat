using PrivateChat.Agent.Service;
using PrivateChat.Agent.Session;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent;

public sealed partial class AgentService
{
    // 服务器回放同意结果只能收紧。本机勾选的会话号存在服务的数据目录，重连或重启后也能核对。
    private string ConsentFile => Path.Combine(_options.DataDir, "secure-consent");

    private async Task<bool?> RecordLocalConsentAsync(AgentSessionRequest request, Ui.ConsentAnswer answer, CancellationTokenSource consent)
    {
        if (_hooks.LocalCeiling is null) return false;
        await _gate.WaitAsync();
        try
        {
            if (_ended.Contains(request.SessionId) || consent.IsCancellationRequested || _consent != consent) return null;
            if (!answer.Accept || !answer.AllowUac || !OfferUac(request))
            {
                ForgetLocalConsent(request.SessionId);
                return false;
            }
            File.WriteAllText(ConsentFile + ".tmp", request.SessionId.ToString("D"));
            File.Move(ConsentFile + ".tmp", ConsentFile, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AgentLog.Warn($"没有保存本机勾选结果，这次只允许平常桌面：{ex.Message}");
            return false;
        }
        finally { _gate.Release(); }
    }

    private AgentSessionRequest CheckLocalConsent(AgentSessionRequest request)
    {
        if (!request.AllowUac || request.Consent != RemoteConsentType.Prompt || _hooks.LocalCeiling is null) return request;
        return request with { AllowUac = HasLocalConsent(request.SessionId) };
    }

    private bool HasLocalConsent(Guid id)
    {
        try { return File.Exists(ConsentFile) && Guid.TryParse(File.ReadAllText(ConsentFile), out var saved) && saved == id; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private void ForgetLocalConsent(Guid id)
    {
        if (_hooks.LocalCeiling is null) return;
        try { if (HasLocalConsent(id)) File.Delete(ConsentFile); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AgentLog.Warn($"清除本机勾选记录失败：{ex.Message}");
        }
    }

    private bool OfferUac(AgentSessionRequest request) => request.Mode == RemoteSessionMode.Control
        && _hooks.LocalCeiling is { } read && SecureDesktopGrant.ForSession(request, read()).Effective >= SecureDesktopLevel.UacWhenAsked;

    // 已开始的补发请求可能比 HTTP 同意应答先到。同一会话两个来源都只能收紧。
    private async Task ApplyConsentResultAsync(AgentSessionRequest request, SessionInfo info, bool checkedLocally, CancellationToken ct)
    {
        var level = SecureDesktopGrant.LowerServerLevel(request.SecureDesktopLevel, info.SecureDesktopLevel);
        var allowed = checkedLocally && info.AllowUac;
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

    internal async Task LocalCeilingChangedAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (_runner is { } running) await RestrictRunningAsync(running, running.Request);
        }
        finally { _gate.Release(); }
        if (_hub is { } hub) await ReportAsync(hub);
    }
}
