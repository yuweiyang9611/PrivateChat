using Org.BouncyCastle.Security;
using Org.BouncyCastle.Tls;
using Org.BouncyCastle.Tls.Crypto.Impl.BC;

namespace PrivateChat.Agent;

/// <summary>
/// 后量子迁移第 1 期（docs/DESIGN.md 被控端"网络"那几条里的"后量子"）：程序自带的 TLS 1.3 用后量子混合密钥交换 X25519MLKEM768
/// （RFC 10024，ML-KEM-768 加 X25519，两样都破了才算破）。Cloudflare 的边缘只认混合组里的这一个。
///
/// BouncyCastle 2.7.0 的协议层已经会做混合交换（TlsHybridAgreement），但 <see cref="BcTlsCrypto.HasNamedGroup"/> 不认混合组，
/// 默认的客户端就把它筛掉了：<see cref="Crypto"/> 按两半各自支不支持来算。
/// 2026-12-05 在小主机上实测：这样连 Cloudflare 谈出来的是 X25519MLKEM768，trace 里的 kex 也是它。
/// </summary>
public static class PostQuantumTls
{
    /// <summary>首选的组；服务器不认就退到经典的那几个（不会因此连不上）。</summary>
    public const int PreferredGroup = NamedGroup.X25519MLKEM768;

    public static BcTlsCrypto Crypto() => new HybridAwareCrypto();

    /// <summary>在默认的组前面加上混合组（这台 BouncyCastle 不支持时原样返回）。</summary>
    public static IList<int> Groups(IList<int> defaults, Func<int, bool> supported)
        => supported(PreferredGroup) ? [PreferredGroup, .. defaults.Where(g => g != PreferredGroup)] : defaults;

    /// <summary>
    /// 一开始就给两份密钥：混合的和 X25519。服务器认混合组就用它；不认（比如没升级的 OpenSSL）也不用多一个来回重新协商。
    /// 浏览器也是这么发的。
    /// </summary>
    public static IList<int> EarlyKeyShares(Func<int, bool> supported)
        => supported(PreferredGroup) ? [PreferredGroup, NamedGroup.x25519] : [NamedGroup.x25519];

    /// <summary>AES-256-GCM 在前（CNSA 要求 256 位），其余照旧。</summary>
    public static int[] CipherSuites() =>
        [CipherSuite.TLS_AES_256_GCM_SHA384, CipherSuite.TLS_AES_128_GCM_SHA256, CipherSuite.TLS_CHACHA20_POLY1305_SHA256];

    private sealed class HybridAwareCrypto() : BcTlsCrypto(new SecureRandom())
    {
        public override bool HasNamedGroup(int namedGroup) => NamedGroup.RefersToASpecificHybrid(namedGroup)
            ? base.HasNamedGroup(NamedGroup.GetHybridFirst(namedGroup)) && base.HasNamedGroup(NamedGroup.GetHybridSecond(namedGroup))
            : base.HasNamedGroup(namedGroup);
    }
}
