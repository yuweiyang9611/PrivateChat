using System.Text;
using System.Text.RegularExpressions;

namespace PrivateChat.Api.Features.Telemetry;

/// <summary>
/// 网页上报的页面事件进库前的清理（纯函数）。只认固定形状的代码，别的整条丢掉——
/// 不让报错正文、页面地址、文件路径之类的任意文字混进来。
/// </summary>
public static partial class ClientEventSanitizer
{
    public const int MaxCodeLength = 120;
    public const int MaxBuildLength = 16;
    public const int MaxTextLength = 64;
    public const int MaxCount = 10_000;

    // 类名只许字母数字；文件名是我们自己打包出来的 js（字母数字、点、下划线、连字符，不带路径）；行列是数字
    [GeneratedRegex(@"^js-error:[A-Za-z0-9]{1,40}(?:@(?<file>[A-Za-z0-9._-]{4,60}):[0-9]{1,7}:[0-9]{1,7})?\z")]
    private static partial Regex JsError();

    [GeneratedRegex(@"^unhandled-rejection:[A-Za-z0-9]{1,40}\z")]
    private static partial Regex UnhandledRejection();

    [GeneratedRegex(@"^call-prejoin:(?:denied|not-found|busy|unsupported|unknown|offline|http-?[0-9]{3})\z")]
    private static partial Regex CallPrejoin();

    [GeneratedRegex(@"^pwa:(?:deferred-busy|applied|stale-reload|stale-cooldown|stale-busy)\z")]
    private static partial Regex Pwa();

    [GeneratedRegex(@"^(?:[0-9]{12}|dev)\z")]
    private static partial Regex Build();

    /// <summary>白名单里的代码原样返回，别的返回 null（整条丢掉）。</summary>
    public static string? Code(string? code)
    {
        if (string.IsNullOrEmpty(code) || code.Length > MaxCodeLength) return null;
        var m = JsError().Match(code);
        if (m.Success)
        {
            if (!m.Groups["file"].Success) return code;
            var file = m.Groups["file"].Value;
            // 只收 .js 文件名；".." 之类不像打包出来的名字
            return file.EndsWith(".js", StringComparison.Ordinal) && !file.Contains("..", StringComparison.Ordinal) ? code : null;
        }
        return UnhandledRejection().IsMatch(code) || CallPrejoin().IsMatch(code) || Pwa().IsMatch(code) ? code : null;
    }

    /// <summary>1–10000。</summary>
    public static int Count(int count) => Math.Clamp(count, 1, MaxCount);

    /// <summary>12 位数字或 dev；别的（旧页面没带、乱填的）记成 unknown。</summary>
    public static string BuildOf(string? build) => build is not null && Build().IsMatch(build) ? build : "unknown";

    /// <summary>去控制字符、收尾空白，截到 max 个字符（不拆开代理对）。</summary>
    public static string Text(string? value, int max = MaxTextLength)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var sb = new StringBuilder(Math.Min(value.Length, max));
        foreach (var ch in value)
        {
            if (char.IsControl(ch)) continue;
            if (sb.Length >= max) break;
            sb.Append(ch);
        }
        if (sb.Length > 0 && char.IsHighSurrogate(sb[^1])) sb.Length--;
        return sb.ToString().Trim();
    }
}
