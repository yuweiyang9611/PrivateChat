namespace PrivateChat.Api.Domain;

/// <summary>
/// 网页上出的事（页面报错、进不了通话、更新 / 旧分片刷新）按"用户 + 日期 + 网页构建版本 + 浏览器 + 代码"计的数（<c>ClientEventService</c>）。
/// 只有固定形状的代码和次数，没有报错正文、页面地址。保留 30 天；跟着用户删。
/// </summary>
public class ClientEvent
{
    public long Id { get; set; }
    public Guid UserId { get; set; }
    /// <summary>服务器收到时的 UTC 日期。</summary>
    public DateOnly Day { get; set; }
    /// <summary>网页构建版本（12 位数字 yyyyMMddHHmm，或开发环境的 dev）。</summary>
    public string Build { get; set; } = "";
    /// <summary>浏览器牌子 + 大版本，最多 64 字。</summary>
    public string Browser { get; set; } = "";
    public string Platform { get; set; } = "";
    /// <summary>白名单形状的事件代码（<c>ClientEventSanitizer</c>），最多 120 字。</summary>
    public string Code { get; set; } = "";
    public int Count { get; set; }
    public DateTimeOffset FirstAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset LastAt { get; set; } = DateTimeOffset.UtcNow;
}
