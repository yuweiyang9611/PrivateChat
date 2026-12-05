using System.Globalization;

namespace PrivateChat.Agent.Ui;

/// <summary>"正在更新"小窗口的三行字：标题、主行、补充（补充可以没有）。</summary>
internal readonly record struct UpdateDisplayLines(string Title, string Main, string? Detail);

/// <summary>
/// 自动升级时"正在更新"小窗口（托盘界面 TrayUi.AutoUpdate）上的字和托盘提示。给电脑前的人看：话直白，不出现 SHA-256、签名这些词。
/// 失败原因按 <see cref="Telemetry.UpdateCheckTrace.Classify"/> 的分类来（和报给管理员的是同一个分类）。
/// </summary>
internal static class UpdateDisplayText
{
    public const string Caption = "PrivateChat 远程协助 · 自动更新";

    /// <summary>这次检查被叫停了（比如服务器设置刚改过）。</summary>
    public const string StoppedReason = "这次先停下了，稍后会自动再试";

    /// <summary>失败时给人看的一句原因（填进 <see cref="UpdateDisplay.Failure"/>，主行显示成"更新没有完成：{原因}"）。</summary>
    public static string FailureReason(string? errorCode) => errorCode switch
    {
        "network" => "网络断了，稍后会自动再试",
        "timeout" => "下载太慢、超时了，稍后会自动再试",
        "integrity" or "signature" => "下载到的安装包不对，稍后会自动再试",
        "storage" => "安装包存不下（硬盘可能满了），稍后会自动再试",
        "permission" => "没有权限下载或保存新版本，稍后会自动再试",
        "server" or "invalidManifest" => "服务器出了点问题，稍后会自动再试",
        "launch" => "没能换上新版本，还在用原来的版本，稍后会自动再试",
        _ => "出了点意外，稍后会自动再试",
    };

    public static UpdateDisplayLines Lines(UpdateDisplay d) => d.Stage switch
    {
        UpdateDisplayStage.Downloading => new(Title(d), Transfer(d), "下载完会自动换上新版本，远程协助会断开几秒"),
        UpdateDisplayStage.Verifying => new(Title(d), "正在核对安装包…", "核对好就换上新版本，远程协助会断开几秒"),
        UpdateDisplayStage.Installing => new(Title(d), "正在换上新版本，马上重新连接…", "不用做什么，几秒就好"),
        UpdateDisplayStage.Failed => new(Title(d), $"更新没有完成：{d.Failure ?? FailureReason(null)}", "远程协助照常能用"),
        UpdateDisplayStage.Done => new(Title(d), $"已更新到 {d.Version}", "不用做什么，远程协助照常能用"),
        // 下载完正赶上有人远程（或上一次远程还没收完尾）：这次先不换，等结束了自动换（安装包已经下好了，不用重下）
        UpdateDisplayStage.Waiting => new(Title(d), "新版本已经下载好了", "远程协助结束后会自动换上，换的时候断开几秒"),
        _ => new(Title(d), "", null),
    };

    /// <summary>进度条的百分比：只有下载时有（知道总大小时）；核对、换版本时进度条来回走，失败、完成时不显示进度条。</summary>
    public static int? Percent(UpdateDisplay d)
        => d.Stage == UpdateDisplayStage.Downloading && d.Total > 0 ? (int)Math.Clamp(d.Bytes * 100d / d.Total, 0d, 100d) : null;

    /// <summary>失败、完成的窗口过一会儿自己关（秒）；别的阶段一直开着（换版本时进程会退出、重新打开）。</summary>
    public static int? AutoCloseSeconds(UpdateDisplayStage stage) => stage switch
    {
        UpdateDisplayStage.Failed or UpdateDisplayStage.Waiting => 20,
        UpdateDisplayStage.Done => 8,
        _ => null,
    };

    /// <summary>托盘图标的提示（点了"隐藏"也照样更新）。失败、完成时 null：换回平常的状态。</summary>
    public static string? Tooltip(UpdateDisplay d) => d.Stage switch
    {
        UpdateDisplayStage.Downloading => Percent(d) is { } p ? $"正在下载新版本 {d.Version}（{p}%）" : $"正在下载新版本 {d.Version}",
        UpdateDisplayStage.Verifying => $"正在核对新版本 {d.Version}",
        UpdateDisplayStage.Installing => $"正在换上新版本 {d.Version}",
        UpdateDisplayStage.Waiting => $"新版本 {d.Version} 已下载好，远程结束后自动换上",
        _ => null,
    };

    private static string Title(UpdateDisplay d) => $"新版本 {d.Version}";

    private static string Transfer(UpdateDisplay d)
    {
        if (d.Bytes <= 0) return "正在开始下载…";
        var speed = d.BytesPerSecond is { } rate and >= 0 ? $"· {Speed(rate)}" : "";
        if (d.Total <= 0) return $"已下载 {Amount(d.Bytes, d.Bytes)}{speed}";
        return $"已下载 {Number(d.Bytes, d.Total)} / {Amount(d.Total, d.Total)}（{Percent(d)}%）{speed}";
    }

    // 已下载和总大小用同一个单位（总大小定）：53.9 / 62.4 MB
    private static string Amount(long bytes, long scale) => $"{Number(bytes, scale)} {(scale >= Mb ? "MB" : "KB")}";

    private static string Number(long bytes, long scale)
        => (bytes / (scale >= Mb ? (double)Mb : 1024d)).ToString("0.0", CultureInfo.InvariantCulture);

    internal static string Speed(long bytesPerSecond) => bytesPerSecond switch
    {
        < 1024 => $"{bytesPerSecond} B/s",
        < Mb => $"{bytesPerSecond / 1024} KB/s",
        _ => $"{(bytesPerSecond / (double)Mb).ToString("0.0", CultureInfo.InvariantCulture)} MB/s",
    };

    private const long Mb = 1024 * 1024;
}
