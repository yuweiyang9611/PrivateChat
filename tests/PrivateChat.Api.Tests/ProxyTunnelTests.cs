using System.Net;
using System.Net.Sockets;
using System.Text;
using PrivateChat.Agent;

namespace PrivateChat.Api.Tests;

/// <summary>
/// 被控端自带 TLS 经系统代理 CONNECT（<see cref="ProxyTunnel"/>）：代理要登录时的几步。
/// 对面是测试里按剧本回话的假代理，登录用假的握手（真的 NTLM 要 Windows：在 remote.cjs --agent-tls13 --proxy-ntlm 里验）。
/// </summary>
public class ProxyTunnelTests
{
    private const string Target = "server.example:443";

    [Fact]
    public async Task Open_proxy_tunnels_without_login_and_the_stream_carries_data()
    {
        await using var proxy = new ScriptedProxy(_ => Reply.Ok());
        await using var stream = await OpenAsync(proxy, Fake.Factory());
        await stream.WriteAsync("hello"u8.ToArray());
        Assert.Equal("hello", await proxy.EchoedAsync(5));
        Assert.Equal([null], proxy.Authorizations);
        Assert.Equal(1, proxy.Connections);
    }

    [Fact]
    public async Task Ntlm_three_steps_stay_on_one_connection_and_skip_the_407_bodies()
    {
        await using var proxy = new ScriptedProxy(auth => auth switch
        {
            null => Reply.Login("Proxy-Authenticate: Negotiate\r\nProxy-Authenticate: NTLM", body: "<html>login</html>"),
            "NTLM type1" => Reply.Login("Proxy-Authenticate: NTLM challenge-1", body: "again"),
            "NTLM type3:challenge-1" => Reply.Ok(),
            _ => Reply.Status(403),
        });
        // Negotiate 这台电脑做不了（比如不在域里又不让退 NTLM）：换 NTLM
        await using var stream = await OpenAsync(proxy, Fake.Factory(negotiateWorks: false));
        Assert.Equal([null, "NTLM type1", "NTLM type3:challenge-1"], proxy.Authorizations);
        Assert.Equal(1, proxy.Connections);
    }

    [Fact]
    public async Task Proxy_that_closes_after_407_gets_a_new_connection_and_the_handshake_restarts()
    {
        var closedOnce = false;
        await using var proxy = new ScriptedProxy(auth =>
        {
            if (auth is null) return Reply.Login("Proxy-Authenticate: NTLM", close: true);
            if (auth == "NTLM type1" && !closedOnce)
            {
                closedOnce = true;
                return Reply.Login("Proxy-Authenticate: NTLM challenge-1", chunked: true); // 正文是分块的：读不完，连接不能再用
            }
            if (auth == "NTLM type1") return Reply.Login("Proxy-Authenticate: NTLM challenge-2");
            return auth == "NTLM type3:challenge-2" ? Reply.Ok() : Reply.Status(403);
        });
        await using var stream = await OpenAsync(proxy, Fake.Factory());
        Assert.Equal([null, "NTLM type1", "NTLM type1", "NTLM type3:challenge-2"], proxy.Authorizations);
        Assert.Equal(3, proxy.Connections);
    }

    [Fact]
    public async Task Kerberos_style_single_step_is_enough()
    {
        await using var proxy = new ScriptedProxy(auth => auth switch
        {
            null => Reply.Login("Proxy-Authenticate: Negotiate, NTLM"),
            "Negotiate kerberos" => Reply.Ok(),
            _ => Reply.Status(403),
        });
        await using var stream = await OpenAsync(proxy, Fake.Factory());
        Assert.Equal([null, "Negotiate kerberos"], proxy.Authorizations);
    }

    [Fact]
    public async Task Password_only_proxy_and_rejected_identity_are_explained_not_retried_forever()
    {
        await using (var basic = new ScriptedProxy(_ => Reply.Login("Proxy-Authenticate: Basic realm=\"office, 3F\"")))
        {
            var ex = await Assert.ThrowsAsync<ProxyLoginException>(() => OpenAsync(basic, Fake.Factory()));
            Assert.Contains("用户名和密码", ex.Message);
            Assert.Equal(HttpStatusCode.ProxyAuthenticationRequired, ex.StatusCode);
            Assert.Equal(HttpRequestError.ProxyTunnelError, ex.HttpRequestError);
            Assert.Equal([null], basic.Authorizations);
        }
        // 两种都试了、代理都只回一个光秃秃的方式名（身份没被认）
        await using (var rejecting = new ScriptedProxy(_ => Reply.Login("Proxy-Authenticate: Negotiate\r\nProxy-Authenticate: NTLM")))
        {
            var ex = await Assert.ThrowsAsync<ProxyLoginException>(() => OpenAsync(rejecting, Fake.Factory()));
            Assert.Contains("没有认这台电脑的 Windows 身份", ex.Message);
            Assert.Equal([null, "Negotiate kerberos", "NTLM type1"], rejecting.Authorizations);
        }
        // 别的拒绝照旧是"代理拒绝了连接"
        await using (var forbidden = new ScriptedProxy(_ => Reply.Status(403)))
        {
            var ex = await Assert.ThrowsAsync<HttpRequestException>(() => OpenAsync(forbidden, Fake.Factory()));
            Assert.IsNotType<ProxyLoginException>(ex);
            Assert.Contains("403", ex.Message);
        }
    }

