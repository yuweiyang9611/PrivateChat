using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace PrivateChat.Agent.Service;

/// <summary>
/// 装成系统服务后自动升级的"正在更新"小窗口：升级在服务（SYSTEM，会话 0）里跑，窗口在控制台会话的界面进程里，
/// 服务经管道发过去（<see cref="Command"/>，界面进程按收到的先后处理，和手动检查的进度一样）。两头的消息格式在这里（能单独测）。
/// 消息：{"cmd":"updateDisplay","display":{"version":"0.8.21","stage":"Downloading","bytes":…,"total":…,"bytesPerSecond":…,"failure":null}}。
/// </summary>
internal static class UpdateDisplayMessage
{
    /// <summary>服务 → 界面进程：自动升级到哪一步了（通知，按顺序处理）。</summary>
    public const string Command = "updateDisplay";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>通知的正文。</summary>
    public static JsonObject Body(UpdateDisplay display) => new() { ["display"] = JsonSerializer.SerializeToNode(display, Json) };

    /// <summary>通知 → 要显示的（格式不对、版本号不像版本号、字节数是负的都返回 null，不显示就是了）。</summary>
    public static UpdateDisplay? Read(JsonObject message)
    {
        if (message["display"] is not JsonObject body) return null;
        UpdateDisplay? display;
        try { display = body.Deserialize<UpdateDisplay>(Json); }
        catch (JsonException) { return null; }
        return display is { Bytes: >= 0, Total: >= 0, BytesPerSecond: null or >= 0 } && Enum.IsDefined(display.Stage)
            && UpdateManifest.ParseVersion(display.Version) is not null ? display : null;
    }
}

/// <summary>
/// 服务这边记着最后一条，界面进程（重新）连上时补发：切换用户、界面进程崩了重起、服务刚换上新版本时界面进程还没起来。
/// 结束的那一步（Done / Failed）发到过一个界面进程就不再补发；太久以前的也不补发，免得下次有人登录时冒出一个过时的窗口：
/// 还在进行的看最后一条是不是 <see cref="ProgressFresh"/> 以内的（下载时每半秒就有一条，这么久没有新的，多半是这次没往下走，
/// 比如下好了正赶上开始远程、推迟安装），结束的是 <see cref="FinishedFresh"/> 以内。时刻都用 Environment.TickCount64。
/// </summary>
internal sealed class UpdateDisplayReplay
{
    public static readonly TimeSpan ProgressFresh = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan FinishedFresh = TimeSpan.FromMinutes(10);

    private readonly Lock _gate = new();
    private UpdateDisplay? _latest;
    private long _at;

    public static bool Finished(UpdateDisplay display) => display.Stage is UpdateDisplayStage.Done or UpdateDisplayStage.Failed or UpdateDisplayStage.Waiting;

    /// <summary>新的一条（替掉之前记着的）。</summary>
    public void Record(UpdateDisplay display, long now)
    {
        lock (_gate) (_latest, _at) = (display, now);
    }

    /// <summary>界面进程（重新）连上了：要补发的那一条；没有、太旧了是 null（太旧的顺手清掉）。</summary>
    public UpdateDisplay? ForReplay(long now)
    {
        lock (_gate)
        {
            if (_latest is not { } latest) return null;
            if (now - _at <= (Finished(latest) ? FinishedFresh : ProgressFresh).TotalMilliseconds) return latest;
            _latest = null;
            return null;
        }
    }

    /// <summary>这一条发到界面进程了：是结束的那一步就不再补发（这中间又记了新的一条就不管）。</summary>
    public void Delivered(UpdateDisplay display)
    {
        lock (_gate)
            if (ReferenceEquals(_latest, display) && Finished(display)) _latest = null;
    }
}

/// <summary>服务启动时判断：这次是不是 --apply-update 刚换上的新版本（是就等界面进程连上后告诉电脑前的人"已更新到 X"）。</summary>
internal static class ServiceRestartNotice
{
    /// <summary>
    /// updaterWaiting：换版本的进程在等这次启动报"起来了"（ServicePaths.ReadyEvent 打得开：只有 --apply-update 建它，
    /// 只在它启动服务、等新服务的那一分钟里有，旧版本的 --apply-update 也是这样，所以从下一次升级起就管用）；
    /// previousVersion：这次启动之前「设置 → 应用」里登记的版本（上一次跑的服务、或安装程序写的；读不到是 null）。
    /// 两个都要看：新版本没起来、换回旧版本时 --apply-update 也还在等、也启动服务，但起来的是旧版本，登记的版本不比它旧。
    /// 平常启动、重启电脑、安装程序装的（安装程序不建那个事件，自己有窗口）都没有在等的 --apply-update，不说。
    /// 托盘里手动"检查更新"装上的也走 --apply-update：一样说（那边的窗口只等到管道断了，没看到装好）。
    /// </summary>
    public static bool JustUpdated(bool updaterWaiting, string? previousVersion, string currentVersion)
        => updaterWaiting && previousVersion is not null && UpdateManifest.IsNewer(currentVersion, previousVersion);
}
