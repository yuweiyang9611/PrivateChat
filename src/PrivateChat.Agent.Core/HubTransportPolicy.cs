using System.Net;

namespace PrivateChat.Agent;

/// <summary>
/// 连 WebSocket 时收到了 HTTP 回应、但不是 101（升级成功）：服务器、或者中间的代理明确拒绝了这次 WebSocket。
/// 是 HttpRequestException、带着状态码：401 和以前 SignalR 协商被拒时一个形状（外层照旧认得出令牌被吊销了），
/// 连接记录、连不上的说明也按状态码归类。
/// </summary>
public sealed class WebSocketRefusedException(HttpStatusCode status, Exception? inner)
    : HttpRequestException($"WebSocket 连接被拒绝：服务器（或中间的代理）回了 {(int)status}，不是 101", inner, status);

/// <summary>
/// 被控端连 /hubs/agent 用哪些传输方式（SignalR）。
///
/// 默认只用 WebSocket，而且不先协商（SkipNegotiation：每次连接少一个 HTTPS 请求）。以前什么都允许：弱网上 WebSocket 连接超时
/// （SYN 丢了，约 21 秒）SignalR 就退到 Server-Sent Events / 长轮询，它们要建更多的新连接，在那种网络上更不稳（2026-12 用户定的：超时不退）。
///
/// 只有上一次连接里 WebSocket 被明确拒绝了（<see cref="WebSocketRefusedException"/>，状态码见 <see cref="IsRefusal"/>，
/// 比如网络里的代理不转发 WebSocket、回了 400 / 405 / 502），下一次才放开 SSE / 长轮询（先协商，WebSocket 仍然排第一个试）。
/// 超时、断网、TLS 出错、代理的 CONNECT 被拒（换 SSE 也一样过不去）都接着只试 WebSocket，按原来的重试间隔。
///
/// 每次连接（第一次连、SignalR 自动重连的每一次）前都按"上一次的结果"定，所以放开只管一次：放开的那次连上了、之后又断了，
/// 断开的原因不是"被拒绝"，下一次就又只用 WebSocket。在一直拒绝 WebSocket 的网络里，每次重连多一次很快就被拒的尝试，
/// 换来的是弱网上不会因为一次 502（比如服务器正在重启）就一直留在允许退回的状态。
/// </summary>
public sealed class HubTransportPolicy
{
    private volatile bool _allowFallback;

    /// <summary>下一次连接可以退到 SSE / 长轮询（要先协商）；false 是只用 WebSocket、不协商。</summary>
    public bool AllowFallback => _allowFallback;

    /// <summary>一次连接失败了，或者连着的断了（null：正常关闭）：记下来，决定下一次。</summary>
    public void Observe(Exception? failure) => _allowFallback = failure is not null && WebSocketRefused(failure);

    /// <summary>
    /// 这次失败里 WebSocket 是不是被明确拒绝了。里层、AggregateException 里的每一个都看
    /// （协商之后挨个试传输方式时，SignalR 把每种方式的失败包成一个 TransportFailedException、合起来抛 AggregateException）。
    /// 协商请求本身被拒（HttpRequestException 带状态码）不算：那说明不了 WebSocket 能不能用。
    /// </summary>
    public static bool WebSocketRefused(Exception failure) => Any(failure, e => e is WebSocketRefusedException { StatusCode: var status } && IsRefusal(status), 0);

    /// <summary>
    /// 服务器回了 401（设备令牌无效 / 被吊销）：协商被拒，或者不协商时 WebSocket 握手被拒。外层据此回到设备码登记。
    /// 里层、AggregateException 里的也认：别指望 SignalR 每个版本都把异常原样抛出来。
    /// </summary>
    public static bool Unauthorized(Exception failure) => Any(failure, e => e is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized }, 0);

    /// <summary>
    /// 这个状态码算不算"明确拒绝了 WebSocket"：收到了回应（2xx–5xx），但不是 101。不算的：
    /// 401 / 403（令牌、门禁的问题：外层按令牌被吊销 / 配置串失效处理）、404（地址不对、设备不存在）、
    /// 3xx（被拦去了登录页：缺通行令牌，换传输方式也一样被拦）。
    /// </summary>
    public static bool IsRefusal(HttpStatusCode? status)
    {
        if (status is not { } value) return false;
        var code = (int)value;
        if (code is < 200 or >= 600 or (>= 300 and < 400)) return false;
        return value is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound);
    }

    private static bool Any(Exception? e, Func<Exception, bool> match, int depth)
    {
        if (e is null || depth > 12) return false;
        if (match(e)) return true;
        if (e is AggregateException aggregate) return aggregate.InnerExceptions.Any(inner => Any(inner, match, depth + 1));
        return Any(e.InnerException, match, depth + 1);
    }
}
