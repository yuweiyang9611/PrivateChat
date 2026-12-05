using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Asn1;
using Org.BouncyCastle.Asn1.Nist;
using Org.BouncyCastle.Asn1.X509;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace PrivateChat.Agent;

// 这个文件不碰 Windows（测试项目把它直接编进去）。

/// <summary>
/// 发布签名：exe 末尾附一段签名（tools/sign-agent-release.mjs 在开发者的笔记本上签，私钥不离开那台电脑、也不在服务器上）。
/// 装成系统服务后，服务以 SYSTEM 运行，服务器给什么版本它就装什么——服务器（或者 Cloudflare 账号）被人拿下的话，所有家里电脑都会被装上别人的程序。
/// 所以服务只装带着有效签名的版本（自动升级），安装程序也只把带有效签名的自己装进 Program Files，按用户运行的自动升级也一样核对（Updater）。
///
/// 现在签的是第 2 版（后量子第 2 期，2026-12）：同一段内容签两次，ECDSA P-256 和 ML-DSA-87（NIST FIPS 204），两个都对才认——
/// 哪一种算法单独被攻破（ECDSA 怕将来的量子计算机，ML-DSA 还年轻）都伪造不了。
/// Windows 10 的 CNG 没有 ML-DSA，所以 ML-DSA 用 BouncyCastle 验，不用 System.Security.Cryptography.MLDsa。
///
/// 第 2 版末尾的格式（全部附在原来的 exe 后面，Windows 加载程序和 .NET 单文件都不看文件末尾多出来的东西）：
///   版本号（UTF-8，Nv 字节）| ECDSA 签名（Ne 字节）| ML-DSA 签名（Nm 字节）
///   | Nv（2 字节小端）| Ne（2 字节小端）| Nm（2 字节小端）| ECDSA 钥匙编号（1 字节）| ML-DSA 钥匙编号（1 字节）| "PCSIGN02"
/// 最后 16 字节定长，从文件末尾往前读就能拆开，每段都有长度、没有分隔符；Nv 只能是 1–64，Ne 必须是 64（P1363），Nm 必须是 4627（ML-DSA-87），
/// 别的长度一律不认（不猜）。
/// 签的内容（两个签名签同一段）："PrivateChat.Agent release v2\n{版本号}\n" 后面接上原来那个 exe（不含末尾这段）的 SHA-512（64 字节）。
///   ECDSA：P-256 + SHA-256，IEEE P1363（r‖s，64 字节）；ML-DSA：ML-DSA-87 纯模式（不是预哈希的 HashML-DSA），上下文为空。
/// 前缀里带着 "v2"：第 1 版的签名搬不进第 2 版，反过来也一样。
///
/// 第 1 版（只有 ECDSA，0.8.x 发出去的都是这个）：
///   版本号（UTF-8，N 字节）| 签名（64 字节，ECDSA P-256 + SHA-256，IEEE P1363）| N（2 字节小端）| 密钥编号（1 字节）| 格式（1 字节，=1）| "PCSIGN01"
///   签的内容："PrivateChat.Agent release v1\n{版本号}\n" 后面接上原来那个 exe 的 SHA-256。
/// 过渡期还认第 1 版（<see cref="AcceptLegacyV1"/>）：装着的程序、安装记录里的备份可能还是第 1 版签的。
/// 等所有电脑都换上了第 2 版签的程序，再发一个把它改成 false 的版本：从那以后只有 ECDSA 的签名（量子计算机能伪造的那种）就装不进来了（防降级）。
///
/// 版本号签在里面：服务器拿一个旧的、签过名的版本冒充新版本（降级攻击）也不行——升级时签名里的版本号必须和清单里的一样、而且比现在的新（<see cref="VerifyUpdate"/>）。
/// 公钥编进程序里，每种算法各两个：0 号是平时用的，1 号是离线备份（主钥丢了的时候用它签一个换了新主钥的版本）。
/// 文件验签只用内置公钥。单元测试经 <see cref="VerifyForTest"/> 另外给测试公钥（编号不能和内置的重），也能换过渡期的规矩。
/// </summary>
internal static class ReleaseSignature
{
    /// <summary>
    /// 过渡期：还认只有 ECDSA 的第 1 版签名。改成 false 就只认第 2 版（ECDSA + ML-DSA 都要对）。
    /// 改之前要确认线上所有电脑装的都是第 2 版签的程序（安装记录里的备份、出错时换回去的旧版本也要验签，第 1 版的到时候就换不回去了）。
    /// </summary>
    internal const bool AcceptLegacyV1 = true;

