namespace PrivateChat.Agent;

/// <summary>
/// 共用连接池（AgentTransport.SharedClient）前面的一层：请求很快就以连接错误失败（没有 HTTP 状态码、1 秒内），多半是拿到了
/// 池子里一条对方已经关掉的空闲连接（服务器 / 代理 / 运营商的 NAT 空闲一阵就关，自带 TLS 那条路 .NET 不一定察觉得到），
/// 换一条新连接再发一次。只重试一次；慢的失败（比如建连接 21 秒超时、读到一半断网）不重试，免得把等待时间翻倍。
/// 能重发的前提是请求正文可以再读一遍：我们的请求正文都是 JsonContent（每次发送时重新序列化）或没有正文。
/// 2026-12-05 加：0.8.21 改成共用连接以后，测试入口（空闲 5 秒就关连接）后面的第一个同意应答直接失败了。
/// </summary>
public sealed class StaleConnectionRetryHandler(HttpMessageHandler inner, Func<long>? clock = null) : DelegatingHandler(inner)
{
    /// <summary>失败得这么快才当作"拿到了一条已经关掉的连接"（毫秒）。</summary>
    public const int QuickFailureMs = 1000;

    private readonly Func<long> _clock = clock ?? (() => Environment.TickCount64);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var started = _clock();
        try
        {
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (!cancellationToken.IsCancellationRequested && ShouldRetry(ex, _clock() - started, request))
        {
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>没有 HTTP 状态码（服务器没回应）、是连接层的错误、失败得很快、正文能重发：重试一次。</summary>
    public static bool ShouldRetry(HttpRequestException ex, long elapsedMs, HttpRequestMessage request)
        => ex.StatusCode is null && elapsedMs < QuickFailureMs
            && ex.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.ResponseEnded or HttpRequestError.Unknown
            && request.Content is null or System.Net.Http.Json.JsonContent;
}
