using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent.Realtime;

/// <summary>
/// 同一控制端的一轮接通中，若普通 ICE 检查超时，允许下一次明确使用已配置的 TURN 一次。
/// 2026-12-05 起记住"直连不通、只走 TURN 才接通"：弱网上的电脑（直连 Cloudflare 的 UDP 走不通）以前每次接通、
/// 每次断了重连都先白等 6 秒直连超时再改走 TURN，接通一次要 13 秒左右。现在这次会话里只走 TURN 接通过、或者服务器按上次远程的遥测
/// 提示（<see cref="RemoteRealtimeInfo.PreferRelay"/>），就先只走 TURN；先走 TURN 也超时了，再试一次直连。
/// </summary>
internal sealed class PublisherIceRetry
{
    private enum RetryState { Normal, RelayNext, RelayTried, RelayFirst, DirectNext }
    private RetryState _state;
    private bool _relayWorked;

    /// <summary>一轮接通结束（停了快速线路、换了控制端）：从头来。记着的"只走 TURN 才接通"不清。</summary>
    public void Reset() => _state = RetryState.Normal;

    /// <summary>接通了：记住这次是不是只走 TURN 接通的，之后断了重连按它先试。</summary>
    public void Connected(bool relayOnly)
    {
        _relayWorked = relayOnly;
        _state = RetryState.Normal;
    }

    /// <summary>这次只走 TURN 吗。preferRelay：服务器按这台电脑上次远程的遥测提示的（上次直连不通、只走 TURN 才接通）。</summary>
    public bool TakeRelayOnly(IReadOnlyList<RemoteIceServer> servers, bool preferRelay = false)
    {
        var hasTurn = HasTurn(servers);
        // 上一次先走 TURN，没接通也不是 ICE 超时（比如发布出错）：照常从头判断
        if (_state == RetryState.RelayFirst) _state = RetryState.Normal;
        switch (_state)
        {
            case RetryState.RelayNext:
                _state = hasTurn ? RetryState.RelayTried : RetryState.Normal;
                return hasTurn;
            case RetryState.DirectNext:
                // 先走 TURN 超时了：直连再试一次，之后这一轮不再来回换
                _state = RetryState.RelayTried;
                return false;
            case RetryState.Normal when hasTurn && (_relayWorked || preferRelay):
                _state = RetryState.RelayFirst;
                return true;
            default:
                return false;
        }
    }

    public void IceTimedOut(IReadOnlyList<RemoteIceServer> servers)
    {
        if (_state == RetryState.Normal && HasTurn(servers)) _state = RetryState.RelayNext;
        else if (_state == RetryState.RelayFirst) _state = RetryState.DirectNext;
    }

    /// <summary>直连尝试时不必等慢的 TURN 收集满 1.5 秒；ICE 超时改走仅 TURN 重试时再给足收集时间。</summary>
    internal const int DirectGatherTimeoutMs = 800;
    internal const int RelayGatherTimeoutMs = 1500;
    internal const int DirectGatherWaitMs = 1000;
    internal const int RelayGatherWaitMs = 5000;
    /// <summary>有 TURN 兜底时给首次直连 6 秒完成跨境 ICE / DTLS 握手。没有 TURN 或仅 TURN 重试时给足 8 秒。</summary>
    internal static readonly TimeSpan DirectConnectTimeout = TimeSpan.FromSeconds(6);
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
