using System.Text.RegularExpressions;

namespace PrivateChat.Agent;

/// <summary>
/// 量这台电脑到服务器的连接用的是哪种密钥交换（后量子迁移第 0 期，docs/DESIGN.md"远程协助遥测"）：
/// 服务器在 Cloudflare 后面时，Cloudflare 的 <see cref="TracePath"/> 会回一段 key=value 文本，其中 kex= 就是这条连接协商出的组，
/// 比如 X25519MLKEM768（后量子混合）、X25519（经典）。不经 Cloudflare 的服务器回的是别的东西（网页、404），就当没量到。
/// </summary>
public static partial class KeyExchange
{
    public const string TracePath = "/cdn-cgi/trace";
    /// <summary>服务器地址是 http：没有加密，也就没有密钥交换。</summary>
    public const string Plaintext = "none";
    /// <summary>只读这么多：trace 本身只有两三百字节，再多就不是它。</summary>
    public const int MaxTraceBytes = 4096;

    [GeneratedRegex("^[A-Za-z0-9_-]{1,40}$")]
    private static partial Regex Name();

    /// <summary>trace 正文里的 kex=；没有这一行、值不像一个组名时返回 null。</summary>
    public static string? FromTrace(string body)
    {
        foreach (var raw in body.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (!line.StartsWith("kex=", StringComparison.Ordinal)) continue;
            var value = line[4..].Trim();
            return Name().IsMatch(value) ? value : null;
        }
        return null;
    }
}
