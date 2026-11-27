using PrivateChat.Agent.Platform;
using PrivateChat.Agent.Session;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent.Service;

/// <summary>
/// 一次远程的事件日志（服务是唯一的写入者）：开始、进出 Windows 安全界面（UAC、Ctrl+Alt+Del）和锁屏、在那上面能操作了多久、结束。
/// 进出按服务自己看到的写：UAC 是服务批了那种界面的画面（<see cref="Approved"/>）才算进去，锁屏是服务自己看到会话锁着、这次远程又能看锁屏
/// （<see cref="LockObserved"/>）。工作进程报的只用来算"可操作多久"，而且先和服务自己的上限取交集（WorkerSessionHost），报离开也要服务这边没再批。
/// </summary>
internal sealed class SessionAudit(AgentSessionRequest request)
{
    /// <summary>这么久没再批 UAC 的画面就算离开了（静止的提示不会一直出新帧）。</summary>
    private const int ApprovalGapMs = 30_000;

    private readonly Lock _sync = new();
    private bool _ended;
    private int _generation = -1;
    private long? _entered;
    private RemoteDesktopKind _enteredKind;
    private long _lastApproval;
    private long? _operatingSince;
    private RemoteDesktopKind _operatingKind;

    // 中文和 Windows 之间留一个空格（"进入 Windows 安全界面"）
    private static string Place(RemoteDesktopKind kind) => kind == RemoteDesktopKind.LockScreen ? "锁屏界面" : " Windows 安全界面";

    internal static void Write(string message)
    {
        if (SessionLauncher.CurrentUserOnly) AgentLog.Info($"事件日志：{message}");
        else EventLogWriter.Write(message);
    }

    public void Start(SecureDesktopGrant grant)
    {
        var mode = request.Mode == RemoteSessionMode.View ? "只看" : "控制";
        var consent = request.Consent == RemoteConsentType.Prompt ? "本机同意" : "PIN 或免同意";
        Write($"远程 {request.SessionId} 开始：{AuditFields.Controller(request.ControllerName)}，{mode}，{consent}，" +
            $"勾选管理员确认：{(grant.AllowUac ? "是" : "否")}，服务器上限 {grant.ServerLevel}，本机上限 {(int)grant.LocalCeiling}，本版本上限 {(int)grant.Cap}");
    }

    /// <summary>服务批了一帧 UAC / 锁屏的画面。</summary>
    public void Approved(RemoteDesktopKind kind)
    {
        lock (_sync)
        {
            if (_ended) return;
            _lastApproval = Environment.TickCount64;
            if (kind == RemoteDesktopKind.SecurePrompt) Enter(kind);
        }
    }

    /// <summary>服务自己看到会话锁着 / 没锁了（只在这次远程能看锁屏时调）。</summary>
    public void LockObserved(bool locked)
    {
        lock (_sync)
        {
            if (_ended) return;
            if (locked) Enter(RemoteDesktopKind.LockScreen);
            else if (_enteredKind == RemoteDesktopKind.LockScreen) Leave();
        }
    }

    /// <summary>服务每隔一会儿调：UAC 那边很久没再批画面了就算离开。</summary>
    public void Tick()
    {
        lock (_sync)
            if (!_ended && _entered is not null && _enteredKind == RemoteDesktopKind.SecurePrompt && Environment.TickCount64 - _lastApproval > ApprovalGapMs) Leave();
    }

    /// <summary>工作进程报的（已和服务的上限取交集）：只用来算"可操作多久"；报到平常桌面、而且服务这边也有一阵没批 UAC 的画面了，才算离开 UAC。</summary>
    public void Desktop(int generation, RemoteDesktopKind kind, bool see, bool operate)
    {
        lock (_sync)
        {
            if (_ended || !AuditFields.Next(_generation, generation)) return;
            _generation = generation;
            var secure = kind is RemoteDesktopKind.SecurePrompt or RemoteDesktopKind.LockScreen;
            if (_operatingSince is not null && _operatingKind != kind) EndOperating();
            if (secure && see && operate)
            {
                _operatingSince ??= Environment.TickCount64;
                _operatingKind = kind;
            }
            else EndOperating();
            if (kind == RemoteDesktopKind.Normal && _enteredKind == RemoteDesktopKind.SecurePrompt && Environment.TickCount64 - _lastApproval > 1000) Leave();
        }
    }

    private void Enter(RemoteDesktopKind kind)
    {
        if (_entered is not null && _enteredKind == kind) return;
        Leave();
        _entered = Environment.TickCount64;
        _enteredKind = kind;
        Write($"远程 {request.SessionId} 进入{Place(kind)}");
    }

    private void EndOperating()
    {
        if (_operatingSince is not { } since) return;
        _operatingSince = null;
        Write($"{AuditFields.Controller(request.ControllerName)} 在{Place(_operatingKind)}上可操作 {(Environment.TickCount64 - since) / 1000} 秒（远程 {request.SessionId}，工作进程报的）");
    }

    private void Leave()
    {
        if (_entered is not { } entered) return;
        _entered = null;
        Write($"远程 {request.SessionId} 离开{Place(_enteredKind)}，停留 {(Environment.TickCount64 - entered) / 1000} 秒");
    }

    public void End()
    {
        lock (_sync)
        {
            if (_ended) return;
            _ended = true;
            EndOperating();
            Leave();
            Write($"远程 {request.SessionId} 结束");
        }
    }
}
