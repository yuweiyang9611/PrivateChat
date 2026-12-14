using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent.Video;

/// <summary>
/// 选抓屏方式（见 docs/DESIGN.md）。PRIVATECHAT_AGENT_CAPTURE：
/// - auto（默认）：最近一次硬件探测里整条桌面复制流程（建设备、复制、显卡上缩放转 NV12、读回、画指针）验证过的显示器用桌面复制，别的用 GDI；
/// - dxgi：不管探测结果，都先试桌面复制（测试、诊断用）；
/// - gdi：只用 GDI（和以前一样，不碰 DXGI）。
/// 桌面复制用着出了错（不是锁屏、桌面切换这类暂时的情况）就在这次远程里一直用 GDI，名字里写着原因，远程不断。
/// </summary>
public static class ScreenCaptures
{
    public const string SwitchVariable = "PRIVATECHAT_AGENT_CAPTURE";

    internal enum CaptureMode { Auto, Dxgi, Gdi }

    /// <summary>validatedOutputs：最近一次探测里整条桌面复制流程验证过的显示器（\\.\DISPLAYn）。构造要便宜：第一次 Capture 才建 D3D 设备。</summary>
    public static IFrameSource Create(IReadOnlySet<string> validatedOutputs)
        => new ScreenCapture(Mode(Environment.GetEnvironmentVariable(SwitchVariable)), validatedOutputs);

    internal static ScreenInfo? SelectScreen(IReadOnlyList<ScreenInfo> screens, int monitor)
        => screens.FirstOrDefault(s => s.Index == monitor) ?? screens.FirstOrDefault(s => s.IsPrimary) ?? screens.FirstOrDefault();

    internal static bool Recovered(IFrameSource source, int epoch)
        => !source.SecureDesktop && source.ContentEpoch == epoch;

    /// <summary>环境变量的值 → 方式；没设、认不出来都是 auto。</summary>
    internal static CaptureMode Mode(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "dxgi" => CaptureMode.Dxgi,
        "gdi" => CaptureMode.Gdi,
        _ => CaptureMode.Auto,
    };
}

/// <summary>抓屏源知道某块显示器接在哪个厂商的显卡上（给编码器挑同一张卡上的）。</summary>
public interface IAdapterAwareSource
{
    int AdapterVendorId(ScreenInfo screen);
}

/// <summary>
/// 真屏幕：每块显示器按规则选桌面复制或 GDI（<see cref="ScreenCaptures"/>），桌面复制坏了就退回 GDI（这个对象以后都用 GDI）。
/// <see cref="Name"/> 是上一次截屏用的方式（还没截过时按 <see cref="AdapterVendorId"/> 问到的那块显示器猜），
/// 不能用桌面复制时括号里写原因："GDI（桌面复制不能用：DuplicateOutput1：DXGI_ERROR_UNSUPPORTED（0x887A0004））"。
/// 名字只在变了的时候换成新的字符串（采集循环可以每帧比一下引用，变了就记进日志和遥测）。
/// 帧的格式跟着变：桌面复制给 NV12（带变化提示），GDI 给 BGRA。只在一个线程上用（采集循环）。
/// </summary>
internal sealed class ScreenCapture(ScreenCaptures.CaptureMode mode, IReadOnlySet<string> validatedOutputs, DxgiScreenSource? dxgiSource = null) : IFrameSource, IAdapterAwareSource
{
    internal const string TemporaryGdi = "GDI（Windows 安全界面上）";
    private int _epoch = -1;
    private bool _secure;
    private bool _temporaryGdi;
    private long? _firstAttempt;
    private const int FirstImageTimeoutMs = 1000;
    /// <summary>这一段里桌面复制最近一次给真画面是什么时候（"太久没有画面就改用 GDI"那条用；这一段还没给过时是开始试的时刻）。</summary>
    private long? _lastImageAt;
    /// <summary>
    /// 刚交出去的那一帧是这一段的真画面（是 _epoch）还是不是（-1）：每一帧都按这一帧本身算（复查第 6 条）——前一帧有画面、这一帧是换显示器、
    /// 改尺寸、显卡重置后的黑底，就不再算有画面。
    /// </summary>
    public int ContentEpoch { get; private set; } = -1;

