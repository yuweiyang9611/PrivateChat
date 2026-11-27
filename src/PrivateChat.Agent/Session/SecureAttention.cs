using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent.Session;

internal static class SecureAttention
{
    /// <summary>
    /// 能远程按 Ctrl+Alt+Del：控制模式、这台电脑的策略允许服务按，而且这次远程在 UAC 和锁屏上都能操作（Ctrl+Alt+Del 出来的界面是 Winlogon 上的
    /// LogonUI，认不出是不是 UAC 提示：只给本来就能看锁屏的远程，也就是 PIN、免同意名单、档位 3 的）。
    /// </summary>
    internal static bool Granted(AgentSessionRequest request, SecureDesktopGrant grant) =>
        grant.CanSendSas && request.Mode == RemoteSessionMode.Control
        && DesktopPolicy.Decide(RemoteDesktopKind.SecurePrompt, request.Mode, request.Consent, grant).Operate
        && DesktopPolicy.Decide(RemoteDesktopKind.LockScreen, request.Mode, request.Consent, grant).Operate;

    internal static bool ConsoleAllows(uint worker, uint console, bool active, bool unlocked, bool policy) =>
        policy && worker != ConsoleOwnership.NoSession && worker == console && active && unlocked;
}

// 调用方在各自的授权锁内使用。工作进程和服务分别计时。
internal sealed class SasThrottle
{
    internal const int IntervalMs = 2000;
    private long? _last;

    internal bool TryTake(long now)
    {
        if (_last is { } last && now - last < IntervalMs) return false;
        _last = now;
        return true;
    }
}
