using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Asn1;
using Org.BouncyCastle.Asn1.Nist;
using Org.BouncyCastle.Asn1.X509;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;
using PrivateChat.Agent;
using PrivateChat.Agent.Platform;

namespace PrivateChat.Api.Tests;

/// <summary>
/// 被控端的发布签名（exe 末尾附的那段，tools/sign-agent-release.mjs 签）：服务以 SYSTEM 运行，只装签过名的版本。
/// 这里用临时的钥匙照同样的格式签，看核对得对不对：
/// 第 2 版（ECDSA + ML-DSA-87）两个签名都对才认，哪一个坏了、换了钥匙、钥匙编号不对、版本号被改、末尾这段被截断或者长度乱写都不认；
/// 第 1 版（只有 ECDSA）只在过渡期的规矩允许时认。
/// </summary>
public class AgentReleaseSignatureTests
{
    private const byte TestKeyId = 7;
    private const byte OtherKeyId = 8;
    private const int V2Footer = 16;

    // 生成 ML-DSA-87 钥匙要一点时间：整个类共用两套
    private static readonly TestKeyPair Primary = TestKeyPair.Create();
    private static readonly TestKeyPair Other = TestKeyPair.Create();

    private sealed record TestKeyPair(ECDsa Ecdsa, MLDsaPrivateKeyParameters MlDsa, string EcdsaSpki, string MlDsaSpki)
    {
        public static TestKeyPair Create()
        {
            var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var generator = new MLDsaKeyPairGenerator();
            generator.Init(new MLDsaKeyGenerationParameters(new SecureRandom(), MLDsaParameters.ml_dsa_87));
            var pair = generator.GenerateKeyPair();
            var spki = new SubjectPublicKeyInfo(new AlgorithmIdentifier(NistObjectIdentifiers.id_ml_dsa_87), ((MLDsaPublicKeyParameters)pair.Public).GetEncoded());
            return new(ecdsa, (MLDsaPrivateKeyParameters)pair.Private,
                Convert.ToBase64String(ecdsa.ExportSubjectPublicKeyInfo()), Convert.ToBase64String(spki.GetEncoded(Asn1Encodable.Der)));
        }
    }

    /// <summary>测试钥匙：Primary 在 7 号，Other 在 8 号（两种算法一样）。</summary>
    private static ReleaseSignature.TestKeys Keys() => new(
        new Dictionary<byte, string> { [TestKeyId] = Primary.EcdsaSpki, [OtherKeyId] = Other.EcdsaSpki },
        new Dictionary<byte, string> { [TestKeyId] = Primary.MlDsaSpki, [OtherKeyId] = Other.MlDsaSpki });

    private static byte[] MlDsaSign(MLDsaPrivateKeyParameters key, byte[] message)
    {
        var signer = new MLDsaSigner(MLDsaParameters.ml_dsa_87, deterministic: false);
        signer.Init(true, new ParametersWithRandom(key, new SecureRandom()));
        signer.BlockUpdate(message, 0, message.Length);
        return signer.GenerateSignature();
    }

