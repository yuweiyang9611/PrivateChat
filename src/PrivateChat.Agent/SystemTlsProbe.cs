using System.Net;
using System.Net.Security;
using System.Net.Sockets;

namespace PrivateChat.Agent;

/// <summary>
/// Windows 自带的 TLS（Schannel）开没开后量子混合组 X25519MLKEM768（后量子迁移第 1 期）。
/// Windows 11 新的累积更新里有这个组，但默认不开；家里人的电脑基本不会有人去开，所以没开的就和 Windows 10 一样走程序自带的 TLS。
///
/// 怎么看：在本机回环上开一个只收不答的口子，让系统 TLS（和 HttpClient 同一个 SslStream）往这里发一次握手，
/// 读它的 ClientHello 里报了哪些组，读完就断开。不联网、不经过服务器，几十毫秒；每个进程看一次。
/// 看不出来（超时、出错、格式不对）就当没开：走自带的那条，它在 Windows 10 上一直在用。
/// </summary>
internal static class SystemTlsProbe
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);

    private static readonly Lazy<IReadOnlyList<int>?> Groups = new(() =>
    {
        IReadOnlyList<int>? groups = null;
        try
        {
            var probe = Task.Run(ReadGroupsAsync);
            groups = probe.Wait(Timeout + TimeSpan.FromSeconds(1)) ? probe.Result : null;
        }
        catch (Exception ex)
        {
            AgentLog.Warn($"看不出系统 TLS 的密钥交换组：{ex.GetBaseException().Message}");
        }
        AgentLog.Info(groups is null
            ? "看不出系统 TLS 开没开后量子（X25519MLKEM768），按没开算"
            : $"系统 TLS 报的密钥交换组：{string.Join(", ", groups.Select(g => $"0x{g:X4}"))}，{(groups.Contains(PostQuantumTls.PreferredGroup) ? "开了" : "没开")}后量子（X25519MLKEM768）");
        return groups;
    });

    /// <summary>系统 TLS 的 ClientHello 里报的组（看不出来时 null）。</summary>
    public static IReadOnlyList<int>? OfferedGroups => Groups.Value;

    /// <summary>系统 TLS 的 ClientHello 里有 X25519MLKEM768。</summary>
    public static bool OffersPostQuantum => Groups.Value?.Contains(PostQuantumTls.PreferredGroup) == true;

    private static async Task<IReadOnlyList<int>?> ReadGroupsAsync()
    {
        using var cts = new CancellationTokenSource(Timeout);
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var accept = listener.AcceptTcpClientAsync(cts.Token).AsTask();
            using var client = new TcpClient(AddressFamily.InterNetwork);
            await client.ConnectAsync(IPAddress.Loopback, port, cts.Token);
            using var server = await accept;
            // 证书一律不认：这边根本不应答，握手也走不到那一步
            await using var tls = new SslStream(client.GetStream(), leaveInnerStreamOpen: false, (_, _, _, _) => false);
            var handshake = tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "localhost" }, cts.Token);
            try
            {
                var stream = server.GetStream();
                var buffer = new byte[16 * 1024 + 5];
                var have = 0;
                while (true)
                {
                    var read = await stream.ReadAsync(buffer.AsMemory(have), cts.Token);
                    if (read == 0) return null;
                    have += read;
                    if (ClientHelloGroups.RecordLength(buffer.AsSpan(0, have)) is { } length && have >= length)
                        return ClientHelloGroups.SupportedGroups(buffer.AsSpan(0, length));
                    if (have >= 5 && ClientHelloGroups.RecordLength(buffer.AsSpan(0, have)) is null) return null;
                }
            }
            finally
            {
                server.Close();
                try { await handshake; } catch (Exception) { /* 这边断开了，握手本来就会失败 */ }
            }
        }
        finally
        {
            listener.Stop();
        }
    }
}
