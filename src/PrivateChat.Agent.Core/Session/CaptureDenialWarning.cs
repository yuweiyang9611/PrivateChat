namespace PrivateChat.Agent.Session;

internal readonly record struct CaptureDenialAction(bool Warn, int RetryAttempt, int DelaySeconds)
{
    public bool Retry => RetryAttempt > 0;
}

/// <summary>普通桌面连续被拒时按 10、30、60 秒退避重试。断线或恢复会重置退避，遥测提醒整场只报一次。</summary>
internal sealed class CaptureDenialWarning
{
    private long? _since;
    private long _lastRetry;
    private int _attempt;
    private bool _reported;

    public void ResetInterval()
    {
        _since = null;
        _lastRetry = 0;
        _attempt = 0;
    }

    public bool Due(bool deniedWhileUnlocked, long now) => Observe(deniedWhileUnlocked, now).Warn;

    public CaptureDenialAction Observe(bool deniedWhileUnlocked, long now)
    {
        if (!deniedWhileUnlocked)
        {
            ResetInterval();
            return default;
        }
        _since ??= now;
        var delay = _attempt switch { 0 => 10, 1 => 30, _ => 60 };
        var waitStarted = _attempt == 0 ? _since.Value : _lastRetry;
        if (now - waitStarted < delay * 1000) return default;
        _lastRetry = now;
        var warn = !_reported;
        _reported = true;
        return new(warn, ++_attempt, delay);
    }
}
