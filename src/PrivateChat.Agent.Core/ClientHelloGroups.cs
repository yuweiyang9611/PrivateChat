using System.Buffers.Binary;

namespace PrivateChat.Agent;

/// <summary>
/// 读 TLS 的 ClientHello：只取 supported_groups（客户端愿意用的密钥交换组）。
/// 用来看 Windows 自带的 TLS 有没有开后量子混合组（<see cref="PostQuantumTls.PreferredGroup"/>）：
/// 让系统 TLS 往本机回环上发一次握手，看它报了哪些组（被控端的 SystemTlsProbe）。
/// </summary>
public static class ClientHelloGroups
{
    private const byte Handshake = 22;
    private const byte ClientHelloType = 1;
    private const ushort SupportedGroupsExtension = 10;

    /// <summary>一条完整的 TLS 记录需要多少字节（不够 5 字节、不是握手记录时返回 null）。</summary>
    public static int? RecordLength(ReadOnlySpan<byte> data)
        => data.Length >= 5 && data[0] == Handshake ? 5 + BinaryPrimitives.ReadUInt16BigEndian(data[3..5]) : null;

    /// <summary>ClientHello 记录里 supported_groups 的列表；不是 ClientHello、格式不对、被截断都返回 null，没有这个扩展返回空表。</summary>
    public static IReadOnlyList<int>? SupportedGroups(ReadOnlySpan<byte> record)
    {
        try
        {
            if (RecordLength(record) is not { } length || record.Length < length) return null;
            var body = record[5..length];
            if (body[0] != ClientHelloType) return null;
            var helloLength = (body[1] << 16) | (body[2] << 8) | body[3];
            var hello = body.Slice(4, helloLength);
            var at = 2 + 32; // 版本、随机数
            at += 1 + hello[at]; // 会话 ID
            at += 2 + BinaryPrimitives.ReadUInt16BigEndian(hello[at..]); // 加密套件
            at += 1 + hello[at]; // 压缩方法
            if (at == hello.Length) return [];
            var extensions = hello.Slice(at + 2, BinaryPrimitives.ReadUInt16BigEndian(hello[at..]));
            while (extensions.Length >= 4)
            {
                var type = BinaryPrimitives.ReadUInt16BigEndian(extensions);
                var data = extensions.Slice(4, BinaryPrimitives.ReadUInt16BigEndian(extensions[2..]));
                if (type == SupportedGroupsExtension)
                {
                    var list = data.Slice(2, BinaryPrimitives.ReadUInt16BigEndian(data));
                    if (list.Length % 2 != 0) return null;
                    var groups = new int[list.Length / 2];
                    for (var i = 0; i < groups.Length; i++) groups[i] = BinaryPrimitives.ReadUInt16BigEndian(list[(i * 2)..]);
                    return groups;
                }
                extensions = extensions[(4 + data.Length)..];
            }
            return extensions.Length == 0 ? [] : null;
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or IndexOutOfRangeException)
        {
            // 长度字段指到了外面：截断的、或者根本不是 ClientHello
            return null;
        }
    }
}
