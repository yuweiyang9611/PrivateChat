using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using PrivateChat.Agent;
using PrivateChat.Agent.Telemetry;

namespace PrivateChat.Api.Tests;

/// <summary>
/// 被控端连 /hubs/agent 用哪些传输方式（<see cref="HubTransportPolicy"/>）：默认只用 WebSocket、不协商；
/// 只有 WebSocket 被明确拒绝（收到了不是 101 的 HTTP 回应，401 / 403 / 404 / 3xx 除外）下一次才放开 SSE / 长轮询，超时、断网不放开。
/// 异常的形状照被控端实际抛的：ConnectHubSocketAsync 把"收到了状态码"的 WebSocketException 包成 WebSocketRefusedException；
/// 先协商的那种连接里，SignalR 把每种传输方式的失败包成 TransportFailedException、合起来抛 AggregateException（这里用普通 Exception 代替）。
/// </summary>
public class HubTransportPolicyTests
{
    private static WebSocketRefusedException Refused(HttpStatusCode status)
        => new(status, new WebSocketException(WebSocketError.NotAWebSocket, $"The server returned status code '{(int)status}' when status code '101' was expected."));

    private static WebSocketException TimedOut()
        => new(WebSocketError.Faulted, "Unable to connect to the remote server",
            new HttpRequestException(HttpRequestError.ConnectionError, "A connection attempt failed", new SocketException((int)SocketError.TimedOut)));

    /// <summary>SignalR 协商之后挨个试传输方式都失败时抛的形状。</summary>
    private static AggregateException AllTransportsFailed(Exception webSockets, params Exception[] others)
        => new("Unable to connect to the server with any of the available transports.",
            [new Exception("WebSockets failed: " + webSockets.Message, webSockets), .. others.Select(o => new Exception("other transport failed", o))]);