    private static byte[] EcdsaSign(ECDsa key, byte[] message)
        => key.SignData(message, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

    /// <summary>照 tools/sign-agent-release.mjs 的第 2 版格式附上签名。</summary>
    private static byte[] SignV2(byte[] payload, string version, TestKeyPair? ecdsaKey = null, TestKeyPair? mlDsaKey = null,
        byte ecdsaId = TestKeyId, byte mlDsaId = TestKeyId)
    {
        var message = ReleaseSignature.MessageV2(version, SHA512.HashData(payload));
        return TrailerV2(payload, Encoding.UTF8.GetBytes(version),
            EcdsaSign((ecdsaKey ?? Primary).Ecdsa, message), MlDsaSign((mlDsaKey ?? Primary).MlDsa, message), ecdsaId, mlDsaId);
    }

    private static byte[] TrailerV2(byte[] payload, byte[] version, byte[] ecdsa, byte[] mlDsa, byte ecdsaId = TestKeyId, byte mlDsaId = TestKeyId)
    {
        var footer = new byte[V2Footer];
        BinaryPrimitives.WriteUInt16LittleEndian(footer.AsSpan(0, 2), (ushort)version.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(footer.AsSpan(2, 2), (ushort)ecdsa.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(footer.AsSpan(4, 2), (ushort)mlDsa.Length);
        footer[6] = ecdsaId;
        footer[7] = mlDsaId;
        Encoding.ASCII.GetBytes("PCSIGN02").CopyTo(footer, 8);
        return [.. payload, .. version, .. ecdsa, .. mlDsa, .. footer];
    }

    /// <summary>第 1 版（只有 ECDSA）：0.8.x 的 tools/sign-agent-release.mjs 签的格式。</summary>
    private static byte[] SignV1(byte[] payload, string version, ECDsa key, byte keyId = TestKeyId)
        => TrailerV1(payload, version, EcdsaSign(key, ReleaseSignature.MessageV1(version, SHA256.HashData(payload))), keyId);

    private static byte[] TrailerV1(byte[] payload, string version, byte[] signature, byte keyId = TestKeyId)
    {
        var versionBytes = Encoding.UTF8.GetBytes(version);
        var tail = new byte[12];
        BitConverter.TryWriteBytes(tail.AsSpan(0, 2), (ushort)versionBytes.Length);
        tail[2] = keyId;
        tail[3] = 1;
        Encoding.ASCII.GetBytes("PCSIGN01").CopyTo(tail, 4);
        return [.. payload, .. versionBytes, .. signature, .. tail];
    }

    private static ReleaseSignature.Signed Verify(byte[] file, ReleaseSignature.TestKeys? keys = null, bool acceptLegacyV1 = true)
    {
        using var stream = new MemoryStream(file);
        return ReleaseSignature.VerifyForTest(stream, keys ?? Keys(), acceptLegacyV1);
    }

    private static ReleaseSignatureException Refused(byte[] file, ReleaseSignature.TestKeys? keys = null, bool acceptLegacyV1 = true)
        => Assert.Throws<ReleaseSignatureException>(() => Verify(file, keys, acceptLegacyV1));

    private static byte[] Payload(int size = 10_000) => RandomNumberGenerator.GetBytes(size);

    // ---- 只读版本号（双击新版本时看装好的系统服务是哪一版） ----

    [Fact]
    public void Peek_reads_the_version_of_both_formats_without_verifying()
    {
        using var v2 = new MemoryStream(SignV2(Payload(), "0.8.20"));
        Assert.Equal("0.8.20", ReleaseSignature.PeekVersion(v2));
        using var v1 = new MemoryStream(SignV1(Payload(), "0.8.15", Primary.Ecdsa));
        Assert.Equal("0.8.15", ReleaseSignature.PeekVersion(v1));
        // 不核对：签名坏了也照样读得出写的版本号（所以只能拿来显示和决定问不问）
        var broken = SignV1(Payload(), "0.8.14", Primary.Ecdsa);
        broken[0] ^= 1;
        using var tampered = new MemoryStream(broken);
        Assert.Equal("0.8.14", ReleaseSignature.PeekVersion(tampered));
    }

    [Fact]
    public void Peek_refuses_files_without_a_readable_signature()
    {
        using var plain = new MemoryStream(Payload());
        Assert.Throws<ReleaseSignatureException>(() => ReleaseSignature.PeekVersion(plain));
        var tooLong = TrailerV1(Payload(10), "0.8.20", new byte[64]);
        BitConverter.TryWriteBytes(tooLong.AsSpan(tooLong.Length - 12, 2), (ushort)60_000);
        using var bad = new MemoryStream(tooLong);
        Assert.Throws<ReleaseSignatureException>(() => ReleaseSignature.PeekVersion(bad));
    }

    // ---- 第 2 版：ECDSA + ML-DSA ----

    [Fact]
    public void A_v2_signed_file_is_accepted_with_its_version_and_both_key_ids()
    {
        var signed = Verify(SignV2(Payload(200_000), "0.9.0"), acceptLegacyV1: false);

        Assert.Equal(new ReleaseSignature.Signed("0.9.0", TestKeyId, TestKeyId), signed);
        Assert.False(signed.Legacy);
    }

    [Fact]
    public void Each_algorithm_records_its_own_key_slot()
    {
        var signed = Verify(SignV2(Payload(), "0.9.0", ecdsaKey: Primary, mlDsaKey: Other, ecdsaId: TestKeyId, mlDsaId: OtherKeyId));

        Assert.Equal(new ReleaseSignature.Signed("0.9.0", TestKeyId, OtherKeyId), signed);
    }

    [Fact]
    public void A_v2_fixture_from_the_node_signer_is_accepted()
    {
        // 跨实现：Node（OpenSSL 3.5）签的，BouncyCastle 验
        var keys = new ReleaseSignature.TestKeys(
            new Dictionary<byte, string> { [TestKeyId] = AgentReleaseSignatureVectors.EcdsaPublicKey },
            new Dictionary<byte, string> { [TestKeyId] = AgentReleaseSignatureVectors.MlDsaPublicKey });
        var file = Convert.FromBase64String(AgentReleaseSignatureVectors.SignedFile);

        Assert.Equal(new ReleaseSignature.Signed("1.2.3", TestKeyId, TestKeyId), Verify(file, keys, acceptLegacyV1: false));
        Assert.Equal(Encoding.UTF8.GetBytes(AgentReleaseSignatureVectors.PayloadText), file[..^(5 + 64 + 4627 + V2Footer)]);
        // 程序里内置的钥匙不认测试钥匙签的
        using var stream = new MemoryStream(file);
        Assert.Throws<ReleaseSignatureException>(() => ReleaseSignature.Verify(stream));
        // 内容改一个字节就不认
        file[3] ^= 1;
        Refused(file, keys);
    }

    [Fact]
    public void A_broken_ecdsa_signature_is_refused_even_if_ml_dsa_is_fine()
    {
        var file = SignV2(Payload(), "0.9.0");
        file[^(V2Footer + 4627 + 10)] ^= 1; // ECDSA 签名里的一个字节

        Assert.Contains("ECDSA", Refused(file).Message);
    }

    [Fact]
    public void A_broken_ml_dsa_signature_is_refused_even_if_ecdsa_is_fine()
    {
        var file = SignV2(Payload(), "0.9.0");
        file[^(V2Footer + 100)] ^= 1; // ML-DSA 签名里的一个字节

        Assert.Contains("ML-DSA", Refused(file).Message);
    }

    [Fact]
    public void Either_signature_from_another_key_is_refused()
    {
        // 签名本身是对的，只是不是末尾写的那把钥匙签的
        Assert.Contains("ECDSA", Refused(SignV2(Payload(), "0.9.0", ecdsaKey: Other)).Message);
        Assert.Contains("ML-DSA", Refused(SignV2(Payload(), "0.9.0", mlDsaKey: Other)).Message);
    }

    [Fact]
    public void A_wrong_key_slot_is_refused()
    {
        // 用 7 号签，末尾写成 8 号（8 号也是认识的钥匙）
        Refused(SignV2(Payload(), "0.9.0", ecdsaId: OtherKeyId));
        Refused(SignV2(Payload(), "0.9.0", mlDsaId: OtherKeyId));
        // 不认识的编号
        Assert.Contains("不认识", Refused(SignV2(Payload(), "0.9.0", ecdsaId: 9)).Message);
        Assert.Contains("不认识", Refused(SignV2(Payload(), "0.9.0", mlDsaId: 9)).Message);
    }

    [Theory]
    [InlineData((byte)0)]
    [InlineData((byte)1)]
    public void Built_in_slots_ignore_test_keys(byte keyId)
    {
        // 0、1 号只用编进程序的钥匙：测试（或者别的什么）给的同号钥匙不算数
        var keys = Keys();
        var ecdsa = new Dictionary<byte, string>(keys.Ecdsa!) { [keyId] = Primary.EcdsaSpki };
        var mlDsa = new Dictionary<byte, string>(keys.MlDsa!) { [keyId] = Primary.MlDsaSpki };
        var withBuiltInIds = new ReleaseSignature.TestKeys(ecdsa, mlDsa);

        Assert.Contains("签名不对", Refused(SignV2(Payload(1000), "0.9.0", ecdsaId: keyId), withBuiltInIds).Message);
        Refused(SignV2(Payload(1000), "0.9.0", mlDsaId: keyId), withBuiltInIds);
        Refused(SignV1(Payload(1000), "0.9.0", Primary.Ecdsa, keyId), withBuiltInIds);
    }

    [Fact]
    public void Changing_any_byte_of_the_program_breaks_the_signature()
    {
        var file = SignV2(Payload(), "0.9.0");
        file[1234] ^= 1;

        Refused(file);
    }

    [Fact]
    public void Rewriting_the_version_in_the_trailer_breaks_the_signature()
    {
        // 服务器拿签过名的旧版本冒充新版本：版本号签在里面，改了就不认
        var file = SignV2(Payload(), "0.9.0");
        Encoding.UTF8.GetBytes("0.9.9").CopyTo(file, file.Length - V2Footer - 4627 - 64 - 5);

        Refused(file);
    }

    [Fact]
    public void Stripping_the_ml_dsa_signature_does_not_turn_it_into_a_v1_signature()
    {
        // 拿第 2 版里的 ECDSA 签名拼一个第 1 版：签的内容不一样（前缀 v1/v2、SHA-256/SHA-512），不认
        var payload = Payload();
        var v2 = SignV2(payload, "0.9.0");
        var ecdsa = v2.AsSpan(payload.Length + 5, 64).ToArray();

        Refused(TrailerV1(payload, "0.9.0", ecdsa));
        // ML-DSA 那段长度写成 0：不认
        Refused(TrailerV2(payload, Encoding.UTF8.GetBytes("0.9.0"), ecdsa, []));
    }

    [Fact]
    public void Truncated_or_garbage_trailers_are_refused()
    {
        var payload = Payload();
        var good = SignV2(payload, "0.9.0");

        Refused(Payload());
        Refused([1, 2, 3]);
        Refused(Encoding.ASCII.GetBytes("PCSIGN02"));
        Refused([.. new byte[V2Footer - 8], .. Encoding.ASCII.GetBytes("PCSIGN02")]);
        // 从中间截掉一段（最后 16 字节还在）
        Refused([.. good[..(good.Length - V2Footer - 200)], .. good[^V2Footer..]]);
        // 只剩末尾
        Refused(good[^(V2Footer + 100)..]);

        // 末尾的长度乱写
        void Footer(int offset, ushort value)
        {
            var file = (byte[])good.Clone();
            BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(file.Length - V2Footer + offset, 2), value);
            Refused(file);
        }
        Footer(0, 0);       // 版本号长度 0
        Footer(0, 65);      // 版本号太长
        Footer(0, 6);       // 版本号长度差一个
        Footer(2, 63);      // ECDSA 签名不是 64 字节
        Footer(2, 65);
        Footer(4, 4626);    // ML-DSA 签名不是 4627 字节
        Footer(4, 0);
        Footer(4, ushort.MaxValue);

        // 版本号不是 UTF-8
        var ecdsa = good.AsSpan(payload.Length + 5, 64).ToArray();
        var mlDsa = good.AsSpan(payload.Length + 5 + 64, 4627).ToArray();
        Refused(TrailerV2(payload, [0xff, 0xfe, 0x2e], ecdsa, mlDsa));
        // 魔数差一个字母
        var magic = (byte[])good.Clone();
        magic[^1] = (byte)'3';
        Assert.Equal("没有发布签名", Refused(magic).Message);
    }

    [Fact]
    public void Ml_dsa_keys_must_be_ml_dsa_87()
    {
        Assert.NotNull(ReleaseSignature.MlDsaPublicKey(Primary.MlDsaSpki));
        Assert.Throws<CryptographicException>(() => ReleaseSignature.MlDsaPublicKey(Primary.EcdsaSpki));
        var generator = new MLDsaKeyPairGenerator();
        generator.Init(new MLDsaKeyGenerationParameters(new SecureRandom(), MLDsaParameters.ml_dsa_65));
        var ml65 = (MLDsaPublicKeyParameters)generator.GenerateKeyPair().Public;
        var spki65 = new SubjectPublicKeyInfo(new AlgorithmIdentifier(NistObjectIdentifiers.id_ml_dsa_65), ml65.GetEncoded());
        Assert.Throws<CryptographicException>(() => ReleaseSignature.MlDsaPublicKey(Convert.ToBase64String(spki65.GetEncoded(Asn1Encodable.Der))));
        // 87 的算法号配 65 的公钥长度
        var mismatched = new SubjectPublicKeyInfo(new AlgorithmIdentifier(NistObjectIdentifiers.id_ml_dsa_87), ml65.GetEncoded());
        Assert.Throws<CryptographicException>(() => ReleaseSignature.MlDsaPublicKey(Convert.ToBase64String(mismatched.GetEncoded(Asn1Encodable.Der))));
    }

    [Fact]
    public void Built_in_ml_dsa_keys_are_valid_or_still_placeholders()
    {
        // 公钥贴错了（多了少了、贴成别的算法）在这里就能看出来；还是 null 的位置签了也不认（见 Built_in_slots_ignore_test_keys）
        Assert.Equal(2, ReleaseSignature.BuiltInMlDsaKeys.Count);
        foreach (var key in ReleaseSignature.BuiltInMlDsaKeys)
            if (key is not null) Assert.NotNull(ReleaseSignature.MlDsaPublicKey(key));
    }

    // ---- 第 1 版：只有 ECDSA，过渡期还认 ----

    [Fact]
    public void A_v1_signed_file_is_accepted_only_while_the_transition_policy_allows_it()
    {
        var file = SignV1(Payload(200_000), "0.9.0", Primary.Ecdsa);

        var signed = Verify(file, acceptLegacyV1: true);
        Assert.Equal(new ReleaseSignature.Signed("0.9.0", TestKeyId), signed);
        Assert.True(signed.Legacy);
        Assert.Contains("旧格式", Refused(file, acceptLegacyV1: false).Message);
    }

    [Fact]
    public void A_v1_reference_fixture_from_the_old_node_signer_follows_the_policy()
    {
        // 0.8.x 的 tools/sign-agent-release.mjs 签的普通文本。只保存测试公钥和签名结果。
        var keys = new ReleaseSignature.TestKeys(
            new Dictionary<byte, string> { [TestKeyId] = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAETSmXeO3A2qVkFubUmZb3FI8Krlnt79w+zw0YbfVOKBPZ8Mps2VHqh+1alW+nNFjAcOYSXzIjdNEgomX3VMMQ3Q==" });
        var file = Convert.FromBase64String("UHJpdmF0ZUNoYXQgcmVsZWFzZSB2ZXJpZmljYXRpb24gdGVzdCBmaXh0dXJlCjEuMi4zkSGx0mVzsF6pI6DU1Ytt3iI4isU7cMIRc77LwvpMoqapxRFEHKAyEL052WPNxiqhSu+iJUA3e4Tob2ekIJYZOQUABwFQQ1NJR04wMQ==");

        Assert.Equal(new ReleaseSignature.Signed("1.2.3", TestKeyId), Verify(file, keys, acceptLegacyV1: true));
        Refused(file, keys, acceptLegacyV1: false);
        using var stream = new MemoryStream(file);
        Assert.Throws<ReleaseSignatureException>(() => ReleaseSignature.Verify(stream));
    }

    [Fact]
    public void V1_files_still_reject_tampering_unknown_keys_and_bad_trailers()
    {
        var file = SignV1(Payload(), "0.9.0", Primary.Ecdsa);
        file[1234] ^= 1;
        Refused(file);

        var rewritten = SignV1(Payload(), "0.9.0", Primary.Ecdsa);
        Encoding.UTF8.GetBytes("0.9.9").CopyTo(rewritten, rewritten.Length - 12 - 64 - 5);
        Refused(rewritten);

        Refused(SignV1(Payload(), "0.9.0", Other.Ecdsa));
        Refused(SignV1(Payload(), "0.9.0", Primary.Ecdsa, keyId: 9));
        Refused(Encoding.ASCII.GetBytes("PCSIGN01"));
        var format = SignV1(Payload(), "0.9.0", Primary.Ecdsa);
        format[^9] = 2;
        Refused(format);
    }
}

/// <summary>服务起子进程、写服务命令行时的引号：子进程按 CommandLineToArgvW 的规矩拆出来的参数要和原来的一模一样。</summary>
public class AgentCommandLineTests
{
    [Theory]
    [InlineData("plain")]
    [InlineData("")]
    [InlineData("with space")]
    [InlineData(@"C:\Program Files\PrivateChat\Agent\PrivateChat.Agent.exe")]
    [InlineData(@"C:\ProgramData\PrivateChat\Agent\logs\")]
    [InlineData(@"ends with backslash\")]
    [InlineData("say \"hi\"")]
    [InlineData(@"tricky\""quote")]
    [InlineData(@"\\server\share\dir with space\")]
    [InlineData("tab\there")]
    [InlineData("中文 路径")]
    public void Every_argument_round_trips(string arg)
    {
        var line = CommandLines.Build(@"C:\x\a.exe", [arg, "--next"]);

        Assert.Equal([@"C:\x\a.exe", arg, "--next"], Parse(line));
    }

    /// <summary>CommandLineToArgvW（参数部分）的规矩：2n 个反斜杠 + 引号 → n 个反斜杠、引号开关；2n+1 个 → n 个反斜杠 + 字面引号；别的反斜杠原样。</summary>
    private static List<string> Parse(string line)
    {
        var args = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;
        var hasArg = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (c == '\\')
            {
                var count = 0;
                while (i < line.Length && line[i] == '\\')
                {
                    count++;
                    i++;
                }
                if (i < line.Length && line[i] == '"')
                {
                    current.Append('\\', count / 2);
                    if (count % 2 == 1) current.Append('"');
                    else inQuotes = !inQuotes;
                }
                else
                {
                    current.Append('\\', count);
                    i--;
                }
                hasArg = true;
            }
            else if (c == '"')
            {
                inQuotes = !inQuotes;
                hasArg = true;
            }
            else if (!inQuotes && (c == ' ' || c == '\t'))
            {
                if (hasArg) args.Add(current.ToString());
                current.Clear();
                hasArg = false;
            }
            else
            {
                current.Append(c);
                hasArg = true;
            }
        }
        if (hasArg) args.Add(current.ToString());
        return args;
    }
}
