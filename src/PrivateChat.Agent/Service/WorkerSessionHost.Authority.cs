using System.Text.Json.Nodes;
using PrivateChat.Agent.Platform;
using PrivateChat.Agent.Session;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent.Service;

/// <summary>
/// 服务这边自己说了算的几样（工作进程说的只作参考，只能让服务更小心）：
/// - 批每一帧画面（secureFrame，平常桌面的也批：服务已经收到锁定通知、工作进程还没收到的那一下，幕布可能还被认成平常桌面）：
///   按服务手里的上限、服务自己看到的控制台（是不是这个会话、Active、还是起工作进程时的那一次登录）和锁屏（锁定通知、锁屏标志）。
/// - 暂停（和服务器的连接断了，见 AgentService.SecureDesktop）：服务这一级的代数 + 暂停，每变一次编号加一经管道送过去；
///   每秒再送一次当"租约"，工作进程 4 秒收不到就自己当作暂停（服务卡住、管道堵住也不会一直用着旧的权限）。
/// - 剪贴板：控制模式、远程还在、带的桌面状态编号是最后报的那次而且是平常桌面上能操作、服务自己看到没锁；放行时取作废编号，跟着请求走。
/// - 勾选"也允许处理管理员确认"的是哪个人、哪一次登录：起工作进程时控制台换了人就不认。
/// - 别的账户（不是装服务、切换时记下的那个账户，也不是这次远程开始时同意过的那一次登录）登录在电脑前：先问电脑前的人；
///   问着的时候这次远程的一切都不放行（画面、声音、锁屏上的操作、Ctrl+Alt+Del 都走 <see cref="LogonMatches"/>），
///   答"是"才改绑到这一次登录，答"否"或没答这次远程就结束（AgentService.AskNewLoginAsync）。工作进程那边同时暂停键鼠（SessionWorker.LoginProbe）。
/// </summary>
internal sealed partial class WorkerSessionHost
{
    /// <summary>工作进程多久收不到"租约"就当作暂停（SessionRunner 里同一个数）。</summary>
    internal const int LeaseMs = 4000;

    private bool _suspended;
    private long _authorityGeneration = -1;
    private long _authoritySeq;
    /// <summary>上限是第几版（每调低一次加一）：租约里带着，工作进程用上的比它旧就先当暂停。</summary>
    private long _grantRevision;
    private bool _closing;
    private IConsoleState _console = WindowsConsoleState.Instance;
    /// <summary>
    /// 这次远程绑定的那一次登录（WTS 的登录时间）。起工作进程时问不到（查询一时失败、还没人登录的 PIN 远程）就先空着，
    /// 之后第一次在这个会话里问到确定的登录时间时绑上；两边都问不到不算对得上。拿着 _authority 读写。
    /// </summary>
    private DateTime? _launchLogon;
    private int _desktopSequence = -1;
    private (RemoteDesktopKind Kind, bool See, bool Operate)? _desktopState;
    private volatile bool _workerAlive;

    /// <summary>电脑前答应过的那一次登录（别的账户登录时问过、答了"是"）；开始时是请求到达时的那一次登录。拿着 _authority 读写。</summary>
    private ConsoleLogin? _approvedLogin = approvedLogin;
    /// <summary>正在问（或问过）电脑前的哪一次登录、答应的是哪一次登录（null = 没答应，这次远程正在结束）。拿着 _authority 读写。</summary>
    private (ConsoleLogin Login, Task<ConsoleLogin?> Answer)? _consoleQuestion;

    /// <summary>
    /// 拿着 _authority 调：现在登录在电脑前的账户能不能接着看这次远程。没有记下归属账户（开发模式、没切换过的电脑）、没人登录、
    /// 就是归属账户、就是答应过的那一次登录：能。别的：开始问（一次只问一个；查不到登录时间也算看到了，从这时起算时限），
    /// 问着、没答应都不能。
    /// </summary>
    private bool ConsoleLoginAllowed()
    {
        if (owner is not { Length: > 0 } || consoleIdentity is null || askConsole is null) return true;
        var login = consoleIdentity(_session);
        // 账户和登录时间都查不到 = 这个会话里没人登录（登录界面）：和以前一样不问，画面照跟进线的规矩（没有确定的登录不放行）
        var loggedOn = login.Sid is { Length: > 0 } || login.Logon is not null;
        if (SwitchDecision.ConsoleLoginAllowed(owner, login, _approvedLogin, loggedOn)) return true;
        // 问着的、没答应的（正在结束）：不再问；答应过别的一次登录、现在又换了：再问
        if (_consoleQuestion is { } asking && (!asking.Answer.IsCompletedSuccessfully || asking.Answer.Result is null)) return false;
        _consoleQuestion = (login, AskConsoleAsync(login));
        return false;
    }

