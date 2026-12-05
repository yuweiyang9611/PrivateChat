namespace PrivateChat.Agent.Ui;

/// <summary>
/// 自动升级时给电脑前的人看的进度：把 <see cref="Telemetry.UpdateCheckTrace"/> 收到的阶段和字节进度换成 <see cref="UpdateDisplay"/>，
/// 交给界面弹"正在更新"小窗口（IAgentUi.ShowUpdate）。只给自动检查用，托盘里手动"检查更新…"有它自己的窗口。
/// 真开始下载、或者拿本机缓存直接换了才弹：查到没有新版本、正在远程先不换、查版本清单就失败了，都不弹；
/// 核对本机缓存一下就完，也不单独弹。下载进度最多每秒两次，阶段变了马上报。
/// 已经弹出来了、这次却没换成也没报错：下载完正赶上有人远程报 Waiting（远程结束后自动换上），检查被叫停报 Failed 说明原因，窗口不能停在"正在核对"。
/// </summary>
internal sealed class AutoUpdateDisplay(Action<UpdateDisplay> show, Func<long>? clock = null)
{
    /// <summary>下载进度两次之间至少隔这么久（毫秒）。采样是每 500 毫秒一次，留点余量，免得计时抖一下就丢掉一半。</summary>
    public const int MinIntervalMs = 450;

    private readonly Func<long> _clock = clock ?? (() => Environment.TickCount64);
    private readonly Lock _gate = new();
    private string _version = "";
    private UpdateDisplayStage? _shown;
    private long _shownAt;

    public void Found(string version)
    {
        lock (_gate) _version = version.Trim();
    }

    public void Report(UpdateProgress progress)
    {
        lock (_gate)
        {
            switch (progress.Stage)
            {
                case UpdateStage.Connecting or UpdateStage.Downloading:
                    if (_shown is not (null or UpdateDisplayStage.Downloading)) return;
                    var now = _clock();
                    if (_shown == UpdateDisplayStage.Downloading && now - _shownAt < MinIntervalMs) return;
                    Show(new(_version, UpdateDisplayStage.Downloading, progress.DownloadedBytes, progress.TotalBytes, progress.BytesPerSecond), now);
                    break;
                case UpdateStage.Verifying or UpdateStage.Verified:
                    // 只有刚下载完的才算（复用缓存的核对走 CheckingCache / CacheHit，不弹）
                    if (_shown != UpdateDisplayStage.Downloading) return;
                    Show(new(_version, UpdateDisplayStage.Verifying, progress.DownloadedBytes, progress.TotalBytes));
                    break;
            }
        }
    }

    /// <summary>就要换版本、重启了（缓存命中时这是第一次弹）。</summary>
    public void Installing()
    {
        lock (_gate)
        {
            if (_shown is UpdateDisplayStage.Installing or UpdateDisplayStage.Failed) return;
            Show(new(_version, UpdateDisplayStage.Installing));
        }
    }

    /// <summary>这次失败了：errorCode 是 <see cref="Telemetry.UpdateCheckTrace.Classify"/> 的分类。还没弹过（查版本时就失败了）就不弹。</summary>
    public void Failed(string errorCode) => Fail(UpdateDisplayText.FailureReason(errorCode));

    /// <summary>检查结束的状态（UpdateCheckTrace.State）。弹出来以后才 busy / cancelled：这次没换成，要告诉人为什么。</summary>
    public void State(string state)
    {
        if (state == "busy") Wait();
        else if (state == "cancelled") Fail(UpdateDisplayText.StoppedReason);
    }

    /// <summary>新版本下载好了、正在远程，先不换：告诉人远程结束后会自动换上。还没弹过（一开始就因为远程没下载）就不弹。</summary>
    private void Wait()
    {
        lock (_gate)
        {
            if (_shown is null or UpdateDisplayStage.Failed or UpdateDisplayStage.Waiting) return;
            Show(new(_version, UpdateDisplayStage.Waiting));
        }
    }

    private void Fail(string reason)
    {
        lock (_gate)
        {
            if (_shown is null or UpdateDisplayStage.Failed) return;
            Show(new(_version, UpdateDisplayStage.Failed, Failure: reason));
        }
    }

    private void Show(UpdateDisplay update, long? at = null)
    {
        _shown = update.Stage;
        _shownAt = at ?? _clock();
        // 只是给人看的：界面出了错不能耽误升级（下载进度是在下载的采样线程上报的）
        try { show(update); }
        catch (Exception ex) { AgentLog.Warn($"显示更新进度失败（{ex.GetType().Name}）：{ex.Message}"); }
    }
}
