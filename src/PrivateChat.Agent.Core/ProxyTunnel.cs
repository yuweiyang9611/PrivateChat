using System.Net;
using System.Net.Security;
using System.Text;

namespace PrivateChat.Agent;

/// <summary>代理要登录、但这台电脑没法替用户登录（只认用户名密码，或者不认这台电脑的 Windows 身份）。</summary>
public sealed class ProxyLoginException(string message, string? schemes) : HttpRequestException(HttpRequestError.ProxyTunnelError, message, null, HttpStatusCode.ProxyAuthenticationRequired)
{
    /// <summary>代理在 407 里报的登录方式（Proxy-Authenticate），给管理员看。</summary>
    public string? Schemes { get; } = schemes;
}

/// <summary>
/// 经 HTTP 代理用 CONNECT 打一条到服务器 TLS 端口的 TCP 通道（程序自带的 TLS 用；系统 TLS 那条由 .NET 自己走代理）。
///
/// 代理要登录（407）时用 Windows 集成登录：代理报了 Negotiate 就先用它（域里是 Kerberos，不在域里 Windows 自己退到 NTLM），
/// 不行再用 NTLM；身份是当前登录 Windows 的用户（装成系统服务时是这台电脑的机器账户），不需要、也不存任何密码——
/// 和浏览器、.NET 自己过代理的做法一样。只认用户名密码（Basic 等）的代理没法自动登录：抛 <see cref="ProxyLoginException"/> 说清楚。
///
/// NTLM 的几步必须在同一条连接上走完：代理回 407 时把它的正文读掉、连接留着接着用；代理把连接关了就重新连，从第一步重来。
/// </summary>
public static class ProxyTunnel
{
    /// <summary>一种登录方式的一次握手：给上一次代理的挑战（第一次是 null），返回这次要发的令牌（Base64）；做不下去返回 null。</summary>
    public interface IAuthenticator : IDisposable
    {
        string? Next(string? challenge);

        /// <summary>做不下去时 Windows 给的原因（比如 UnknownCredentials：这个账户拿不出能用的凭据）。</summary>
        string? Problem { get; }
    }

    /// <summary>按方式名（Negotiate / NTLM）建一次握手；不支持的方式返回 null。</summary>
    public delegate IAuthenticator? AuthenticatorFactory(string scheme, string proxyHost);

    /// <summary>集成登录的方式，按先后试。</summary>
    public static readonly string[] IntegratedSchemes = ["Negotiate", "NTLM"];

    private const int MaxRounds = 8;
    private const int MaxHeadBytes = 16 * 1024;
    private const int MaxBodyBytes = 1024 * 1024;

    /// <summary>Windows 集成登录（.NET 的 NegotiateAuthentication，用当前身份，不带密码）。</summary>
    public static IAuthenticator? WindowsIntegrated(string scheme, string proxyHost)
        => IntegratedSchemes.Contains(scheme, StringComparer.OrdinalIgnoreCase) ? new IntegratedAuthenticator(scheme, proxyHost, CredentialCache.DefaultNetworkCredentials) : null;

    /// <summary>
    /// 同样的集成登录，但用给定的账户（只给自动化测试用：用微软账户 + PIN 登录的 Windows 拿不出 NTLM 能用的凭据，
    /// 测试机上没法用"当前身份"走真的 NTLM）。
    /// </summary>
    public static AuthenticatorFactory IntegratedWith(NetworkCredential credential)
        => (scheme, proxyHost) => IntegratedSchemes.Contains(scheme, StringComparer.OrdinalIgnoreCase) ? new IntegratedAuthenticator(scheme, proxyHost, credential) : null;