    private async Task<ConsoleLogin?> AskConsoleAsync(ConsoleLogin login)
    {
        await Task.Yield();
        AgentLog.Info($"远程 {Id}：电脑前换成了别的账户，先问电脑前的人；问着的时候这次远程什么都不放行");
        ConsoleLogin? accepted;
        try { accepted = await askConsole!(login); }
        catch (Exception ex)
        {
            AgentLog.Warn($"远程 {Id}：问电脑前的人出错：{ex.Message}");
            accepted = null;
        }
        var dropUac = false;
        lock (_authority)
        {
            if (accepted is { } yes && yes.Authorizes(consoleIdentity!(_session)) && !_closing)
            {
                _approvedLogin = yes;
                if (_launchLogon != yes.Logon)
                {
                    // 改绑到答应的这一次登录：锁屏提示、重新锁屏、Ctrl+Alt+Del 之后都对着这个人；"也允许处理管理员确认"是上一个人勾的，不再算
                    _launchLogon = yes.Logon;
                    dropUac = _grant.AllowUac;
                }
                AgentLog.Info($"远程 {Id}：电脑前的人同意了，接着远程");
            }
            else accepted = null;
        }
        if (dropUac) await RestrictAsync(_grant with { AllowUac = false }, mayEnd: false);
        return accepted;
    }

    /// <summary>
    /// 工作进程问"电脑前这一次登录能不能接着看"：用服务自己看到的登录，答案和服务自己问的是同一个（不会问两遍）。
    /// 返回答应的那一次登录（工作进程按它放行），没答应是 null。
    /// </summary>
    private async Task<ConsoleLogin?> ConsoleLoginApprovedAsync(ConsoleLogin reported)
    {
        Task<ConsoleLogin?>? answer;
        lock (_authority)
        {
            if (owner is not { Length: > 0 } || consoleIdentity is null || askConsole is null) return null;
            var current = consoleIdentity(_session);
            if (!string.Equals(current.Sid, reported.Sid, StringComparison.OrdinalIgnoreCase)) return null;
            if (ConsoleLoginAllowed()) return current;
            answer = _consoleQuestion?.Answer;
        }
        if (answer is null || await answer is not { } approved) return null;
        lock (_authority) return approved.Authorizes(consoleIdentity(_session)) && ConsoleLoginAllowed() ? approved : null;
    }

    /// <summary>起工作进程之前：点同意的远程勾了"也允许处理管理员确认"，要是控制台现在不是勾的那个人那一次登录，就不认这个勾选。</summary>
    private void CheckConsentBinding(uint session)
    {
        lock (_authority)
        {
            if (Request.Consent != RemoteConsentType.Prompt || !_grant.AllowUac) return;
            if (ConsentBinding.Take(Id, session, _launchLogon ?? _console.Info(session).LogonTime)) return;
            _grant = _grant with { AllowUac = false };
            Request = Request with { AllowUac = false };
        }
        AgentLog.Warn($"远程 {Id}：勾选\"也允许处理管理员确认\"的不是现在控制台上的这个人（或者这一次登录），这次远程不能处理管理员确认");
    }

    /// <summary>
    /// 服务这一级的代数和暂停（AgentService 拿着自己的锁调；建远程时也调一次，继承当时的状态）。旧的代数不认；同一代只认变化。
    /// </summary>
    public void SetAuthority(long generation, bool suspended)
    {
        PipePeer? peer;
        JsonObject message;
        lock (_authority)
        {
            if (generation < _authorityGeneration || (generation == _authorityGeneration && suspended == _suspended)) return;
            var changed = suspended != _suspended;
            _authorityGeneration = generation;
            _suspended = suspended;
            _authoritySeq++;
            message = AuthorityMessage();
            peer = _peer;
            if (!changed) return;
        }
        AgentLog.Info(suspended ? $"远程 {Id}：和服务器的连接断了，安全界面、锁屏先暂停（第 {generation} 代）"
            : $"远程 {Id}：重连后补发的请求用上了，安全界面、锁屏照常（第 {generation} 代）");
        if (peer is not null) _ = SendAuthorityAsync(peer, message);
    }

    /// <summary>拿着 _authority 调。租约到期时刻是服务定的绝对时刻（SleepClock，两边共用）。</summary>
    private JsonObject AuthorityMessage() => new()
    {
        ["seq"] = _authoritySeq, ["suspended"] = _suspended, ["revision"] = _grantRevision, ["expiresAt"] = SleepClock.Now + LeaseMs,
    };

    /// <summary>
    /// 拿着 _authority 调：这一次看到的登录时间是不是这次远程绑定的那一次。还没绑（起的时候问不到、没人登录）：第一次问到确定的就绑上。
    /// 问不到（null）的一律不算对得上。
    /// </summary>
    private bool LogonMatches(DateTime? now)
    {
        if (now is not { } seen) return false;
        // 别的账户登录在电脑前、还没答应：一律不算（问着的时候什么都不放行）。没答应之前也不绑定这一次登录
        if (!ConsoleLoginAllowed()) return false;
        if (_launchLogon is null)
        {
            _launchLogon = seen;
            AgentLog.Info($"远程 {Id}：绑定这个会话现在的这一次登录");
        }
        return _launchLogon == seen;
    }

