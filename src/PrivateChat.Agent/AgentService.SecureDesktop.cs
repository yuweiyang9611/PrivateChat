using Microsoft.AspNetCore.SignalR.Client;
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
            // 起工作进程时再对一次：控制台还是勾选的那个人、那一次登录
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
    // generation：问同意应答时是第几代连接（应答回来之前断过线的，按旧的一代算，开始后暂停安全界面、锁屏，等补发）。
    private async Task ApplyConsentResultAsync(AgentSessionRequest request, SessionInfo info, bool checkedLocally, long generation, CancellationToken ct,
        uint? console, Service.ConsoleLogin? principal)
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
        else if (!_updating && _runner is null && _teardown.Drained.IsCompletedSuccessfully && SameConsole(console, principal)
            && !_ended.Contains(request.SessionId) && !ct.IsCancellationRequested)
        {
            // 服务器刚回的同意结果是那一代连接上的状态：那一代就是现在的才不用等重连后的补发
            _startGeneration = generation;
            StartRunner(request with { Active = true, SecureDesktopLevel = level, AllowUac = allowed }, console, principal);
        }
    }

    // 服务这一级的权限状态：第几代连接、正在跑的远程是不是在等重连后的补发（暂停安全界面、锁屏）。拿着 _authorityLock 改、读。
    private readonly Lock _authorityLock = new();
    private long _authorityGeneration;
    private bool _authoritySuspended;
    /// <summary>这一次要开始的远程是哪一代连接上收到的请求开始的（-1 = 不知道，按旧的算）。拿着 _gate 写、读。</summary>
    private long _startGeneration = -1;
    private const int LevelPullMs = 15_000;

    /// <summary>服务停止时：正在跑的远程走完收尾（RunAsync 被取消时可能没走到最后的 StopRunnerAsync）。</summary>
    internal async Task ShutdownSessionAsync()
    {
        try { await StopRunnerAsync(); }
        catch (Exception ex) { AgentLog.Warn($"服务停止时收尾远程出错：{ex.Message}"); }
    }

    /// <summary>现在是第几代（收到 SessionRequested 时当场取，跟着请求走）。</summary>
    private long AuthorityGeneration
    {
        get
        {
            lock (_authorityLock) return _authorityGeneration;
        }
    }

    /// <summary>
    /// 和服务器的长连接断了、正在重连（SignalR 的 Reconnecting，同步调）：这期间网页上调低的档位送不过来，新的一代开始，正在跑的远程先把安全界面、
    /// 锁屏停下（之后才建的远程也继承这个状态），等这一代连接上服务器补发的这次远程的请求用上了（<see cref="ResumeSecureAfterReplay"/>）再接着来。
    /// 平常的桌面不受影响。
    /// </summary>
    private void SuspendSecureWhileReconnecting()
    {
        lock (_authorityLock)
        {
            _authorityGeneration++;
            _authoritySuspended = true;
            if (Volatile.Read(ref _runner) is ISecureDesktopAuthorityHost authority)
                authority.SetAuthority(_authorityGeneration, true);
        }
    }

    /// <summary>新连上（不是重连）：之前的远程都已经收掉了，新的一代从"不用等补发"开始。</summary>
    private void NewConnectionAuthority()
    {
        lock (_authorityLock)
        {
            _authorityGeneration++;
            _authoritySuspended = false;
        }
    }

    /// <summary>
    /// 刚建好的远程继承服务这一级的状态：在这一代连接上收到的请求开始的（或者同意之后服务器刚回的）是新的，不用等补发；更早的那一代收到的按暂停算。
    /// 再起一个定期问服务器"这次远程现在的档位"的循环（补上推送丢了的调低）。拿着 _gate 调。
    /// </summary>
    private void InheritAuthority(ISessionHost runner)
    {
        if (runner is not ISecureDesktopAuthorityHost authority) return;
        lock (_authorityLock)
        {
            if (_startGeneration == _authorityGeneration) _authoritySuspended = false;
            authority.SetAuthority(_authorityGeneration, _authoritySuspended);
        }
        _startGeneration = -1;
        _ = PullSessionLevelAsync(authority);
    }

    /// <summary>重连后补发的请求已经按"只降不升"用到了这次远程上（拿着 _gate 调）：是这一代收到的才接着来，更早的不算。</summary>
    private void ResumeSecureAfterReplay(ISessionHost running, long generation)
    {
        if (running is not ISecureDesktopAuthorityHost authority) return;
        lock (_authorityLock)
        {
            if (generation != _authorityGeneration || !_authoritySuspended) return;
            _authoritySuspended = false;
            authority.SetAuthority(_authorityGeneration, false);
        }
    }

    /// <summary>
    /// 远程跑着的时候每 15 秒问服务器一次这次远程现在的档位（AgentHubEvents.SessionLevel），比现在的低就照着调低：设备档位调低的推送丢了也补得上。
    /// 老服务器没有这个方法（"方法不存在"）：不再问；别的出错（服务器一时出错、超时、断线）下一轮接着问。
    /// 服务器说这次远程已经不在了（null）：照"远程被结束"收掉。
    /// </summary>
    private async Task PullSessionLevelAsync(ISecureDesktopAuthorityHost authority)
    {
        while (true)
        {
            await Task.Delay(LevelPullMs);
            if (Volatile.Read(ref _runner) != authority) return;
            if (_hub is not { State: Microsoft.AspNetCore.SignalR.Client.HubConnectionState.Connected } hub) continue;
            int? level;
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                level = await hub.InvokeAsync<int?>(AgentHubEvents.SessionLevel, authority.Id, timeout.Token);
            }
            catch (Microsoft.AspNetCore.SignalR.HubException ex) when (UnknownMethod(ex))
            {
                AgentLog.Info("服务器不认识\"问这次远程的档位\"（老服务器），不再问");
                return;
            }
            catch (Microsoft.AspNetCore.SignalR.HubException ex)
            {
                AgentLog.Warn($"问服务器这次远程的档位出错，下一轮再问：{ex.Message}");
                continue;
            }
            catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException or IOException)
            {
                continue;
            }
            if (level is not { } current)
            {
                if (Volatile.Read(ref _runner) != authority) return;
                await OnEndedAsync(authority.Id, "服务器上这次远程已经不在了");
                return;
            }
            await _gate.WaitAsync();
            try
            {
                if (_runner == authority && SecureDesktopGrant.LowerServerLevel(authority.Request.SecureDesktopLevel, current) is { } lower
                    && lower < (authority.Request.SecureDesktopLevel ?? int.MaxValue))
                {
                    AgentLog.Info($"问服务器得知这次远程的档位已经降到 {lower}（推送没收到）：照着调低");
                    await RestrictRunningAsync(authority, authority.Request with { SecureDesktopLevel = lower });
                }
            }
            finally { _gate.Release(); }
        }
    }

    /// <summary>服务器没有这个方法（老服务器）。服务器上的出错（库一时不通等）不算。</summary>
    internal static bool UnknownMethod(Microsoft.AspNetCore.SignalR.HubException ex)
        => ex.Message.Contains("does not exist", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains("Unknown hub method", StringComparison.OrdinalIgnoreCase);

    private async Task RestrictRunningAsync(ISessionHost running, AgentSessionRequest request)
    {
        running.Request = request;
        if (running is ISecureDesktopAuthorityHost authority && _hooks.LocalCeiling is { } read)
            await authority.RestrictAsync(SecureDesktopGrant.ForSession(request, read()));
    }

    /// <summary>
    /// 本机上限存好了（管理员管道）。拿到 _gate 之后再看正在跑的是哪一次远程：建远程（读 HKLM、建会话宿主、赋给 _runner）
    /// 也在 _gate 里，所以存之前读到旧值建起来的那一次，这里一定看得到、一起调低。
    /// </summary>
    internal async Task LocalCeilingChangedAsync(SecureDesktopLevel saved)
    {
        // 先不等 _gate 就把正在跑的那一次调低（只会降，存盘失败了多降一次也没关系）；再在 _gate 里补上正在建的那一次
        if (Volatile.Read(ref _runner) is ISecureDesktopAuthorityHost running) await running.RestrictAsync(SecureDesktopGrant.ForSession(running.Request, saved));
        await _gate.WaitAsync();
        try
        {
            if (_runner is ISecureDesktopAuthorityHost authority)
                await authority.RestrictAsync(SecureDesktopGrant.ForSession(authority.Request, saved));
        }
        finally { _gate.Release(); }
        if (_hub is { } hub) await ReportAsync(hub);
    }
}
