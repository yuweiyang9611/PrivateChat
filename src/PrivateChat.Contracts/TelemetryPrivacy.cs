using System.Net;
using System.Text.RegularExpressions;

namespace PrivateChat.Contracts.Remote;

public static partial class TelemetryPrivacy
{
    // 自由说明只应来自程序自身。若带路径、文件名、URL 或 SDP，整条隐去，
    // 避免空格、引号或换行把用户名和文件名拆开后漏出一截。
    [GeneratedRegex("""[\\/]|(?:^|\s)[a-z]=|candidate:|\.\p{L}|(?<![a-z0-9_])[a-z]:[^\s\\/:]|(?<![a-z0-9_])(?:[0-9]{1,3}\.){3}[0-9]{1,3}(?![a-z0-9_])""", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex PrivateDetail();

    // 只取可能的 IPv6 地址本体（% 区域号不影响判定）。交给 IPAddress 核对压缩和组数，避免误删 12:34:56。
    // 带 IPv4 后缀的地址由上面的 IPv4 规则识别。
    [GeneratedRegex("""
        (?<![a-z0-9_])
        (?:
            (?:[0-9a-f]{1,4}:){7}[0-9a-f]{1,4}
          | (?:[0-9a-f]{1,4}(?::[0-9a-f]{1,4}){0,6})? ::
            (?:[0-9a-f]{1,4}(?::[0-9a-f]{1,4}){0,6})?
        )
        (?![a-z0-9_])
        """, RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.IgnorePatternWhitespace)]
    private static partial Regex IPv6Candidate();

    [GeneratedRegex(@"\A(?:看输入桌面时出错|截屏被拒（桌面复制说是安全桌面），系统却说是平常的桌面|控制台不是工作进程所在的会话|问不到会话的锁屏标志和连接状态（WTSSessionInfoEx），单独问到的连接状态是 [0-9]{1,2}|问不到会话的连接状态|会话不是 Active（断开了）|打不开输入桌面|问不到锁屏标志（输入桌面 (?:Default|Winlogon|Screen-saver|Disconnect|其他)）|没见过的输入桌面 (?:Default|Winlogon|Screen-saver|Disconnect|其他))\z", RegexOptions.CultureInvariant)]
    private static partial Regex UnknownCause();

    public static bool IsUnknownCause(string cause) => UnknownCause().IsMatch(cause);

    [GeneratedRegex(@"[\p{Cc}\p{Cf}]", RegexOptions.CultureInvariant)]
    private static partial Regex ControlCharacters();

    public static string ScrubDiagnostic(string text)
    {
        if (PrivateDetail().IsMatch(text.Replace("ICE/DTLS", "ICE DTLS", StringComparison.Ordinal))) return "<已脱敏>";
        foreach (var candidate in IPv6Candidate().EnumerateMatches(text))
            if (IPAddress.TryParse(text.AsSpan(candidate.Index, candidate.Length), out _)) return "<已脱敏>";
        return ControlCharacters().Replace(text, " ");
    }
}