    private async Task SendAuthorityAsync(PipePeer peer, JsonObject message)
    {
        try { await peer.NotifyAsync("authority", message, _cts.Token); }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested) { }
        catch (Exception ex) { AgentLog.Warn($"远程 {Id}：权限状态没送到工作进程：{ex.Message}"); }
    }

    /// <summary>每秒把现在的权限状态再送一次（工作进程拿它续租约）。</summary>
    private async Task LeaseLoopAsync(PipePeer peer, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                JsonObject message;
                lock (_authority) message = AuthorityMessage();
                await SendAuthorityAsync(peer, message);
                await Task.Delay(1000, ct);
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>
    /// 这一帧画面（或声音）能不能发：服务自己看控制台、登录、锁屏，再按自己手里的上限批。
    /// 平常桌面：会话没锁、服务没收到锁定通知（锁着的话要这次远程本来就能看锁屏）；UAC：还要没暂停、能看 UAC；锁屏：没暂停、能看锁屏。
    /// </summary>
    private JsonObject ApprovesFrame(RemoteDesktopKind kind)
    {
        bool approved;
        long generation;
        var observedAt = SleepClock.Now;
        lock (_authority)
        {
            generation = SessionLockNotice.Current(_session).Generation;
            approved = Approves(kind);
            if (approved && kind is RemoteDesktopKind.SecurePrompt or RemoteDesktopKind.LockScreen) _audit.Approved(kind);
            if (approved && kind == RemoteDesktopKind.LockScreen) DiscloseLockScreen();
        }
        // 服务看的时刻、那时的锁屏代数：工作进程按这两样记平常桌面的批准，晚到的旧回答不会多给
        return new JsonObject { ["see"] = approved, ["lockGeneration"] = generation, ["observedAt"] = observedAt };
    }

    /// <summary>拿着 _authority 调。</summary>
    private bool Approves(RemoteDesktopKind kind)
    {
        if (_finished.Task.IsCompleted || _closing || _cts.IsCancellationRequested) return false;
        if (_console.ActiveId() != _session) return false;
        var info = _console.Info(_session);
        if (info.ConnectState != ConsoleOwnership.Active || !LogonMatches(info.LogonTime)) return false;
        var lockedOrUnsure = SessionLockNotice.IsHeld(_session) || info.Lock != ConsoleSession.LockState.Unlocked;
        var lockScreen = !_suspended && DesktopPolicy.Decide(RemoteDesktopKind.LockScreen, Request.Mode, Request.Consent, _grant).See;
        return kind switch
        {
            RemoteDesktopKind.Normal => !lockedOrUnsure || lockScreen,
            RemoteDesktopKind.SecurePrompt => !_suspended && !lockedOrUnsure && DesktopPolicy.Decide(kind, Request.Mode, Request.Consent, _grant).See,
            RemoteDesktopKind.LockScreen => lockScreen,
            _ => false,
        };
    }

    private void OnDesktopReport(JsonObject message)
    {
        var sequence = message["generation"]!.GetValue<int>();
        var kind = (RemoteDesktopKind)message["kind"]!.GetValue<int>();
        DesktopAccess access;
        lock (_authority)
        {
            access = DesktopPolicy.Decide(kind, Request.Mode, Request.Consent, _grant);
            if (_suspended && kind != RemoteDesktopKind.Normal) access = DesktopAccess.None;
            if (AuditFields.Next(_desktopSequence, sequence))
            {
                _desktopSequence = sequence;
                var state = (kind, access.See && message["see"]!.GetValue<bool>(), access.Operate && message["operate"]?.GetValue<bool>() == true);
                // 不在平常桌面上能操作了：界面进程那边还排着没做的剪贴板读写作废（在锁里换编号：放行时取的编号和它排好先后）
                if (state != (RemoteDesktopKind.Normal, true, true)) ui.InvalidateClipboard();
                _desktopState = state;
            }
        }
        _audit.Desktop(sequence, kind, access.See && message["see"]!.GetValue<bool>(), access.Operate && message["operate"]?.GetValue<bool>() == true);
    }

    /// <summary>
    /// 剪贴板请求：控制模式、这次远程还在、带的桌面状态编号就是最后报的那次、那次是平常桌面上能操作，服务自己看到控制台是这个会话、没锁、
    /// 没收到锁定通知。放行时的作废编号（epoch）跟着请求交给界面进程。
    /// </summary>
    private bool ClipboardAllowed(JsonObject message, out int epoch)
    {
        lock (_authority)
        {
            epoch = ui.ClipboardEpoch;
            if (_finished.Task.IsCompleted || _closing || Request.Mode != RemoteSessionMode.Control) return false;
            if (message["desktop"]?.GetValue<int>() is not { } sequence || sequence != _desktopSequence || _desktopState != (RemoteDesktopKind.Normal, true, true)) return false;
            if (_console.ActiveId() != _session || SessionLockNotice.IsHeld(_session)) return false;
            return _console.Info(_session).Lock == ConsoleSession.LockState.Unlocked;
        }
    }
}