    private const string MagicV1 = "PCSIGN01";
    private const string MagicV2 = "PCSIGN02";
    private const int MagicBytes = 8;
    private const int MaxVersionBytes = 64;
    private const int EcdsaSignatureBytes = 64;
    private const int MlDsaSignatureBytes = 4627;
    private const int V1Footer = 2 + 1 + 1 + MagicBytes;
    private const int V2Footer = 2 + 2 + 2 + 1 + 1 + MagicBytes;
    private const string DomainV1 = "PrivateChat.Agent release v1\n";
    private const string DomainV2 = "PrivateChat.Agent release v2\n";

    /// <summary>ECDSA P-256 公钥（SPKI，Base64）：0 号平时用，1 号离线备份。</summary>
    private static readonly string[] EcdsaKeys =
    [
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEu8GRB0Vbd+wVQA/DpozvEDPE4yztHtWRP3B8p5Nuqf7hMbYoC6jy6187aepZ4c5oOwFlTZ4nNu41t7uCUBOENQ==",
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEZJb4Y1XWNm9RWybZJK3h54lMl85d8v3esoUy79RbsayUQg3P408TssnXglcjrAkGYNLwpVctl6id1kJHozIzuw==",
    ];

    /// <summary>
    /// ML-DSA-87 公钥（SPKI，Base64）：0 号平时用，1 号离线备份（2026-12-05 用 tools/new-agent-release-mldsa-key.mjs 生成，私钥和 ECDSA 的放在一起）。
    /// 还是 null 的位置当作"没配置"：用它签的一律不认（不会退回去只看 ECDSA）。
    /// </summary>
    private static readonly string?[] MlDsaKeys =
    [
        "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",
    ];

    /// <summary>单元测试看贴进来的公钥读不读得懂。</summary>
    internal static IReadOnlyList<string?> BuiltInMlDsaKeys => MlDsaKeys;

    /// <summary>签名里的版本号、用的哪把钥匙。KeyId 是 ECDSA 的钥匙；MlDsaKeyId 是 ML-DSA 的，第 1 版签名没有（null）。</summary>
    public sealed record Signed(string Version, int KeyId, int? MlDsaKeyId = null)
    {
        /// <summary>第 1 版（只有 ECDSA）的签名。</summary>
        public bool Legacy => MlDsaKeyId is null;

        public override string ToString() => Legacy
            ? $"版本 {Version}，ECDSA 钥匙 {KeyId}（第 1 版签名，只有 ECDSA）"
            : $"版本 {Version}，ECDSA 钥匙 {KeyId}，ML-DSA 钥匙 {MlDsaKeyId}";
    }

    /// <summary>单元测试另外认的钥匙（编号 → SPKI Base64）。编号和内置的重了不算数：内置的位置只用内置的钥匙。</summary>
    internal sealed record TestKeys(IReadOnlyDictionary<byte, string>? Ecdsa = null, IReadOnlyDictionary<byte, string>? MlDsa = null);

    /// <summary>核对文件末尾的签名；没有签名、签名不对都抛 <see cref="ReleaseSignatureException"/>（说明原因）。</summary>
    public static Signed Verify(string path)
    {
        using var file = File.OpenRead(path);
        return Verify(file);
    }

    public static Signed Verify(Stream file) => VerifyCore(file, null, AcceptLegacyV1);

    /// <summary>单元测试用：另外认几把测试钥匙，过渡期的规矩也可以换。程序里不调它。</summary>
    internal static Signed VerifyForTest(Stream file, TestKeys keys, bool acceptLegacyV1 = AcceptLegacyV1) => VerifyCore(file, keys, acceptLegacyV1);