    public void DesktopChanged(int epoch, RemoteDesktopKind kind)
    {
        _epoch = epoch;
        ContentEpoch = -1;
        // Unknown 也可能只是平常桌面上 DXGI 被拒；重试必须继续观察 DXGI 的拒绝状态。
        _secure = kind is RemoteDesktopKind.SecurePrompt or RemoteDesktopKind.LockScreen;
        _temporaryGdi = false;
        _firstAttempt = null;
        _lastImageAt = null;
        _dxgi?.DesktopChanged();
        _gdi.DesktopChanged(epoch, kind);
    }

    private const string NotValidated = "GDI（探测还没验证过这块显示器的桌面复制）";

    private readonly GdiScreenSource _gdi = new();
    private DxgiScreenSource? _dxgi = dxgiSource;
    private string? _broken;
    private bool _usingDxgi;
    private string _name = GdiScreenSource.GdiName;

    public IReadOnlyList<ScreenInfo> Screens() => _gdi.Screens();

    public bool IsRealScreen => true;

    public string Name => _name;
    private int _previousDenials;
    private string? _fallbackProblem;
    public string? LastProblem => _dxgi?.LastProblem ?? _fallbackProblem;
    public int CaptureDeniedCount => _previousDenials + (_dxgi?.CaptureDeniedCount ?? 0);

    // 本地画指针：交给现在用着的那一个（桌面复制或 GDI）；两个都记着画不画，中途换了也一样
    private bool _localPointer;
    public bool ReportsPointer => _usingDxgi && _dxgi is { } dxgi ? dxgi.ReportsPointer : _gdi.ReportsPointer;
    public PointerSnapshot Pointer => _usingDxgi && _dxgi is { } dxgi ? dxgi.Pointer : _gdi.Pointer;

    public void SetLocalPointer(bool local)
    {
        _localPointer = local;
        _dxgi?.SetLocalPointer(local);
        _gdi.SetLocalPointer(local);
    }

    public void PollPointer(ScreenInfo screen, int width, int height)
    {
        if (_usingDxgi && _dxgi is { } dxgi) dxgi.PollPointer(screen, width, height);
        else _gdi.PollPointer(screen, width, height);
    }

    /// <summary>用着桌面复制、而且它被拒了（锁屏、UAC）。GDI 看不出来（截到的是黑屏），采集循环另外查输入桌面。</summary>
    public bool SecureDesktop => _usingDxgi && _dxgi is { } dxgi && (_epoch < 0 ? dxgi.SecureDesktop : dxgi.Denied);

    /// <summary>暂停时主循环不会再选屏。原输出被拔走后，只在仍可尝试 DXGI 的输出上试采，不能借换屏消掉拒绝状态。</summary>
    internal ScreenInfo DenialTarget(IReadOnlyList<ScreenInfo> screens, int monitor, ScreenInfo previous)
    {
        var selected = ScreenCaptures.SelectScreen(screens, monitor);
        return selected is not null && WantDxgi(selected, out _) ? selected : previous;
    }

    public void RetryAfterDenial()
    {
        if (!_usingDxgi || _dxgi is null) return;
        try { _dxgi.ReopenForDenial(); }
        catch (CaptureFallbackException ex) { SetName(FallBackToGdi(ex)); }
    }

