using System.Text.Json;

namespace PrivateChat.Agent;

/// <summary>
/// 安装包断点续传留在 .part 旁边的记号（"PrivateChat.Agent-版本.exe.part.json"）：这个 .part 是照哪份清单下的（版本 + SHA-256 + 大小），
/// 以及当初从头下时服务器给的 ETag / Last-Modified（续传时放进 If-Range：服务器上的文件换了，服务器就会整份重发，不会把两个文件拼在一起）。
/// 清单变了（同一个版本号重新发布也算）就不认，从头下。进程重启以后也照样认，所以断网、超时、取消都不删 .part。
/// 拼错了也不怕：下完照样核对清单里的 SHA-256 和发布签名，对不上就删掉重下。
/// </summary>
public sealed record PartialDownload(string Version, string Sha256, long Size, string? ETag = null, string? LastModified = null)
{
    /// <summary>记号文件名 = .part 文件名 + 这个后缀。</summary>
    public const string Suffix = ".json";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static PartialDownload For(UpdateManifest manifest, string? etag, string? lastModified)
        => new(manifest.Version, manifest.Sha256, manifest.Size, string.IsNullOrWhiteSpace(etag) ? null : etag.Trim(),
            string.IsNullOrWhiteSpace(lastModified) ? null : lastModified.Trim());

    public bool Matches(UpdateManifest manifest)
        => Version == manifest.Version && string.Equals(Sha256, manifest.Sha256, StringComparison.OrdinalIgnoreCase) && Size == manifest.Size;

    /// <summary>
    /// 续传时 If-Range 放什么：有强 ETag 用 ETag（规范不许放弱的），没有就用 Last-Modified 原样；都没有返回 null
    /// （照样带 Range 续传，最后的 SHA-256 兜底）。
    /// </summary>
    public string? IfRange => ETag is { } tag && !UpdateResume.IsWeak(tag) ? tag : LastModified;

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    /// <summary>读不懂、字段不全、写坏了（写到一半断电）的一律 null：当没有记号，从头下。</summary>
    public static PartialDownload? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var state = JsonSerializer.Deserialize<PartialDownload>(json, Json);
            return state is { Version.Length: > 0, Sha256.Length: 64, Size: > 0 and <= UpdateManifest.MaxSize } ? state : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>服务器对这次下载请求的回答该怎么处理（<see cref="UpdateResume.Decide"/>）。</summary>
public enum ResumeAction
{
    /// <summary>206，正好从请求的位置发到文件末尾：接在 .part 后面写。</summary>
    Append,
    /// <summary>200：发的是整个文件（本来就是从头下，或者服务器不认续传 / If-Range 没对上）：.part 清空，从头写。</summary>
    StartOver,
    /// <summary>续传对不上（416、Content-Range 不是请求的那一段、ETag 变了）：丢掉 .part，马上重新整份请求（不算失败）。</summary>
    Discard,
    /// <summary>别的状态码：这次失败，.part 留着下次接着下。</summary>
    Fail,
}

/// <summary>安装包断点续传的规则（下载本身在 Updater 里）。</summary>
public static class UpdateResume
{
    /// <summary>
    /// 本机的 .part 有多少字节能接着用：记号对得上这份清单、长度不超过清单里的大小才算，否则 0（从头下）。
    /// 正好等于清单大小：上次下完了还没来得及核对（进程退出了），不用再连网，直接核对。
    /// </summary>
    public static long Usable(PartialDownload? state, UpdateManifest manifest, long partialLength)
        => state is not null && state.Matches(manifest) && partialLength > 0 && partialLength <= manifest.Size ? partialLength : 0;

    /// <param name="status">HTTP 状态码。</param>
    /// <param name="offset">这次请求从哪个字节开始要（0 = 没带 Range，整份要）。</param>
    /// <param name="expected">清单里的文件大小。</param>
    /// <param name="rangeFrom">回答的 Content-Range 起点（没有 Content-Range 时 null）。</param>
    /// <param name="rangeTo">Content-Range 终点（含）。</param>
    /// <param name="rangeLength">Content-Range 里的文件总长（"*" 时 null）。</param>
    /// <param name="contentLength">这次回答正文的长度（没有时 null）。</param>
    /// <param name="storedETag">记号里存的 ETag（当初从头下时服务器给的）。</param>
    /// <param name="responseETag">这次回答的 ETag。</param>
    public static ResumeAction Decide(int status, long offset, long expected, long? rangeFrom, long? rangeTo, long? rangeLength,
        long? contentLength, string? storedETag, string? responseETag)
    {
        if (status == 200) return ResumeAction.StartOver;
        if (offset <= 0) return ResumeAction.Fail; // 没要一段却回了 206、或者别的状态码
        if (status == 416) return ResumeAction.Discard;
        if (status != 206) return ResumeAction.Fail;
        if (rangeFrom != offset || rangeTo != expected - 1) return ResumeAction.Discard;
        if (rangeLength is { } total && total != expected) return ResumeAction.Discard;
        if (contentLength is { } length && length != expected - offset) return ResumeAction.Discard;
        // 服务器不理 If-Range、只认 Range 时多一道保险。按弱比较（不看 W/）：CDN 有时把强 ETag 改成弱的，内容没变
        if (storedETag is not null && responseETag is not null && Opaque(storedETag) != Opaque(responseETag)) return ResumeAction.Discard;
        return ResumeAction.Append;
    }

    public static bool IsWeak(string etag) => etag.TrimStart().StartsWith("W/", StringComparison.Ordinal);

    private static string Opaque(string etag)
    {
        var tag = etag.Trim();
        return IsWeak(tag) ? tag[2..] : tag;
    }
}