    /// <summary>
    /// 自动升级时：签名有效，签名里的版本号和清单的一样，而且比现在的新（服务器被人拿下也不能塞别的程序进来、也不能拿签过名的旧版本冒充新版本）。
    /// 服务（ServiceUpdate）和按用户运行的（Updater）用同一个规矩。
    /// </summary>
    public static Signed VerifyUpdate(string path, string manifestVersion, string fromVersion)
    {
        var signed = Verify(path);
        if (signed.Version != manifestVersion) throw new ReleaseSignatureException($"签名里的版本是 {signed.Version}，清单说的是 {manifestVersion}");
        if (!UpdateManifest.IsNewer(signed.Version, fromVersion)) throw new ReleaseSignatureException($"签名里的版本 {signed.Version} 不比现在的 {fromVersion} 新");
        return signed;
    }

    /// <summary>
    /// 只读出签名里写的版本号：不核对签名、不算哈希，几十 MB 的文件也只读末尾几十字节。
    /// 只能拿来显示、决定要不要问人（双击新版本时看装好的系统服务是哪一版）；装不装照旧靠 <see cref="Verify(Stream)"/>，
    /// 安装程序会核对它自己拷进 Program Files 的那一份。
    /// </summary>
    public static string PeekVersion(Stream file)
    {
        var length = file.Length;
        if (length < MagicBytes) throw new ReleaseSignatureException("没有发布签名（文件太短）");
        var magic = Encoding.ASCII.GetString(ReadAt(file, length - MagicBytes, MagicBytes));
        var footerLength = magic switch
        {
            MagicV2 => V2Footer,
            MagicV1 => V1Footer,
            _ => throw new ReleaseSignatureException("没有发布签名"),
        };
        if (length < footerLength) throw new ReleaseSignatureException("没有发布签名（文件太短）");
        var footer = ReadAt(file, length - footerLength, footerLength);
        var versionLength = BinaryPrimitives.ReadUInt16LittleEndian(footer.AsSpan(0, 2));
        long signatures = magic == MagicV2
            ? BinaryPrimitives.ReadUInt16LittleEndian(footer.AsSpan(2, 2)) + BinaryPrimitives.ReadUInt16LittleEndian(footer.AsSpan(4, 2))
            : EcdsaSignatureBytes;
        var trailer = versionLength + signatures + footerLength;
        if (versionLength is 0 or > MaxVersionBytes || trailer > length) throw new ReleaseSignatureException("发布签名坏了");
        var bytes = ReadAt(file, length - trailer, versionLength);
        try { return new UTF8Encoding(false, true).GetString(bytes); }
        catch (DecoderFallbackException) { throw new ReleaseSignatureException("发布签名坏了（版本号不是 UTF-8）"); }
    }

    private static Signed VerifyCore(Stream file, TestKeys? extra, bool acceptLegacyV1)
    {
        var length = file.Length;
        if (length < MagicBytes) throw new ReleaseSignatureException("没有发布签名（文件太短）");
        var magic = new byte[MagicBytes];
        file.Seek(length - MagicBytes, SeekOrigin.Begin);
        file.ReadExactly(magic);
        return Encoding.ASCII.GetString(magic) switch
        {
            MagicV2 => VerifyV2(file, length, extra),
            MagicV1 when acceptLegacyV1 => VerifyV1(file, length, extra),
            MagicV1 => throw new ReleaseSignatureException("这是旧格式的发布签名（只有 ECDSA），现在只认 ECDSA + ML-DSA 双签名的版本"),
            _ => throw new ReleaseSignatureException("没有发布签名"),
        };
    }

