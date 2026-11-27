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
            // 没说是哪个会话、哪一次登录回答的：勾选不算（起工作进程时没法核对是不是同一个人）
            if (!answer.Accept || !answer.AllowUac || !OfferUac(request) || answer.WindowsSession is not { } windows || answer.LogonTime is not { } logon) return false;
            _localConsent = new(request.SessionId, request.Mode, DateTimeOffset.UtcNow, LocalConsentRecord.CurrentBoot, windows, logon);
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

    /// <summary>
    /// 服务器发来的模式、同意方式要是认得的（转换器也收数字：没定义的数字不能落到"点同意"那条规矩里，拿服务器说的勾选算数）。
    /// 不认得的整条不处理。
    /// </summary>
    private static bool KnownRequest(AgentSessionRequest request)
    {
        if (Enum.IsDefined(request.Mode) && Enum.IsDefined(request.Consent)) return true;
        AgentLog.Warn($"远程请求 {request.SessionId} 里有不认识的模式或同意方式（{(int)request.Mode}、{(int)request.Consent}），不处理");
        return false;
    }

    /// <summary>
    /// "也允许处理管理员确认"只认本机记下的勾选：点同意的那种要对上这台电脑记的那一次；别的同意方式用不着勾选，一律当没勾
    /// （服务器说勾了也不算）。
    /// </summary>
    private AgentSessionRequest CheckLocalConsent(AgentSessionRequest request)
    {
        if (!request.AllowUac || _hooks.LocalCeiling is null) return request;
        if (request.Consent != RemoteConsentType.Prompt) return request with { AllowUac = false };
        try
        {
            var allowed = _localConsent is { } saved && saved.Matches(request, DateTimeOffset.UtcNow)
                && _consent?.IsCancellationRequested == false && LocalConsentRecord.Read(ConsentFile) == saved;
            // 起工作进程时再对一次：控制台还是勾选的那个人、那一次登录（WorkerSessionHost）
            if (allowed) ConsentBinding.Remember(request.SessionId, _localConsent!.WindowsSession, _localConsent.LogonTime);
            else ConsentBinding.Forget(request.SessionId);
            return request with { AllowUac = allowed };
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

    /// <summary>
    /// 和服务器的长连接断了、正在重连（SignalR 的 Reconnecting，同步调）：这期间网页上调低的档位送不过来，正在跑的远程先把安全界面、锁屏停下，
    /// 等重连后服务器补发的这次远程的请求用上了（<see cref="ResumeSecureAfterReplayAsync"/>）再接着来。平常的桌面不受影响。
    /// </summary>
    private void SuspendSecureWhileReconnecting()
    {
        if (Volatile.Read(ref _runner) is WorkerSessionHost worker) _ = worker.SuspendSecureAsync(true);
    }

    /// <summary>重连后补发的请求已经按"只降不升"用到了这次远程上（拿着 _gate 调）：安全界面、锁屏接着来。</summary>
    private static async Task ResumeSecureAfterReplayAsync(ISessionHost running)
    {
        if (running is WorkerSessionHost worker) await worker.SuspendSecureAsync(false);
    }

    private async Task RestrictRunningAsync(ISessionHost running, AgentSessionRequest request)
    {
        running.Request = request;
        if (running is WorkerSessionHost worker && _hooks.LocalCeiling is { } read)
            await worker.RestrictAsync(SecureDesktopGrant.ForSession(request, read()));
    }

    /// <summary>
    /// 本机上限存好了（管理员管道）。拿到 _gate 之后再看正在跑的是哪一次远程：建远程（读 HKLM、建 WorkerSessionHost、赋给 _runner）
    /// 也在 _gate 里，所以存之前读到旧值建起来的那一次，这里一定看得到、一起调低。
    /// </summary>
    internal async Task LocalCeilingChangedAsync(SecureDesktopLevel saved)
    {
        await _gate.WaitAsync();
        try
        {
            if (_runner is WorkerSessionHost worker)
                await worker.RestrictAsync(SecureDesktopGrant.ForSession(worker.Request, saved));
        }
        finally { _gate.Release(); }
        if (_hub is { } hub) await ReportAsync(hub);
    }
}
