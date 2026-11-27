using PrivateChat.Agent.Platform;
using PrivateChat.Agent.Session;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent.Service;

/// <summary>
/// 一次远程的事件日志（服务是唯一的写入者）：开始、进出 Windows 安全界面（UAC、Ctrl+Alt+Del）和锁屏、在那上面能操作了多久、结束。
/// 工作进程报的能不能看 / 操作先和服务自己的上限取交集（WorkerSessionHost）。
/// </summary>
internal sealed class SessionAudit(AgentSessionRequest request)
{
    private readonly Lock _sync = new();
    private bool _ended;
    private int _generation = -1;
    private long? _entered;
    private RemoteDesktopKind _enteredKind;
    private bool _seeing;
    private long? _operatingSince;
    private RemoteDesktopKind _operatingKind;

    private static string Place(RemoteDesktopKind kind) => kind == RemoteDesktopKind.LockScreen ? "锁屏界面" : "Windows 安全界面";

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
            if (!secure || (_entered is not null && _enteredKind != kind)) Leave();
            if (!secure) return;
            var state = operate ? "可操作" : see ? "只能看" : "已暂停";
            if (_entered is null)
            {
                _entered = Environment.TickCount64;
                _enteredKind = kind;
                Write($"远程 {request.SessionId} 进入{Place(kind)}，{state}");
            }
            else if (_seeing != see) Write($"远程 {request.SessionId} 在{Place(kind)}{state}");
            _seeing = see;
        }
    }

    private void EndOperating()
    {
        if (_operatingSince is not { } since) return;
        _operatingSince = null;
        Write($"{AuditFields.Controller(request.ControllerName)} 在{Place(_operatingKind)}上可操作 {(Environment.TickCount64 - since) / 1000} 秒（远程 {request.SessionId}）");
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
