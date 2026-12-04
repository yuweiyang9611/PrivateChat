using PrivateChat.Agent;

namespace PrivateChat.Api.Tests;

/// <summary>被控端从 Cloudflare 的 /cdn-cgi/trace 里取这条连接的密钥交换（后量子迁移第 0 期）。</summary>
public class KeyExchangeTests
{
    private const string Trace = "fl=123abc\nh=family.example\nip=203.0.113.7\nts=1764900000.123\nvisit_scheme=https\n" +
        "uag=PrivateChat.Agent\ncolo=KIX\nsliver=none\nhttp=http/1.1\nloc=JP\ntls=TLSv1.3\nsni=plaintext\nwarp=off\ngateway=off\nrbi=off\nkex=X25519MLKEM768\n";

    [Theory]
    [InlineData(Trace, "X25519MLKEM768")]
    [InlineData("tls=TLSv1.3\r\nkex=X25519\r\n", "X25519")]
    [InlineData("kex=SecP384r1MLKEM1024", "SecP384r1MLKEM1024")]
    public void Reads_the_kex_line(string body, string expected) => Assert.Equal(expected, KeyExchange.FromTrace(body));

    [Theory]
    [InlineData("<!doctype html><html><body>PrivateChat</body></html>")] // 不经 Cloudflare：网页的兜底页
    [InlineData("tls=TLSv1.3\nsni=plaintext\n")] // 没有 kex 这一行
    [InlineData("kex=\n")]
    [InlineData("kex=X25519 MLKEM768\n")]
    [InlineData("kex=<script>\n")]
    [InlineData("kex=AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA\n")] // 41 个字
    [InlineData("xkex=X25519\n")]
    public void Anything_else_is_not_measured(string body) => Assert.Null(KeyExchange.FromTrace(body));
}
