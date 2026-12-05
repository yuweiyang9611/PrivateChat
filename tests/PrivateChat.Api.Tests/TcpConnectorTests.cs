using System.Net;
using System.Net.Sockets;
using PrivateChat.Agent;

namespace PrivateChat.Api.Tests;

/// <summary>被控端建 TCP 连接（<see cref="TcpConnector"/>）：连得上；在 Windows 上连上以后 TCP_MAXRT 是 90 秒。</summary>
public class TcpConnectorTests
{
    [Fact]
    public async Task Connects_and_extends_retransmission_on_windows()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var accept = listener.AcceptSocketAsync();

        using var socket = await TcpConnector.ConnectAsync("127.0.0.1", port, CancellationToken.None);
        using var server = await accept;
        Assert.True(socket.Connected);
        Assert.True(socket.NoDelay);
        if (OperatingSystem.IsWindows())
            Assert.Equal(TcpConnector.MaxRetransmitSeconds, (int)socket.GetSocketOption(SocketOptionLevel.Tcp, TcpConnector.TcpMaxRetransmitTime)!);
    }

    [Fact]
    public async Task Connect_callback_hands_back_a_stream_over_the_connection()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var accept = listener.AcceptSocketAsync();

        // SocketsHttpHandler 连接时给的上下文：有系统代理时 DnsEndPoint 是代理的地址，这里只管连它
        using var handler = new SocketsHttpHandler { ConnectCallback = TcpConnector.ConnectCallbackAsync, UseProxy = false };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
        var request = client.GetAsync($"http://127.0.0.1:{port}/ping");
        using var server = await accept;
        var buffer = new byte[1024];
        var read = await server.ReceiveAsync(buffer);
        Assert.StartsWith("GET /ping HTTP/1.1", System.Text.Encoding.ASCII.GetString(buffer, 0, read));
        await server.SendAsync("HTTP/1.1 204 No Content\r\nContent-Length: 0\r\n\r\n"u8.ToArray());
        using var response = await request;
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }
}