    /// <param name="connect">连到代理的一条新 TCP 连接（会被调用不止一次：代理关了连接就再要一条）。</param>
    /// <param name="proxy">代理地址（说明里用、Kerberos 的服务名用）。</param>
    /// <param name="target">要打通的"主机:端口"。</param>
    public static async Task<Stream> OpenAsync(Func<CancellationToken, Task<Stream>> connect, Uri proxy, string target,
        AuthenticatorFactory authenticators, CancellationToken ct)
    {
        var stream = await connect(ct).ConfigureAwait(false);
        var tried = new List<string>();
        string? scheme = null, challenge = null, offered = null;
        var problems = new List<string>();
        IAuthenticator? auth = null;
        try
        {
            for (var round = 0; round < MaxRounds; round++)
            {
                string? authorization = null;
                if (scheme is not null)
                {
                    auth ??= authenticators(scheme, proxy.IdnHost);
                    var token = auth?.Next(challenge);
                    if (token is null)
                    {
                        // 这种方式这台电脑做不了（比如拿不到 Kerberos 票据又不让退 NTLM）：换下一种；都不行就说清楚
                        problems.Add($"{scheme}：{auth?.Problem ?? "不支持"}");
                        auth?.Dispose();
                        auth = null;
                        challenge = null;
                        scheme = Pick(offered, tried) ?? throw Unsupported(proxy, offered, problems);
                        tried.Add(scheme);
                        continue;
                    }
                    authorization = $"{scheme} {token}";
                }
                await stream.WriteAsync(Encoding.ASCII.GetBytes(
                    $"CONNECT {target} HTTP/1.1\r\nHost: {target}\r\nProxy-Connection: keep-alive\r\n"
                    + (authorization is null ? "" : $"Proxy-Authorization: {authorization}\r\n") + "\r\n"), ct).ConfigureAwait(false);
                var response = await ReadHeadAsync(stream, proxy, ct).ConfigureAwait(false);
                if (response.Status == 200) return stream;
                if (response.Status != 407)
                    throw new HttpRequestException(HttpRequestError.ProxyTunnelError, $"系统代理 {proxy} 拒绝了连接：{response.StatusLine}");

                offered = string.Join(", ", response.Authenticate);
                if (scheme is null)
                {
                    scheme = Pick(offered, tried) ?? throw Unsupported(proxy, offered, problems);
                    tried.Add(scheme);
                }
                else
                {
                    // 同一种方式又来一次 407：带着挑战就接着走下一步；光秃秃的一个方式名 = 这次的身份没被认
                    challenge = Challenge(response.Authenticate, scheme);
                    if (challenge is null)
                    {
                        auth?.Dispose();
                        auth = null;
                        scheme = Pick(offered, tried)
                            ?? throw new ProxyLoginException($"系统代理 {proxy} 没有认这台电脑的 Windows 身份（{string.Join(" / ", tried)}）", Names(offered));
                        tried.Add(scheme);
                    }
                }

                if (!await SkipBodyAsync(stream, response, ct).ConfigureAwait(false))
                {
                    // 代理把这条连接关了（或者正文没法读完）：换一条新连接；走到一半的握手只能从头来
                    await stream.DisposeAsync().ConfigureAwait(false);
                    stream = await connect(ct).ConfigureAwait(false);
                    if (challenge is not null)
                    {
                        auth?.Dispose();
                        auth = null;
                        challenge = null;
                    }
                }
            }
            throw new ProxyLoginException($"系统代理 {proxy} 登录走了 {MaxRounds} 轮还没放行", Names(offered));
        }
        catch
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            auth?.Dispose();
        }
    }

    /// <summary>代理报的方式名（不带挑战令牌：令牌又长又没用）。</summary>
    private static string Names(string? offered) => string.Join(", ", Schemes(offered).Distinct(StringComparer.OrdinalIgnoreCase));

    private static ProxyLoginException Unsupported(Uri proxy, string? offered, List<string> problems)
    {
        var names = Names(offered);
        var integrated = Schemes(offered).Any(s => IntegratedSchemes.Contains(s, StringComparer.OrdinalIgnoreCase));
        return new ProxyLoginException(!integrated
            ? $"系统代理 {proxy} 要用户名和密码登录（{names}），程序没法替你自动登录"
            : $"系统代理 {proxy} 要登录，这台电脑用 Windows 身份登录没有成功（{(problems.Count > 0 ? string.Join("；", problems) : names)}）", names);
    }

    /// <summary>代理报的方式里，按 <see cref="IntegratedSchemes"/> 的先后挑一个还没试过的。</summary>
    private static string? Pick(string? offered, List<string> tried)
    {
        var schemes = Schemes(offered).ToList();
        return IntegratedSchemes.FirstOrDefault(s => schemes.Contains(s, StringComparer.OrdinalIgnoreCase) && !tried.Contains(s, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Proxy-Authenticate 可以一行一种，也可以逗号连着写（"Negotiate, NTLM"、"Basic realm=\"x\", NTLM"）：
    /// 逗号分开的每一段，第一个词是方式名；带等号的一段是上一种方式的参数（realm="x"），不是新方式。
    /// </summary>
    internal static IEnumerable<string> Schemes(string? offered)
    {
        foreach (var part in Parts(offered ?? ""))
        {
            var word = part.Split(' ', 2)[0];
            if (!word.Contains('=')) yield return word;
        }
    }

    /// <summary>按逗号切开，引号里的逗号不算（realm="office, 3F"）。</summary>
    private static IEnumerable<string> Parts(string value)
    {
        var start = 0;
        var quoted = false;
        for (var i = 0; i <= value.Length; i++)
        {
            if (i < value.Length && value[i] == '"') quoted = !quoted;
            if (i < value.Length && (value[i] != ',' || quoted)) continue;
            var part = value[start..i].Trim();
            if (part.Length > 0) yield return part;
            start = i + 1;
        }
    }

    /// <summary>某种方式这次给的挑战（"NTLM TlRMTVNTUAAC..." 里的后半截）；只有方式名、没有挑战时 null。</summary>
    private static string? Challenge(IReadOnlyList<string> headers, string scheme)
    {
        foreach (var header in headers)
            foreach (var part in Parts(header))
            {
                var pieces = part.Split(' ', 2, StringSplitOptions.TrimEntries);
                if (pieces.Length == 2 && pieces[0].Equals(scheme, StringComparison.OrdinalIgnoreCase) && pieces[1].Length > 0) return pieces[1];
            }
        return null;
    }

    private sealed record Head(int Status, string StatusLine, IReadOnlyList<string> Authenticate, long? ContentLength, bool Chunked, bool Close);

    /// <summary>一个字节一个字节读到空行为止：不能多读，200 后面紧跟着的就是 TLS 的数据。</summary>
    private static async Task<Head> ReadHeadAsync(Stream stream, Uri proxy, CancellationToken ct)
    {
        var head = new StringBuilder();
        var one = new byte[1];
        while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
        {
            if (head.Length > MaxHeadBytes || await stream.ReadAsync(one, ct).ConfigureAwait(false) == 0)
                throw new HttpRequestException(HttpRequestError.ProxyTunnelError, $"系统代理 {proxy} 没有正常应答");
            head.Append((char)one[0]);
        }
        var lines = head.ToString().Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        var parts = lines[0].Split(' ', 3);
        if (parts.Length < 2 || !parts[0].StartsWith("HTTP/", StringComparison.Ordinal) || !int.TryParse(parts[1], out var status))
            throw new HttpRequestException(HttpRequestError.ProxyTunnelError, $"系统代理 {proxy} 没有正常应答：{lines[0]}");
        var authenticate = new List<string>();
        long? length = null;
        var chunked = false;
        // HTTP/1.0 默认用完就关，HTTP/1.1 默认留着
        var close = parts[0] == "HTTP/1.0";
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            var name = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();
            if (name.Equals("Proxy-Authenticate", StringComparison.OrdinalIgnoreCase)) authenticate.Add(value);
            else if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) && long.TryParse(value, out var n) && n >= 0) length = n;
            else if (name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)) chunked = value.Contains("chunked", StringComparison.OrdinalIgnoreCase);
            else if (name.Equals("Connection", StringComparison.OrdinalIgnoreCase) || name.Equals("Proxy-Connection", StringComparison.OrdinalIgnoreCase))
            {
                if (value.Contains("close", StringComparison.OrdinalIgnoreCase)) close = true;
                else if (value.Contains("keep-alive", StringComparison.OrdinalIgnoreCase)) close = false;
            }
        }
        return new Head(status, lines[0], authenticate, length, chunked, close);
    }

    /// <summary>把 407 的正文读掉，连接还能接着用就返回 true（分块的、不知道多长的、说了要关的都不再用）。</summary>
    private static async Task<bool> SkipBodyAsync(Stream stream, Head head, CancellationToken ct)
    {
        if (head.Close || head.Chunked || head.ContentLength is not { } length || length > MaxBodyBytes) return false;
        var buffer = new byte[Math.Min(length, 8192)];
        while (length > 0)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, length)), ct).ConfigureAwait(false);
            if (read == 0) return false;
            length -= read;
        }
        return true;
    }

    private sealed class IntegratedAuthenticator(string scheme, string proxyHost, NetworkCredential credential) : IAuthenticator
    {
        private readonly NegotiateAuthentication _auth = new(new NegotiateAuthenticationClientOptions
        {
            Package = scheme.Equals("NTLM", StringComparison.OrdinalIgnoreCase) ? "NTLM" : "Negotiate",
            Credential = credential,
            TargetName = $"HTTP/{proxyHost}",
        });

        public string? Problem { get; private set; }

        public string? Next(string? challenge)
        {
            var token = _auth.GetOutgoingBlob(challenge, out var status);
            if (status is NegotiateAuthenticationStatusCode.Completed or NegotiateAuthenticationStatusCode.ContinueNeeded && !string.IsNullOrEmpty(token))
                return token;
            Problem = status.ToString();
            return null;
        }

        public void Dispose() => _auth.Dispose();
    }
}
