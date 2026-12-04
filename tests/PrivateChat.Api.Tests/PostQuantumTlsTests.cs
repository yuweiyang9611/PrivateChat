using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Org.BouncyCastle.Tls;
using Org.BouncyCastle.Tls.Crypto;
using PrivateChat.Agent;

namespace PrivateChat.Api.Tests;

/// <summary>
/// 后量子迁移第 1 期：被控端自带的 TLS（BouncyCastle）首选 X25519MLKEM768。
/// 对面是 .NET 的 SslStream，在 Linux 上就是 OpenSSL：一个独立的实现，谈得出来、两边算出同一把密钥，才算真的做对了。
/// OpenSSL 3.5 起才有这个组（MLKem.IsSupported）；更老的 OpenSSL 上验证的是"服务器不认也照样连得上（退到 X25519）"。
/// </summary>
public class PostQuantumTlsTests
{
    [Fact]
    public async Task Bundled_client_negotiates_the_hybrid_group_and_aes256_with_openssl()
    {
        var (group, suite, echoed) = await HandshakeAsync(new PostQuantumClient());
        Assert.Equal(MLKem.IsSupported ? NamedGroup.X25519MLKEM768 : NamedGroup.x25519, group);
        Assert.Equal(CipherSuite.TLS_AES_256_GCM_SHA384, suite);
        Assert.Equal("ping", echoed);
    }

    [Fact]
    public void Bundled_client_offers_the_hybrid_group_first_and_keeps_the_classical_ones()
    {
        var crypto = PostQuantumTls.Crypto();
        Assert.True(crypto.HasNamedGroup(NamedGroup.X25519MLKEM768));
        Assert.False(crypto.HasNamedGroup(NamedGroup.SecP384r1MLKEM1024 + 1000)); // 不认识的组照旧不认
        var groups = PostQuantumTls.Groups([NamedGroup.x25519, NamedGroup.secp256r1], crypto.HasNamedGroup);
        Assert.Equal([NamedGroup.X25519MLKEM768, NamedGroup.x25519, NamedGroup.secp256r1], groups);
        Assert.Equal([NamedGroup.X25519MLKEM768, NamedGroup.x25519], PostQuantumTls.EarlyKeyShares(crypto.HasNamedGroup));
        // 这台 BouncyCastle 不支持混合组时原样退回经典的
        Assert.Equal([NamedGroup.x25519], PostQuantumTls.Groups([NamedGroup.x25519], _ => false));
        Assert.Equal([NamedGroup.x25519], PostQuantumTls.EarlyKeyShares(_ => false));
    }

