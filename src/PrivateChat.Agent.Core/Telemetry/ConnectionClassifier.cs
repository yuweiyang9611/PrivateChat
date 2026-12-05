using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Text.RegularExpressions;
using Org.BouncyCastle.Tls;

namespace PrivateChat.Agent.Telemetry;

/// <summary>一次失败归到哪一类（取值见 <see cref="PrivateChat.Contracts.Remote.AgentConnectionEvent"/>）。Stage 认不出来时是 null。</summary>
public readonly record struct ConnectionFailure(string? Stage, string Error, string? Code);

/// <summary>
/// 连接记录用：把连不上 / 掉线的异常链归类成 Stage / Error / Code，和 <see cref="ConnectionDiagnosis"/> 一样往里层找真正的原因，
/// 只是这里不说人话、只给几个固定的词（服务器按它们汇总）。不留报错原文和地址。
///
/// Stage 是卡在哪一步：链里有 WebSocketException 就是 websocket（协商已经过了，在连 WebSocket）；SignalR 握手的错是 handshake；
/// 别的按最里层的原因：代理 → 域名解析 → 加密握手 → TCP；HTTP 状态码不成功是 negotiate（SignalR 第一步的 POST）。
/// Error 是原因：先看代理、HTTP 状态码、域名解析、套接字的错误码（握手半路被重置也算 reset，不算 tls），
/// 然后才是加密握手本身、WebSocket、超时，都不是就是 other（Code 写最里层的异常类型名）。
/// </summary>
public static partial class ConnectionClassifier
{
    public const int MaxCodeLength = 40;

    /// <param name="cancelledByUs">是我们自己取消的（停止、重新设置、换版本）：Error 是 cancelled。</param>
    public static ConnectionFailure Classify(Exception ex, bool cancelledByUs = false)
    {
        var chain = new List<Exception>();
        for (var e = ex; e is not null && chain.Count < 12; e = e.InnerException) chain.Add(e);
        if (cancelledByUs) return new(null, "cancelled", Sanitize(ex.GetType().Name));
        var (error, code) = ErrorOf(chain);
        return new(StageOf(chain), error, Sanitize(code));
    }

    /// <summary>Code 只留字母数字和 _ . -，最多 40 个字符；什么都不剩时 null。</summary>
    public static string? Sanitize(string? code)
    {
        if (string.IsNullOrEmpty(code)) return null;
        var kept = new string(code.Where(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-').Take(MaxCodeLength).ToArray());
        return kept.Length > 0 ? kept : null;
    }

    private static string? StageOf(List<Exception> chain)
    {
        if (chain.Any(IsProxy)) return "proxy";
        if (chain.Any(e => e is WebSocketException)) return "websocket";
        if (chain.Any(IsHandshake)) return "handshake";
        if (chain.Any(IsDns)) return "dns";
        if (chain.Any(IsTls)) return "tls";
        if (chain.Any(e => e is SocketException || e is HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError })) return "tcp";
        if (HttpStatus(chain) is not null) return "negotiate";
        return null;
    }

    private static (string Error, string? Code) ErrorOf(List<Exception> chain)
    {
        if (chain.FirstOrDefault(IsProxy) is HttpRequestException proxy)
            return ("proxy", proxy.StatusCode is { } proxyStatus ? ((int)proxyStatus).ToString() : StatusInMessage(proxy.Message)?.ToString() ?? nameof(HttpRequestError.ProxyTunnelError));

        if (HttpStatus(chain) is { } status)
            return (status switch
            {
                401 => "http401",
                403 => "http403",
                404 => "http404",
                >= 500 and < 600 => "http5xx",
                _ => "httpOther",
            }, status.ToString());

        var socket = chain.OfType<SocketException>().FirstOrDefault();
        if (socket is { SocketErrorCode: SocketError.HostNotFound or SocketError.TryAgain or SocketError.NoData })
            return ("dns", socket.SocketErrorCode.ToString());
        if (chain.Any(e => e is HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError }))
            return ("dns", nameof(HttpRequestError.NameResolutionError));

        if (socket is not null)
        {
            var category = socket.SocketErrorCode switch
            {
                SocketError.TimedOut => "timeout",
                SocketError.ConnectionRefused => "refused",
                SocketError.ConnectionReset or SocketError.ConnectionAborted or SocketError.Shutdown => "reset",
                SocketError.NetworkUnreachable or SocketError.HostUnreachable or SocketError.NetworkDown => "unreachable",
                _ => null,
            };
            if (category is not null) return (category, socket.SocketErrorCode.ToString());
        }

        // 对方没说一声就把连接关了：HTTP 回应没收完，或者自带 TLS 握手到一半读到了结尾
        if (chain.Any(e => e is HttpRequestException { HttpRequestError: HttpRequestError.ResponseEnded } or HttpIOException { HttpRequestError: HttpRequestError.ResponseEnded }))
            return ("reset", nameof(HttpRequestError.ResponseEnded));
        if (chain.FirstOrDefault(e => e is TlsNoCloseNotifyException or EndOfStreamException) is { } ended)
            return ("reset", ended.GetType().Name);

        if (chain.Any(IsTls)) return ("tls", TlsCode(chain));

        if (chain.OfType<WebSocketException>().FirstOrDefault() is { } ws)
        {
            if (ws.WebSocketErrorCode == WebSocketError.ConnectionClosedPrematurely) return ("reset", ws.WebSocketErrorCode.ToString());
            if (!chain.Any(e => e is TimeoutException or OperationCanceledException)) return ("other", ws.WebSocketErrorCode.ToString());
        }

        if (chain.FirstOrDefault(e => e is TimeoutException or OperationCanceledException) is { } timeout)
            return ("timeout", timeout.GetType().Name);

        return ("other", socket?.SocketErrorCode.ToString() ?? chain[^1].GetType().Name);
    }

