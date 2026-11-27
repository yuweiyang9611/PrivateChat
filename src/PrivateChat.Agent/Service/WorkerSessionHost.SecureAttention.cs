using System.Text.Json.Nodes;
using PrivateChat.Agent.Platform;
using PrivateChat.Agent.Session;

namespace PrivateChat.Agent.Service;

internal sealed partial class WorkerSessionHost
{
    private readonly SasThrottle _sas = new();
    private string? _dryInputPath;

    internal static bool SasAvailable()
    {
        if (SessionLauncher.CurrentUserOnly) return SessionWorker.TestSeamsAllowed();
        try { return SasPolicy.AllowsServices(SasPolicy.Read()); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { return false; }
    }

    private JsonObject SendSecureAttention()
    {
        static JsonObject Denied(string reason) => new() { ["ok"] = false, ["reason"] = reason };
        lock (_authority)
        {
            if (_finished.Task.IsCompleted || _cts.IsCancellationRequested || !SecureAttention.Granted(Request, _grant))
                return Denied("这次远程不允许按 Ctrl+Alt+Del");
            var now = Environment.TickCount64;
            var info = ConsoleSession.Info(_session);
            if (!SecureAttention.ConsoleAllows(_session, ConsoleSession.ActiveId(), info.ConnectState == ConsoleOwnership.Active,
                    info.Lock == ConsoleSession.LockState.Unlocked && now >= SessionLockNotice.Deadline(_session), SasAvailable()))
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