    [Fact]
    public async Task Client_hello_parser_reads_the_groups_a_real_client_offers()
    {
        // 自带 TLS 的 ClientHello：混合组排第一
        var bundled = await CaptureClientHelloAsync(async (port, ct) =>
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, port, ct);
            try { await Task.Run(() => new TlsClientProtocol(tcp.GetStream()).Connect(new PostQuantumClient()), ct); }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException) { } // 这边收下 ClientHello 就断开了
        });
        Assert.Equal(NamedGroup.X25519MLKEM768, ClientHelloGroups.SupportedGroups(bundled)![0]);

        // 系统 TLS（这里是 OpenSSL）的 ClientHello：和 Windows 上 SystemTlsProbe 读的是同一种东西
        var system = await CaptureClientHelloAsync(async (port, ct) =>
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, port, ct);
            await using var tls = new SslStream(tcp.GetStream(), false, (_, _, _, _) => false);
            try { await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "localhost" }, ct); }
            catch (Exception ex) when (ex is IOException or AuthenticationException or OperationCanceledException) { }
        });
        var groups = ClientHelloGroups.SupportedGroups(system)!;
        Assert.Contains(NamedGroup.x25519, groups);
        Assert.Equal(MLKem.IsSupported, groups.Contains(NamedGroup.X25519MLKEM768));

        // 截断的、不是握手的、不是 ClientHello 的
        Assert.Null(ClientHelloGroups.SupportedGroups(system[..(system.Length - 1)]));
        Assert.Null(ClientHelloGroups.SupportedGroups(system[..60]));
        Assert.Null(ClientHelloGroups.SupportedGroups([23, 3, 3, 0, 1, 0]));
        var notHello = (byte[])system.Clone();
        notHello[5] = 2;
        Assert.Null(ClientHelloGroups.SupportedGroups(notHello));
        Assert.Null(ClientHelloGroups.RecordLength([22, 3, 1]));
        Assert.Equal(system.Length, ClientHelloGroups.RecordLength(system));
    }

    private sealed class PostQuantumClient() : DefaultTlsClient(PostQuantumTls.Crypto())
    {
        public int Group, Suite;
        protected override ProtocolVersion[] GetSupportedVersions() => ProtocolVersion.TLSv13.Only();
        protected override IList<int> GetSupportedGroups(IList<int> namedGroupRoles)
            => PostQuantumTls.Groups(base.GetSupportedGroups(namedGroupRoles), m_context.Crypto.HasNamedGroup);
        public override IList<int> GetEarlyKeyShareGroups() => PostQuantumTls.EarlyKeyShares(m_context.Crypto.HasNamedGroup);
        protected override int[] GetSupportedCipherSuites() => PostQuantumTls.CipherSuites();
        protected override IList<ServerName> GetSniServerNames() => [new ServerName(NameType.host_name, Encoding.ASCII.GetBytes("localhost"))];
        public override TlsAuthentication GetAuthentication() => new AnyCertificate();
        public override void NotifyHandshakeComplete()
        {
            base.NotifyHandshakeComplete();
            Group = m_context.SecurityParameters.NegotiatedGroup;
            Suite = m_context.SecurityParameters.CipherSuite;
        }
    }

    /// <summary>测试里对面是自己起的临时证书，不验（被控端真用的是 WindowsTrust）。</summary>
    private sealed class AnyCertificate : TlsAuthentication
    {
        public void NotifyServerCertificate(TlsServerCertificate serverCertificate) { }
        public TlsCredentials? GetClientCredentials(Org.BouncyCastle.Tls.CertificateRequest certificateRequest) => null;
    }

    private static async Task<(int Group, int Suite, string Echoed)> HandshakeAsync(PostQuantumClient client)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var certificate = SelfSigned();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var serve = Task.Run(async () =>
            {
                using var accepted = await listener.AcceptTcpClientAsync(cts.Token);
                await using var tls = new SslStream(accepted.GetStream());
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificate, EnabledSslProtocols = SslProtocols.Tls13,
                }, cts.Token);
                var buffer = new byte[4];
                await tls.ReadExactlyAsync(buffer, cts.Token);
                await tls.WriteAsync(buffer, cts.Token);
                await tls.FlushAsync(cts.Token);
            }, cts.Token);
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, port, cts.Token);
            var protocol = new TlsClientProtocol(tcp.GetStream());
            var echoed = await Task.Run(() =>
            {
                protocol.Connect(client);
                protocol.Stream.Write("ping"u8);
                var reply = new byte[4];
                protocol.Stream.ReadExactly(reply);
                return Encoding.ASCII.GetString(reply);
            }, cts.Token);
            await serve;
            protocol.Close();
            return (client.Group, client.Suite, echoed);
        }
        finally
        {
            listener.Stop();
        }
    }

    /// <summary>收下一个客户端发来的第一条 TLS 记录（ClientHello），不应答。</summary>
    private static async Task<byte[]> CaptureClientHelloAsync(Func<int, CancellationToken, Task> connect)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var accept = listener.AcceptTcpClientAsync(cts.Token).AsTask();
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
            var client = connect(port, stop.Token);
            using var server = await accept;
            var buffer = new byte[16 * 1024 + 5];
            var have = 0;
            int? length;
            while ((length = ClientHelloGroups.RecordLength(buffer.AsSpan(0, have))) is null || have < length)
            {
                var read = await server.GetStream().ReadAsync(buffer.AsMemory(have), cts.Token);
                if (read == 0) throw new EndOfStreamException("客户端没发完 ClientHello 就断开了");
                have += read;
            }
            server.Close();
            stop.Cancel();
            await client;
            return buffer[..length.Value];
        }
        finally
        {
            listener.Stop();
        }
    }

    private static X509Certificate2 SelfSigned()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        request.CertificateExtensions.Add(san.Build());
        using var ephemeral = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        return X509CertificateLoader.LoadPkcs12(ephemeral.Export(X509ContentType.Pfx), null);
    }
}
