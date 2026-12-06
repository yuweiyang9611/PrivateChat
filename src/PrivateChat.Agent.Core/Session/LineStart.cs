using PrivateChat.Agent.Video;

namespace PrivateChat.Agent.Session;

/// <summary>
/// 快速线路刚接通、控制端还没在上面出画面的这一段：画面先编小一点。
/// 弱网上（2026-12-05 那台电脑：控制端到 Cloudflare 那一段丢包多）第一个关键帧要一轮一轮地补包，
/// 1920×1080 的整屏关键帧最糊也有 60 KB 上下（五十来个包），控制端要 12 秒才出第一帧；
/// 先按不超过 960×600、预算 24 KB（二十来个包）编，第一帧早到、早确认。
/// 控制端说收到画面以后回到正常的大小（编码器按原来的设置重建，从关键帧接着发，之后照常补清晰）。
/// 这一段中继上也是这个小画面（两条线路共用一个编码器）：好的网络上这一段一两秒就过去了。
/// </summary>
public static class LineStart
{
    public const int MaxWidth = 960;
    public const int MaxHeight = 600;
    /// <summary>这一段每帧（含关键帧）最多花这么多字节。</summary>
    public const int BudgetBytes = 24_000;
    /// <summary>只能按固定码率编的电脑上：这一段码率不超过这么多。</summary>
    public const int MaxKbps = 400;

    /// <summary>这一段用的大小：本来的大小和"屏幕等比缩到 960×600 以内"里小的那个（本来就更小的不动）。</summary>
    public static (int Width, int Height) Size((int Width, int Height) normal, int screenWidth, int screenHeight)
    {
        var small = FrameGeometry.Fit(screenWidth, screenHeight, MaxWidth, MaxHeight);
        return (long)small.Width * small.Height < (long)normal.Width * normal.Height ? small : normal;
    }

    public static int Budget(int bytes) => Math.Min(bytes, BudgetBytes);

    public static int Kbps(int kbps) => Math.Min(kbps, MaxKbps);
}