    [Fact]
    public async Task Windows_refusing_to_sign_in_is_reported_with_its_reason_and_without_the_challenge_token()
    {
        // 用微软账户 + PIN 登录的 Windows：NTLM 拿不出凭据（UnknownCredentials），连第一步都发不出去
        await using var proxy = new ScriptedProxy(_ => Reply.Login("Proxy-Authenticate: NTLM TlRMTVNTUAACAAAAchallenge"));
        var ex = await Assert.ThrowsAsync<ProxyLoginException>(() => OpenAsync(proxy, (scheme, _) => new Fake(scheme, works: false)));
        Assert.Contains("NTLM：UnknownCredentials", ex.Message);
        Assert.DoesNotContain("TlRM", ex.Message);
        Assert.Equal("NTLM", ex.Schemes);
        Assert.Equal([null], proxy.Authorizations);
    }

    [Fact]
    public void Diagnosis_finds_the_proxy_login_inside_the_wrapping_connection_error()
    {
        // 自带 TLS 在 ConnectCallback 里抛的，.NET 会再包一层"连接出错"
        var wrapped = new HttpRequestException(HttpRequestError.ConnectionError, "系统代理 … (localhost:80)",
            new ProxyLoginException("系统代理 http://10.0.0.1:3128/ 要登录，这台电脑用 Windows 身份登录没有成功（NTLM：UnknownCredentials）", "NTLM"));
        var problem = ConnectionDiagnosis.Describe(wrapped, new Uri("https://chat.example"), proxy: "http://10.0.0.1:3128");
        Assert.Equal("系统代理要求登录", problem.Summary);
        Assert.Contains("Windows 登录身份", problem.Advice);
        Assert.Contains("UnknownCredentials", problem.Technical);
        // 别的代理拒绝被包着也认得出来
        var refused = new HttpRequestException(HttpRequestError.ConnectionError, "x",
            new HttpRequestException(HttpRequestError.ProxyTunnelError, "系统代理 http://10.0.0.1:3128/ 拒绝了连接：HTTP/1.1 403 Forbidden"));
        Assert.Equal("系统代理没有放行", ConnectionDiagnosis.Describe(refused, new Uri("https://chat.example"), proxy: "http://10.0.0.1:3128").Summary);
    }

    [Theory]
    [InlineData("Negotiate, NTLM", new[] { "Negotiate", "NTLM" })]
    [InlineData("Basic realm=\"a, b\", NTLM", new[] { "Basic", "NTLM" })]
    [InlineData("Digest realm=\"x\", qop=\"auth\", nonce=\"abc\"", new[] { "Digest" })]
    [InlineData("NTLM TlRMTVNTUAACAAAA", new[] { "NTLM" })]
    public void Proxy_authenticate_lists_are_split_into_schemes(string header, string[] expected)
        => Assert.Equal(expected, ProxyTunnel.Schemes(header));

    [Fact]
    public void Diagnosis_says_the_proxy_wants_a_login()
    {
        var server = new Uri("https://chat.example");
        var basic = ConnectionDiagnosis.Describe(new ProxyLoginException("系统代理 http://10.0.0.1:3128/ 要用户名和密码登录（Basic），程序没法替你自动登录", "Basic"),
            server, proxy: "http://10.0.0.1:3128");
        Assert.Equal("系统代理要求登录", basic.Summary);
        Assert.Contains("用户名和密码", basic.Advice);
        // 系统 TLS 那条：.NET 自己的"隧道请求失败，状态码 407"
        var system = ConnectionDiagnosis.Describe(new HttpRequestException(HttpRequestError.ProxyTunnelError,
            "The proxy tunnel request to proxy 'http://10.0.0.1:3128/' failed with status code '407'."), server, proxy: "http://10.0.0.1:3128");
        Assert.Equal("系统代理要求登录", system.Summary);
        Assert.Contains("Windows 登录身份", system.Advice);
    }

