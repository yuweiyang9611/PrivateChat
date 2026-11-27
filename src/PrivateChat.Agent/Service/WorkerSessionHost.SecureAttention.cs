using System.Text.Json.Nodes;
using PrivateChat.Agent.Platform;
using PrivateChat.Agent.Session;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent.Service;

internal sealed partial class WorkerSessionHost
{
    private readonly SasThrottle _sas = new();
    private string? _dryInputPath;
    private long _lastSasAction;

    internal static bool SasAvailable()
    {
        if (SessionLauncher.CurrentUserOnly) return SessionWorker.TestSeamsAllowed();
        try { return SasPolicy.AllowsServices(SasPolicy.Read()); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return false; }
    }

    /// <summary>
    /// 工作进程请服务按 Ctrl+Alt+Del。服务按自己手里的上限再核一遍：
    /// - 控制模式、能在 UAC 和锁屏上操作（SecureAttention.Granted）、没暂停、这次远程还在；
    /// - 请求比上一次新（actionId，和管道自己的请求编号分开）、没过期（expires 不能比服务收到时晚 2 秒以上，按之前最后再看一次）、
    ///   按的时候的桌面状态就是最后报的那次而且那次能看能操作（desktop）、锁屏代数就是服务现在的（lockGeneration）；
    /// - 服务自己看控制台：是工作进程所在的会话、Active、同一次登录；锁屏标志要么确定没锁（也没收到锁定通知），要么确定锁着（这次远程能操作锁屏）；
    ///   问不到的不按（登录时间问不到的也不按）；
    /// - 这几样问 Windows 要点时间：发之前再对一次没过期、锁屏代数没变、控制台还是这个会话这一次登录。
    /// 然后以服务自己的身份发（SendSAS 发给现在的控制台），开发模式只写一行到键鼠日志。
    /// </summary>
    private JsonObject SendSecureAttention(JsonObject? message)
    {
        static JsonObject Denied(string reason) => new() { ["ok"] = false, ["reason"] = reason };
        var received = Environment.TickCount64;
        lock (_authority)
        {
            if (_finished.Task.IsCompleted || _closing || _cts.IsCancellationRequested || _suspended || !SecureAttention.Granted(Request, _grant))
                return Denied("这次远程不允许按 Ctrl+Alt+Del");
            if (message?["actionId"]?.GetValue<long>() is not { } action || action <= _lastSasAction
                || message["expires"]?.GetValue<long>() is not { } expires || expires > received + SessionWorker.SasExpiryMs || received > expires)
                return Denied("这次 Ctrl+Alt+Del 已经过时了，没有按，请再按一次");
            _lastSasAction = action;
            if (message["desktop"]?.GetValue<int>() != _desktopSequence || _desktopState is not { See: true, Operate: true } state
                || state.Kind is not (RemoteDesktopKind.Normal or RemoteDesktopKind.SecurePrompt or RemoteDesktopKind.LockScreen))
                return Denied("对方电脑的界面刚换了，这次 Ctrl+Alt+Del 没有按，请再按一次");
            var (lockGeneration, held) = SessionLockNotice.Current(_session);
            if (message["lockGeneration"]?.GetValue<long>() is not { } seenGeneration || seenGeneration != lockGeneration)
                return Denied("对方电脑刚锁屏或解锁了，这次 Ctrl+Alt+Del 没有按，请再按一次");
            var info = _console.Info(_session);
            var lockState = held && info.Lock == ConsoleSession.LockState.Unlocked ? ConsoleSession.LockState.Unknown : info.Lock;
            var lockOk = lockState switch
            {
                ConsoleSession.LockState.Unlocked => true,
                ConsoleSession.LockState.Locked => DesktopPolicy.Decide(RemoteDesktopKind.LockScreen, Request.Mode, Request.Consent, _grant).Operate,
                _ => false,
            };
            if (!lockOk || !LogonMatches(info.LogonTime)
                || !SecureAttention.ConsoleAllows(_session, _console.ActiveId(), info.ConnectState == ConsoleOwnership.Active, true, SasAvailable()))
                return Denied("这台电脑当前的会话或策略不允许远程按 Ctrl+Alt+Del");
            if (!_sas.TryTake(received)) return Denied("请稍等两秒再按 Ctrl+Alt+Del");
            // 前面几样问 Windows 要点时间：发之前最后再看一次有没有过期、这中间有没有锁屏解锁、换会话、换登录
            if (Environment.TickCount64 > expires) return Denied("这次 Ctrl+Alt+Del 已经过时了，没有按，请再按一次");
            if (SessionLockNotice.Current(_session) != (lockGeneration, held) || _console.ActiveId() != _session || !LogonMatches(_console.Info(_session).LogonTime))
                return Denied("对方电脑刚锁屏、解锁或换了用户，这次 Ctrl+Alt+Del 没有按，请再按一次");
            if (SessionLauncher.CurrentUserOnly)
            {
                if (_dryInputPath is null || !SessionWorker.TestSeamsAllowed()) return Denied("开发模式没有设置测试输入文件");
                File.AppendAllText(_dryInputPath, """{"t":"sas"}""" + Environment.NewLine);
                AgentLog.Info("Ctrl+Alt+Del（开发模式，没有真发）");
            }
            else SasPolicy.SendSAS(false);
        }
        SessionAudit.Write($"{AuditFields.Controller(Request.ControllerName)} 远程按了 Ctrl+Alt+Del（远程 {Id}）");
        return new JsonObject { ["ok"] = true };
    }
}
