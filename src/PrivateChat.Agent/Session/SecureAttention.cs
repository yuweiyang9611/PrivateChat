using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent.Session;

internal static class SecureAttention
{
    internal static bool Granted(AgentSessionRequest request, SecureDesktopGrant grant) =>
        grant.CanSendSas && request.Mode == RemoteSessionMode.Control
        && DesktopPolicy.Decide(RemoteDesktopKind.SecurePrompt, request.Mode, request.Consent, grant).Operate;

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