    private static Task<Stream> OpenAsync(ScriptedProxy proxy, ProxyTunnel.AuthenticatorFactory factory)
        => ProxyTunnel.OpenAsync(async ct =>
        {
            var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, proxy.Port, ct);
            return tcp.GetStream();
        }, new Uri($"http://127.0.0.1:{proxy.Port}/"), Target, factory, new CancellationTokenSource(TimeSpan.FromSeconds(20)).Token);

    /// <summary>假的握手：Negotiate 一步（"kerberos"）；NTLM 两步（type1，再按挑战给 type3）。</summary>
    private sealed class Fake(string scheme, bool works) : ProxyTunnel.IAuthenticator
    {
        public static ProxyTunnel.AuthenticatorFactory Factory(bool negotiateWorks = true)
            => (scheme, _) => new Fake(scheme, scheme != "Negotiate" || negotiateWorks);

        public string? Next(string? challenge) => !works ? null
            : scheme == "Negotiate" ? "kerberos"
            : challenge is null ? "type1" : $"type3:{challenge}";

        public string? Problem => works ? null : "UnknownCredentials";

        public void Dispose() { }
    }

    private sealed record Reply(string Head, string Body = "", bool Close = false, bool Chunked = false)
    {
        public static Reply Ok() => new("HTTP/1.1 200 Connection established\r\n\r\n");
        public static Reply Status(int code) => new($"HTTP/1.1 {code} Nope\r\nContent-Length: 0\r\n\r\n", Close: true);
        public static Reply Login(string authenticate, string body = "", bool close = false, bool chunked = false)
            => new($"HTTP/1.1 407 Proxy Authentication Required\r\n{authenticate}\r\n"
                + (chunked ? "Transfer-Encoding: chunked\r\n" : $"Content-Length: {Encoding.ASCII.GetByteCount(body)}\r\n")
                + (close ? "Connection: close\r\n" : "") + "\r\n", chunked ? $"{body.Length:x}\r\n{body}\r\n0\r\n\r\n" : body, close, chunked);
    }

    /// <summary>按剧本回 CONNECT 的假代理：记下每次带的 Proxy-Authorization；放行之后把收到的数据原样留着给测试读。</summary>
    private sealed class ScriptedProxy : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly Func<string?, Reply> _script;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;
        private readonly TaskCompletionSource<NetworkStream> _tunnel = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<TcpClient> _clients = [];

        public List<string?> Authorizations { get; } = [];
        public int Connections;
        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public ScriptedProxy(Func<string?, Reply> script)
        {
            _script = script;
            _listener.Start();
            _loop = Task.Run(AcceptAsync);
        }

        public async Task<string> EchoedAsync(int count)
        {
            var stream = await _tunnel.Task;
            var buffer = new byte[count];
            await stream.ReadExactlyAsync(buffer, _stop.Token);
            return Encoding.ASCII.GetString(buffer);
        }

        private async Task AcceptAsync()
        {
            try
            {
                while (true)
                {
                    var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                    lock (_clients) _clients.Add(client);
                    Interlocked.Increment(ref Connections);
                    _ = Task.Run(() => ServeAsync(client));
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) { }
        }

        private async Task ServeAsync(TcpClient client)
        {
            try
            {
                var stream = client.GetStream();
                while (true)
                {
                    var head = await ReadHeadAsync(stream);
                    if (head is null) return;
                    var auth = head.Split("\r\n").FirstOrDefault(l => l.StartsWith("Proxy-Authorization:", StringComparison.OrdinalIgnoreCase))?[20..].Trim();
                    Reply reply;
                    lock (Authorizations)
                    {
                        Authorizations.Add(auth);
                        reply = _script(auth);
                    }
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(reply.Head + reply.Body), _stop.Token);
                    if (reply.Head.Contains(" 200 "))
                    {
                        _tunnel.TrySetResult(stream);
                        return;
                    }
                    if (reply.Close || reply.Chunked)
                    {
                        client.Close();
                        return;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
        }

        private async Task<string?> ReadHeadAsync(NetworkStream stream)
        {
            var head = new StringBuilder();
            var one = new byte[1];
            while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
            {
                if (await stream.ReadAsync(one, _stop.Token) == 0) return null;
                head.Append((char)one[0]);
            }
            return head.ToString();
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Stop();
            lock (_clients) foreach (var c in _clients) c.Dispose();
            await _loop;
        }
    }
}