    private static Signed VerifyV1(Stream file, long length, TestKeys? extra)
    {
        if (length < V1Footer + EcdsaSignatureBytes + 1) throw new ReleaseSignatureException("没有发布签名（文件太短）");
        var footer = ReadAt(file, length - V1Footer, V1Footer);
        var versionLength = BinaryPrimitives.ReadUInt16LittleEndian(footer);
        var keyId = footer[2];
        if (footer[3] != 1) throw new ReleaseSignatureException($"发布签名的格式 {footer[3]} 认不出来");
        var trailer = versionLength + EcdsaSignatureBytes + V1Footer;
        if (versionLength is 0 or > MaxVersionBytes || trailer > length) throw new ReleaseSignatureException("发布签名坏了");
        var payloadLength = length - trailer;
        var block = ReadAt(file, payloadLength, versionLength + EcdsaSignatureBytes);
        var version = Encoding.UTF8.GetString(block, 0, versionLength);
        var signature = block.AsSpan(versionLength, EcdsaSignatureBytes).ToArray();

        var message = MessageV1(version, HashPayload(file, payloadLength, HashAlgorithmName.SHA256));
        if (!VerifyEcdsa(Key(EcdsaKeys, extra?.Ecdsa, keyId, "ECDSA"), message, signature))
            throw new ReleaseSignatureException("发布签名不对（文件被改过，或者不是我们签的）");
        return new Signed(version, keyId);
    }

    private static Signed VerifyV2(Stream file, long length, TestKeys? extra)
    {
        if (length < V2Footer) throw new ReleaseSignatureException("没有发布签名（文件太短）");
        var footer = ReadAt(file, length - V2Footer, V2Footer);
        var versionLength = BinaryPrimitives.ReadUInt16LittleEndian(footer.AsSpan(0, 2));
        var ecdsaLength = BinaryPrimitives.ReadUInt16LittleEndian(footer.AsSpan(2, 2));
        var mlDsaLength = BinaryPrimitives.ReadUInt16LittleEndian(footer.AsSpan(4, 2));
        var ecdsaKeyId = footer[6];
        var mlDsaKeyId = footer[7];
        if (versionLength is 0 or > MaxVersionBytes || ecdsaLength != EcdsaSignatureBytes || mlDsaLength != MlDsaSignatureBytes)
            throw new ReleaseSignatureException("发布签名坏了（长度不对）");
        long trailer = versionLength + ecdsaLength + mlDsaLength + V2Footer;
        if (trailer > length) throw new ReleaseSignatureException("发布签名坏了（文件太短）");
        var payloadLength = length - trailer;
        var block = ReadAt(file, payloadLength, versionLength + ecdsaLength + mlDsaLength);
        string version;
        try { version = new UTF8Encoding(false, true).GetString(block, 0, versionLength); }
        catch (DecoderFallbackException) { throw new ReleaseSignatureException("发布签名坏了（版本号不是 UTF-8）"); }
        var ecdsaSignature = block.AsSpan(versionLength, ecdsaLength).ToArray();
        var mlDsaSignature = block.AsSpan(versionLength + ecdsaLength, mlDsaLength).ToArray();

        // 两把钥匙都先找到：哪一把不认识都不必再算哈希
        var ecdsaKey = Key(EcdsaKeys, extra?.Ecdsa, ecdsaKeyId, "ECDSA");
        var mlDsaKey = Key(MlDsaKeys, extra?.MlDsa, mlDsaKeyId, "ML-DSA");
        var message = MessageV2(version, HashPayload(file, payloadLength, HashAlgorithmName.SHA512));
        // 两个都要对，哪一个不对都不认
        if (!VerifyEcdsa(ecdsaKey, message, ecdsaSignature))
            throw new ReleaseSignatureException("发布签名不对：ECDSA 签名对不上（文件被改过，或者不是我们签的）");
        if (!VerifyMlDsa(mlDsaKey, message, mlDsaSignature))
            throw new ReleaseSignatureException("发布签名不对：ML-DSA 签名对不上（文件被改过，或者不是我们签的）");
        return new Signed(version, ecdsaKeyId, mlDsaKeyId);
    }

