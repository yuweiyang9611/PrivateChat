namespace PrivateChat.Agent;

/// <summary>被控端自己弹的"正在更新"小窗口显示到哪一步（自动升级时；托盘里手动"检查更新"有它自己的窗口）。</summary>
/// <remarks>Waiting：新版本已经下载好、核对过了，正赶上有人远程，远程结束后自动换上（2026-12-05 加）。</remarks>
public enum UpdateDisplayStage { Downloading, Verifying, Installing, Failed, Done, Waiting }

/// <summary>
/// "正在更新"小窗口要显示的东西。Version：要升到的版本（Done 时是已经升到的版本）；Bytes / Total：下载了多少 / 一共多少字节；
/// BytesPerSecond：最近的下载速度；Failure：失败时给人看的一句原因（Stage = Failed 时才有）。
/// </summary>
public sealed record UpdateDisplay(string Version, UpdateDisplayStage Stage, long Bytes = 0, long Total = 0, long? BytesPerSecond = null, string? Failure = null);
