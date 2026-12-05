namespace PrivateChat.Api.Features.Remote;

/// <summary>
/// 被控端的两条长连接等多久才算断。2026-12 在一台家里的电脑上抓包：到 Cloudflare 的下行丢两成、往返 230 毫秒，还会整段断 20 秒到 3 分钟；
/// 用户定的是熬过 90 秒以内的断网。被控端那边对应地放宽了：TCP 重传 90 秒（TCP_MAXRT）、SignalR 的 ServerTimeout 90 秒。
/// 网页的连接（/hubs/chat、/ws/remote/{会话}/controller）不变：手机掉线、笔记本合盖要尽快发现。
///
/// 代价：被控电脑真的没了（断电、拔网线）时，服务器要多等一会儿才发现——/hubs/agent 最多 90 秒才显示离线（以前 30 秒）；
/// 远程进行中时数据通道最多 90 秒才算断开，之后再过 <see cref="RemoteService.AgentAbsentTimeout"/> 会话才结束。
/// 被控端网通了重连上来时，新连接会顶掉旧的（AgentRegistry、RemoteRelay 都是这样），不用等旧的超时。
/// </summary>
public static class AgentKeepAlive
{
    /// <summary>WebSocket 多久发一次 Ping（Cloudflare 约 100 秒空闲就断）。</summary>
    public static readonly TimeSpan PingInterval = TimeSpan.FromSeconds(15);

    /// <summary>被控端：/hubs/agent 的 ClientTimeoutInterval、两条 WebSocket 等 Pong 的时间。</summary>
    public static readonly TimeSpan AgentTimeout = TimeSpan.FromSeconds(90);

    /// <summary>网页：等 Pong 的时间（/hubs/chat 的 ClientTimeoutInterval 用 SignalR 默认的 30 秒）。</summary>
    public static readonly TimeSpan BrowserTimeout = TimeSpan.FromSeconds(30);

    /// <summary>被控端的两条 WebSocket：/hubs/agent（控制面，含 negotiate 等子路径）、/ws/remote/{会话}/agent（数据面）。</summary>
    public static bool IsAgentPath(PathString path)
    {
        if (path.StartsWithSegments("/hubs/agent")) return true;
        if (!path.StartsWithSegments("/ws/remote", out var rest) || rest.Value is not { } tail) return false;
        // 角色是区分大小写比的（RemoteRelayController 只认小写的 agent），这里也一样
        var parts = tail.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts is [_, "agent"];
    }

    /// <summary>这条请求升级成 WebSocket 时用的保活设置。</summary>
    public static WebSocketOptions WebSocketOptionsFor(bool agent) => new()
    {
        KeepAliveInterval = PingInterval,
        KeepAliveTimeout = agent ? AgentTimeout : BrowserTimeout,
    };
}