    public int AdapterVendorId(ScreenInfo screen)
    {
        if (!WantDxgi(screen, out var reason))
        {
            // 不用桌面复制时不碰 DXGI（和以前的 GDI 截屏一样）
            if (!_usingDxgi) SetName(reason ?? GdiScreenSource.GdiName);
            return 0;
        }
        try
        {
            _dxgi ??= new DxgiScreenSource();
            var adapter = screen.DeviceName is { } name ? _dxgi.Adapter(name) : null;
            if (!_usingDxgi) SetName(adapter is { } a ? $"桌面复制（{a.Adapter}）" : "桌面复制");
            return _dxgi.AdapterVendorId(screen);
        }
        catch (Exception)
        {
            return 0;
        }
    }

    public CapturedFrame Capture(ScreenInfo screen, int width, int height)
    {
        if (WantDxgi(screen, out var reason))
        {
            try
            {
                _dxgi ??= new DxgiScreenSource();
                _dxgi.SetLocalPointer(_localPointer);
                if (_secure) _firstAttempt ??= Environment.TickCount64;
                var frame = _dxgi.Capture(screen, width, height);
                if (_secure && _dxgi.Denied) throw new CaptureFallbackException("Windows 安全界面上不能复制桌面");
                var content = _dxgi.HasDesktopImage;
                ContentEpoch = content ? _epoch : -1;
                var now = Environment.TickCount64;
                if (content) _lastImageAt = now;
                // 安全界面上太久没有真画面（一开始就没有，或者中途换显示器、显卡重置以后一直没有）：改用 GDI
                else if (_secure && now - (_lastImageAt ?? _firstAttempt ?? now) >= FirstImageTimeoutMs)
                    throw new CaptureFallbackException("Windows 安全界面上一直没有桌面画面");
                _usingDxgi = true;
                SetName(_dxgi.Name);
                return frame;
            }
            catch (Exception ex)
            {
                reason = FallBackToGdi(ex);
            }
        }
        _usingDxgi = false;
        SetName(reason ?? GdiScreenSource.GdiName);
        var captured = _gdi.Capture(screen, width, height);
        ContentEpoch = _gdi.ContentEpoch;
        return captured;
    }

    private string FallBackToGdi(Exception ex)
    {
        _fallbackProblem = _secure && _dxgi is { Denied: true, Problem: { } denied } ? denied : ex.Message;
        _previousDenials += _dxgi?.CaptureDeniedCount ?? 0;
        if (_secure) _temporaryGdi = true;
        else
        {
            _broken = ex is CaptureFallbackException ? ex.Message : $"{ex.GetType().Name}：{ex.Message}";
            AgentLog.Warn($"桌面复制不能用了，这次远程改用 GDI 截屏：{_broken}");
        }
        try { _dxgi?.Dispose(); }
        catch (Exception) { }
        _dxgi = null;
        _usingDxgi = false;
        ContentEpoch = -1;
        return _temporaryGdi ? TemporaryGdi : Unavailable(_broken!);
    }

    /// <summary>这块显示器用不用桌面复制；不用时 reason 是要显示的名字（选了 gdi 时 null，就叫"GDI"）。</summary>
    private bool WantDxgi(ScreenInfo screen, out string? reason)
    {
        reason = null;
        if (_temporaryGdi)
        {
            reason = TemporaryGdi;
            return false;
        }
        if (mode == ScreenCaptures.CaptureMode.Gdi) return false;
        if (_broken is not null)
        {
            reason = Unavailable(_broken);
            return false;
        }
        if (screen.DeviceName is not { } name)
        {
            reason = "GDI（这块显示器没有设备名）";
            return false;
        }
        if (mode == ScreenCaptures.CaptureMode.Dxgi || validatedOutputs.Contains(name)
            || validatedOutputs.Any(o => string.Equals(o, name, StringComparison.OrdinalIgnoreCase)))
            return true;
        reason = NotValidated;
        return false;
    }

    private static string Unavailable(string why) => $"GDI（桌面复制不能用：{why}）";

    private void SetName(string name)
    {
        if (!string.Equals(name, _name, StringComparison.Ordinal)) _name = name;
    }

    public void Dispose()
    {
        try { _dxgi?.Dispose(); }
        catch (Exception) { }
        _gdi.Dispose();
    }
}
