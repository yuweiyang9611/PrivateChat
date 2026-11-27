using System.Text.Json.Nodes;
using PrivateChat.Agent.Platform;
using PrivateChat.Agent.Session;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent.Service;

internal sealed partial class WorkerSessionHost
{
    private readonly SasThrottle _sas = new();
    private string? _dryInputPath;
    private long _lastSasId;

    internal static bool SasAvailable()
    {
        if (SessionLauncher.CurrentUserOnly) return SessionWorker.TestSeamsAllowed();
        try { return SasPolicy.AllowsServices(SasPolicy.Read()); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return false; }
    }

    /// <summary>
    /// 工作进程请服务按 Ctrl+Alt+Del。服务按自己手里的上限再核一遍：控制模式、这次远程能在 UAC 上操作、请求没过期（expires，工作进程那边
    /// 等不到回音也不会再按下去）、比上一次新（id）、按的时候的桌面状态就是最后报的那次（desktop，换了界面就不按）、没暂停、控制台就是工作进程所在的
    /// 会话而且是 Active；会话锁着（或者服务收到了锁定通知还没确认解锁）时，要这次远程也能操作锁屏才行（锁屏要先按 Ctrl+Alt+Del 的电脑）。
    /// 然后以服务自己的身份发（SendSAS 发给现在的控制台），开发模式只写一行到键鼠日志。
    /// </summary>
    private JsonObject SendSecureAttention(JsonObject? message)
    {
        static JsonObject Denied(string reason) => new() { ["ok"] = false, ["reason"] = reason };
        lock (_authority)
        {
            if (_finished.Task.IsCompleted || _cts.IsCancellationRequested || _suspended || !SecureAttention.Granted(Request, _grant))
                return Denied("这次远程不允许按 Ctrl+Alt+Del");
            var now = Environment.TickCount64;
            if (message?["id"]?.GetValue<long>() is not { } id || id <= _lastSasId || message["expires"]?.GetValue<long>() is not { } expires || now > expires)
                return Denied("这次 Ctrl+Alt+Del 已经过时了，没有按，请再按一次");
            _lastSasId = id;
            if (message["desktop"]?.GetValue<int>() != _desktopSequence)
                return Denied("对方电脑的界面刚换了，这次 Ctrl+Alt+Del 没有按，请再按一次");
            var info = _console.Info(_session);
            var unlocked = info.Lock == ConsoleSession.LockState.Unlocked && !SessionLockNotice.IsHeld(_session);
            var lockAllowed = DesktopPolicy.Decide(RemoteDesktopKind.LockScreen, Request.Mode, Request.Consent, _grant).Operate;
            if (!SecureAttention.ConsoleAllows(_session, _console.ActiveId(), info.ConnectState == ConsoleOwnership.Active,
                    unlocked || lockAllowed, SasAvailable()))
                return Denied("这台电脑当前的会话或策略不允许远程按 Ctrl+Alt+Del");
            if (!_sas.TryTake(now)) return Denied("请稍等两秒再按 Ctrl+Alt+Del");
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