    private static bool IsProxy(Exception e) => e is HttpRequestException { HttpRequestError: HttpRequestError.ProxyTunnelError };

    private static bool IsDns(Exception e)
        => e is SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.TryAgain or SocketError.NoData }
            or HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError };

    private static bool IsTls(Exception e)
        => e is AuthenticationException or TlsException or HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError };

    /// <summary>SignalR 的握手：服务器回了错误（HubException），或者握手超时、半路断了（消息里带 handshake，SignalR 的消息没有翻译）。</summary>
    private static bool IsHandshake(Exception e)
        => e.GetType().Name == "HubException" && e.Message.Contains("handshake", StringComparison.OrdinalIgnoreCase)
            || e is InvalidOperationException or TimeoutException or OperationCanceledException && e.Message.Contains("handshake", StringComparison.OrdinalIgnoreCase);

    /// <summary>服务器回的 HTTP 状态码（代理的 407 不算）。WebSocket 升级被拒时 .NET 只在消息里写 "status code '403'"。</summary>
    private static int? HttpStatus(List<Exception> chain)
    {
        foreach (var e in chain)
        {
            switch (e)
            {
                case HttpRequestException { StatusCode: { } status } when !IsProxy(e):
                    return (int)status;
                case ServerException server:
                    return (int)server.Status;
                case WebSocketException { WebSocketErrorCode: WebSocketError.NotAWebSocket } ws when StatusInMessage(ws.Message) is { } upgrade:
                    return upgrade;
            }
        }
        return null;
    }

    private static int? StatusInMessage(string message)
        => QuotedStatus().Match(message) is { Success: true } m && int.TryParse(m.Groups[1].Value, out var status) && status is >= 100 and < 600 && status != 101 ? status : null;

    [GeneratedRegex(@"'(\d{3})'")]
    private static partial Regex QuotedStatus();

    /// <summary>加密握手失败的具体码：TLS 警报的名字（自带的 TLS）、Schannel 的错误码、证书哪里不对，都没有就是异常类型名。</summary>
    private static string TlsCode(List<Exception> chain)
    {
        foreach (var e in chain)
        {
            if (e is TlsFatalAlert fatal) return AlertDescription.GetName(fatal.AlertDescription);
            if (e is TlsFatalAlertReceived received) return AlertDescription.GetName(received.AlertDescription);
        }
        if (chain.OfType<Win32Exception>().FirstOrDefault() is { } win32) return $"0x{win32.NativeErrorCode:X8}";
        foreach (var e in chain)
        {
            if (e.Message.Contains("RemoteCertificateNameMismatch", StringComparison.Ordinal)) return "RemoteCertificateNameMismatch";
            if (e.Message.Contains("RemoteCertificateChainErrors", StringComparison.Ordinal)) return "RemoteCertificateChainErrors";
            if (e.Message.Contains("RemoteCertificateValidationCallback", StringComparison.Ordinal)) return "CertificateRejected";
        }
        return chain.LastOrDefault(IsTls)?.GetType().Name ?? "tls";
    }
}