    [Fact]
    public void Starts_with_websockets_only()
    {
        Assert.False(new HubTransportPolicy().AllowFallback);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.MethodNotAllowed)]
    [InlineData(HttpStatusCode.UpgradeRequired)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.NotImplemented)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData((HttpStatusCode)520)]
    [InlineData(HttpStatusCode.OK)] // 代理把升级请求当普通请求回了一页
    public void A_refused_websocket_allows_fallback_for_the_next_attempt(HttpStatusCode status)
    {
        var policy = new HubTransportPolicy();
        policy.Observe(Refused(status));
        Assert.True(policy.AllowFallback);
        Assert.True(HubTransportPolicy.IsRefusal(status));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)] // 令牌被吊销：外层回到设备码登记
    [InlineData(HttpStatusCode.Forbidden)] // Access 门禁不认服务令牌
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Found)] // 被拦去登录页
    [InlineData(HttpStatusCode.TemporaryRedirect)]
    [InlineData(HttpStatusCode.SwitchingProtocols)]
    [InlineData((HttpStatusCode)0)]
    [InlineData((HttpStatusCode)600)]
    public void Auth_and_address_problems_do_not_allow_fallback(HttpStatusCode status)
    {
        var policy = new HubTransportPolicy();
        policy.Observe(Refused(status));
        Assert.False(policy.AllowFallback);
        Assert.False(HubTransportPolicy.IsRefusal(status));
    }

    [Fact]
    public void Timeouts_and_network_errors_keep_websockets_only()
    {
        var policy = new HubTransportPolicy();
        foreach (var failure in new Exception[]
        {
            TimedOut(),
            new WebSocketException(WebSocketError.ConnectionClosedPrematurely),
            new OperationCanceledException("The operation was canceled."),
            new TimeoutException("Server timeout (90000.00ms) elapsed without receiving a message from the server."),
            new HttpRequestException(HttpRequestError.SecureConnectionError, "The SSL connection could not be established"),
            // 代理的 CONNECT 被拒：换 SSE / 长轮询也一样要过这个代理
            new WebSocketException(WebSocketError.Faulted, "Unable to connect to the remote server",
                new HttpRequestException(HttpRequestError.ProxyTunnelError, "The proxy tunnel request to proxy 'http://proxy:8080/' failed with status code '502'.")),
            // 协商请求本身被拒（先协商的那种连接）：说明不了 WebSocket 能不能用
            new HttpRequestException("Response status code does not indicate success: 502 (Bad Gateway).", null, HttpStatusCode.BadGateway),
        })
        {
            policy.Observe(Refused(HttpStatusCode.BadGateway));
            Assert.True(policy.AllowFallback);
            policy.Observe(failure);
            Assert.False(policy.AllowFallback);
        }
    }

    [Fact]
    public void Fallback_is_only_for_the_next_attempt()
    {
        var policy = new HubTransportPolicy();
        policy.Observe(Refused(HttpStatusCode.BadGateway));
        Assert.True(policy.AllowFallback);
        // 放开的那次连上了、之后断了（正常关闭没有异常）：又只用 WebSocket
        policy.Observe(null);
        Assert.False(policy.AllowFallback);
        policy.Observe(Refused(HttpStatusCode.ServiceUnavailable));
        policy.Observe(new WebSocketException(WebSocketError.ConnectionClosedPrematurely));
        Assert.False(policy.AllowFallback);
    }

    [Fact]
    public void Looks_into_every_transport_failure_of_a_negotiated_attempt()
    {
        var policy = new HubTransportPolicy();
        // WebSocket 又被拒、SSE 超时：下一次接着放开
        policy.Observe(AllTransportsFailed(Refused(HttpStatusCode.MethodNotAllowed), TimedOut()));
        Assert.True(policy.AllowFallback);
        // WebSocket 这次是超时（之前那次拒绝是一时的）、SSE 回了 502：回到只用 WebSocket
        policy.Observe(AllTransportsFailed(TimedOut(), new HttpRequestException("Response status code does not indicate success: 502 (Bad Gateway).", null, HttpStatusCode.BadGateway)));
        Assert.False(policy.AllowFallback);
        // 包在里层的也认得出
        Assert.True(HubTransportPolicy.WebSocketRefused(new InvalidOperationException("outer", AllTransportsFailed(Refused(HttpStatusCode.BadRequest)))));
    }

    [Fact]
    public void Refused_websocket_keeps_the_shape_the_rest_of_the_agent_relies_on()
    {
        // 401：和以前协商被拒一个形状，AgentService 据此回到设备码登记；包在里层、AggregateException 里也认得出
        Exception unauthorized = Refused(HttpStatusCode.Unauthorized);
        Assert.True(unauthorized is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized });
        Assert.True(HubTransportPolicy.Unauthorized(unauthorized));
        Assert.True(HubTransportPolicy.Unauthorized(new HttpRequestException("Response status code does not indicate success: 401 (Unauthorized).", null, HttpStatusCode.Unauthorized)));
        Assert.True(HubTransportPolicy.Unauthorized(new InvalidOperationException("outer", AllTransportsFailed(unauthorized))));
        Assert.False(HubTransportPolicy.Unauthorized(Refused(HttpStatusCode.Forbidden)));
        Assert.False(HubTransportPolicy.Unauthorized(TimedOut()));

        // 连接记录：卡在 websocket 这一步，原因按状态码归类
        var log = ConnectionClassifier.Classify(Refused(HttpStatusCode.BadGateway));
        Assert.Equal("websocket", log.Stage);
        Assert.Equal("http5xx", log.Error);
        Assert.Equal("502", log.Code);
        Assert.Equal("http401", ConnectionClassifier.Classify(unauthorized).Error);

        // 连不上的说明：和 REST 被拒一样说
        var server = new Uri("https://chat.example.com/");
        Assert.Equal("服务器暂时不可用（503）", ConnectionDiagnosis.Describe(Refused(HttpStatusCode.ServiceUnavailable), server, proxy: "").Summary);
        Assert.Equal("服务器不认这台电脑的通行令牌", ConnectionDiagnosis.Describe(Refused(HttpStatusCode.Forbidden), server, proxy: "").Summary);
        Assert.Equal("服务器把请求转去了登录页", ConnectionDiagnosis.Describe(Refused(HttpStatusCode.Found), server, proxy: "").Summary);
    }
}
