using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent.Realtime;

/// <summary>同一控制端的一轮接通中，若普通 ICE 检查超时，允许下一次明确使用已配置的 TURN 一次。</summary>
internal sealed class PublisherIceRetry
{
    private enum RetryState { Normal, RelayNext, RelayTried }
    private RetryState _state;

    public void Reset() => _state = RetryState.Normal;

    public bool TakeRelayOnly(IReadOnlyList<RemoteIceServer> servers)
    {
        if (_state != RetryState.RelayNext) return false;
        var hasTurn = HasTurn(servers);
        _state = hasTurn ? RetryState.RelayTried : RetryState.Normal;
        return hasTurn;
    }

    public void IceTimedOut(IReadOnlyList<RemoteIceServer> servers)
    {
        if (_state == RetryState.Normal && HasTurn(servers)) _state = RetryState.RelayNext;
    }

    /// <summary>直连尝试时不必等慢的 TURN 收集满 1.5 秒；ICE 超时改走仅 TURN 重试时再给足收集时间。</summary>
    internal const int DirectGatherTimeoutMs = 400;
    internal const int RelayGatherTimeoutMs = 1500;
    internal const int DirectGatherWaitMs = 500;
    internal const int RelayGatherWaitMs = 5000;
    /// <summary>有 TURN 兜底时，首次纯直连尝试 4 秒连不上就尽快切 TURN 重试；没有 TURN 兜底或已在 TURN 重试时给足 8 秒。</summary>
    internal static readonly TimeSpan DirectConnectTimeout = TimeSpan.FromSeconds(4);
    internal static readonly TimeSpan FullConnectTimeout = TimeSpan.FromSeconds(8);

    internal static int GatherTimeoutMs(bool relayOnly) => relayOnly ? RelayGatherTimeoutMs : DirectGatherTimeoutMs;
    internal static int GatherWaitMs(bool relayOnly) => relayOnly ? RelayGatherWaitMs : DirectGatherWaitMs;
    internal static TimeSpan ConnectTimeout(bool relayOnly, IReadOnlyList<RemoteIceServer> servers) =>
        !relayOnly && HasTurn(servers) ? DirectConnectTimeout : FullConnectTimeout;
    /// <summary>首次尝试只带非 TURN（STUN），避免慢 TURN 候选对竞争和抢提名；ICE 超时重试时只带 TURN。</summary>
    internal static bool UseIceUrl(string url, bool relayOnly) => relayOnly ? IsTurn(url) : !IsTurn(url);

    internal static bool HasTurn(IReadOnlyList<RemoteIceServer> servers) => servers.Any(server => server.Urls.Any(IsTurn));

    internal static bool IsTurn(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "turn" or "turns" && uri.AbsolutePath.Length > 0;
}
