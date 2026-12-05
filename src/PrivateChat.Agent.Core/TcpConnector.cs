using System.Net;
using System.Net.Sockets;

namespace PrivateChat.Agent;

/// <summary>
/// 被控端到服务器（或系统代理）的 TCP 连接都从这里建：系统 TLS、自带 TLS 两条路，REST、SignalR、远程数据通道都是。
///
/// 两件事：
/// 1. 域名有多个地址（IPv6 + IPv4）时不挨个等：先连第一个，过 250 毫秒还没连上就同时试下一个，谁先通用谁。
///    有的网络发了 IPv6 地址却走不通，挨个试的话每条新连接都要先白等二十来秒；浏览器也是这样并行试的。
/// 2. 连上以后把 Windows 的 TCP_MAXRT 设成 <see cref="MaxRetransmitSeconds"/> 秒。Windows 默认重传 5 次（约 19 秒）还没收到确认
///    就把连接掐掉；2026-12 在一台家里的电脑上抓包：到 Cloudflare 的下行丢两成、往返 230 毫秒，还会整段断 20 秒到 3 分钟——
///    断得不久的时候连接本来熬得过去，却被系统先掐了。设成 90 秒后，断网 90 秒以内连接还在，网通了重传的数据照常送到
///    （服务器的 ClientTimeoutInterval / WebSocket Ping 超时、被控端 SignalR 的 ServerTimeout 一起放宽到了 90 秒）。
///    注意重传是指数退避的：断了一分钟的话，网通以后可能还要等到下一次重传（十几到几十秒）才恢复。
///    只改已经连上的连接：建立连接（SYN）的超时不变，连不上的照样约 21 秒就报错、去试下一个地址 / 重试。
/// </summary>
public static class TcpConnector
{
    /// <summary>断网时 TCP 最多重传多久才放弃（秒）。</summary>
    public const int MaxRetransmitSeconds = 90;

    /// <summary>Windows 的 TCP_MAXRT（ws2ipdef.h，IPPROTO_TCP 级别，值是秒）：.NET 的 SocketOptionName 里没有这个名字。</summary>
    internal const SocketOptionName TcpMaxRetransmitTime = (SocketOptionName)5;

    private static int _warned;

    /// <summary>
    /// 给 SocketsHttpHandler.ConnectCallback 用（系统 TLS 那一路）：.NET 照旧决定连谁——有系统代理时这里收到的就是代理的地址，
    /// CONNECT、系统 TLS 仍由 .NET 在这条连接上做，和不设 ConnectCallback 时一样；这里只管把 TCP 建起来。
    /// </summary>
    public static async ValueTask<Stream> ConnectCallbackAsync(SocketsHttpConnectionContext context, CancellationToken ct)
        => new NetworkStream(await ConnectAsync(context.DnsEndPoint.Host, context.DnsEndPoint.Port, ct).ConfigureAwait(false), ownsSocket: true);

    public static async Task<Socket> ConnectAsync(string host, int port, CancellationToken ct)
    {
        var addresses = IPAddress.TryParse(host, out var literal) ? [literal] : await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
        if (addresses.Length == 0) throw new SocketException((int)SocketError.HostNotFound);

        using var attemptsCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var attempts = new List<Task<Socket>>();
        Exception? last = null;
        var next = 0;
        try
        {
            while (true)
            {
                if (next < addresses.Length) attempts.Add(AttemptAsync(addresses[next++], port, attemptsCts.Token));
                if (attempts.Count == 0) throw last ?? new SocketException((int)SocketError.HostUnreachable);
                // 还有没试过的地址：最多等 250 毫秒就加一路；都试上了：等其中一路出结果
                var stagger = next < addresses.Length ? Task.Delay(250, attemptsCts.Token) : Task.Delay(Timeout.Infinite, attemptsCts.Token);
                var done = await Task.WhenAny(attempts.Cast<Task>().Append(stagger)).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (done == stagger) continue;
                var attempt = (Task<Socket>)done;
                attempts.Remove(attempt);
                if (attempt.IsCompletedSuccessfully) return attempt.Result;
                last = attempt.Exception?.InnerException ?? last;
            }
        }
        finally
        {
            // 其余的不要了：还没连上的取消掉，碰巧也连上了的关掉
            foreach (var other in attempts)
                _ = other.ContinueWith(t => { if (t.IsCompletedSuccessfully) t.Result.Dispose(); }, TaskScheduler.Default);
            attemptsCts.Cancel();
        }
    }

    private static async Task<Socket> AttemptAsync(IPAddress address, int port, CancellationToken ct)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(address, port, ct).ConfigureAwait(false);
            // 连上以后再设：设在连接之前的话，Windows 可能连建立连接的重试也按它算，连不上的地址就要白等 90 秒
            ExtendRetransmission(socket);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 设 TCP_MAXRT（只在 Windows 上）。设不上（老系统、被安全软件换过的网络栈）就算了：只记一次日志，连接照常用——
    /// 只是断网二十秒左右就会被系统掐掉，和以前一样。
    /// </summary>
    public static void ExtendRetransmission(Socket socket)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            socket.SetSocketOption(SocketOptionLevel.Tcp, TcpMaxRetransmitTime, MaxRetransmitSeconds);
        }
        catch (Exception ex)
        {
            if (Interlocked.Exchange(ref _warned, 1) == 0)
                AgentLog.Warn($"没能把 TCP 重传时间（TCP_MAXRT）设成 {MaxRetransmitSeconds} 秒，断网二十秒左右连接就会断：{ex.GetType().Name} {ex.Message}");
        }
    }
}