    /// <summary>内置的位置（0、1）只用内置的钥匙（还没配置就不认）；别的编号只有单元测试给的才认。</summary>
    private static string Key(IReadOnlyList<string?> builtIn, IReadOnlyDictionary<byte, string>? extra, byte keyId, string algorithm)
    {
        if (keyId < builtIn.Count)
            return builtIn[keyId] ?? throw new ReleaseSignatureException($"发布签名用的 {algorithm} 钥匙 {keyId} 在这个程序里还没有配置");
        return extra?.GetValueOrDefault(keyId) ?? throw new ReleaseSignatureException($"发布签名用的 {algorithm} 钥匙 {keyId} 不认识");
    }

    private static bool VerifyEcdsa(string spki, byte[] message, byte[] signature)
    {
        using var ecdsa = ECDsa.Create();
        ecdsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(spki), out _);
        return ecdsa.VerifyData(message, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }

    private static bool VerifyMlDsa(string spki, byte[] message, byte[] signature)
    {
        var signer = new MLDsaSigner(MLDsaParameters.ml_dsa_87, deterministic: false);
        signer.Init(false, MlDsaPublicKey(spki));
        signer.BlockUpdate(message, 0, message.Length);
        return signer.VerifySignature(signature);
    }

    /// <summary>ML-DSA-87 的 SPKI（RFC 9881：算法 id-ml-dsa-87、没有参数，后面是 2592 字节的公钥）；别的算法、多了少了一律不认。</summary>
    internal static MLDsaPublicKeyParameters MlDsaPublicKey(string spkiBase64)
    {
        var der = Convert.FromBase64String(spkiBase64);
        SubjectPublicKeyInfo info;
        try { info = SubjectPublicKeyInfo.GetInstance(Asn1Object.FromByteArray(der)); }
        catch (Exception ex) when (ex is IOException or ArgumentException or InvalidCastException) { throw new CryptographicException("ML-DSA 公钥读不懂", ex); }
        if (!NistObjectIdentifiers.id_ml_dsa_87.Equals(info.Algorithm.Algorithm) || info.Algorithm.Parameters is not null
            || !info.GetEncoded(Asn1Encodable.Der).AsSpan().SequenceEqual(der))
            throw new CryptographicException("不是 ML-DSA-87 公钥");
        try { return MLDsaPublicKeyParameters.FromEncoding(MLDsaParameters.ml_dsa_87, info.PublicKey.GetOctets()); }
        catch (ArgumentException ex) { throw new CryptographicException("ML-DSA-87 公钥长度不对", ex); }
    }

    private static byte[] ReadAt(Stream file, long offset, int count)
    {
        var bytes = new byte[count];
        file.Seek(offset, SeekOrigin.Begin);
        file.ReadExactly(bytes);
        return bytes;
    }

    private static byte[] HashPayload(Stream file, long payloadLength, HashAlgorithmName algorithm)
    {
        file.Seek(0, SeekOrigin.Begin);
        using var hash = IncrementalHash.CreateHash(algorithm);
        var buffer = new byte[1 << 16];
        for (var remaining = payloadLength; remaining > 0;)
        {
            var read = file.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
            if (read == 0) throw new InvalidDataException("文件读不完整");
            hash.AppendData(buffer, 0, read);
            remaining -= read;
        }
        return hash.GetHashAndReset();
    }

    /// <summary>第 1 版签名的内容。</summary>
    internal static byte[] MessageV1(string version, byte[] payloadSha256) => [.. Encoding.UTF8.GetBytes($"{DomainV1}{version}\n"), .. payloadSha256];

    /// <summary>第 2 版签名的内容（tools/sign-agent-release.mjs 照这个拼）：两个签名签的都是它。</summary>
    internal static byte[] MessageV2(string version, byte[] payloadSha512) => [.. Encoding.UTF8.GetBytes($"{DomainV2}{version}\n"), .. payloadSha512];
}

/// <summary>
/// 发布签名不让装：没有签名、签名不对、钥匙不认识，或者签名里的版本号和清单对不上 / 不比现在的新（Service/ServiceUpdate、Updater）。
/// 管理员诊断里单独算一类"签名"（UpdateCheckTrace），不混在"原因未知"里。
/// </summary>
internal sealed class ReleaseSignatureException(string message) : Exception(message);
