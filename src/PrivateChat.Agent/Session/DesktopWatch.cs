using PrivateChat.Agent.Platform;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent.Session;

/// <summary>
/// 服务模式：一个单独的线程（desktop-watch）每 50 ms 看一眼这台电脑现在的样子（<see cref="IDesktopProbe"/>），认出是哪种界面
/// （<see cref="DesktopPolicy.Classify"/>），拿着桌面状态锁告诉 <see cref="DesktopGate"/>。键鼠没送进系统、截屏被拒时可以请它马上再看一次（<see cref="RequestRecheck"/>）。
/// - 生效了（新的一段）：锁里调 locked（剪贴板的记账、报给控制端），锁外调 applied（全部松开）。采集线程每一轮都读一眼 gate，不用另外叫它。
/// - 截屏说被拒（桌面复制说是安全桌面）、系统却说是平常的桌面：算认不出来，先停下（和 0.8.13 一样）；采集线程再采成功了就恢复。
/// - "控制台换了会话"那条规则也在这里（<see cref="ConsoleOwnership"/>，每秒看一次，连着两次不对就结束这次远程）。
/// - 每种认不出来的原因只记一次日志；每种界面上待了多久记着，结束时写进日志。
/// 这个线程没有窗口，不切桌面（SetThreadDesktop）。优先级调高一档（每次只忙几毫秒）：电脑很忙时别的线程不容易把它挤掉，
/// gate 少因为太久没看（<see cref="DesktopGate.FreshMs"/>）误停（真电脑上够不够还没看过）。它卡住时 gate 自己会停，
/// 这中间没发出去的键鼠 gate 当时就说（<see cref="DesktopGate.StaleDropped"/>），不等它；它再看到时照常接着用，不换段、不全部松开。
/// "控制台换了会话"那条规则里的 WTSSessionInfoEx 问不到时，用的是单独问的连接状态（<see cref="SystemSnapshot"/>）：这一种查询出错只会暂停，不会结束远程。
/// </summary>
internal sealed class DesktopWatch
{
    public const string ThreadName = "desktop-watch";
    public const int IntervalMs = 50;
    public const int ConsoleCheckMs = 1000;

    /// <summary>看的时候出错了：当作认不出来（有人登录，只是认不出来，不算登录界面）。</summary>
    private static readonly DesktopSnapshot Broken = new(null, null, false, null, true, false) { ActiveConsole = ConsoleOwnership.NoSession, ConnectState = -1 };

    private readonly IDesktopProbe _probe;
    private readonly object _gateLock;
    private readonly DesktopGate _gate;
    private readonly ConsoleOwnership _console;
    private readonly Func<bool> _sourceDenied;
    private readonly Action<RemoteDesktopKind, RemoteDesktopKind, bool> _locked;
    private readonly Action _applied;
    private readonly Action<string> _consoleLost;
    private readonly AutoResetEvent _wake = new(false);
    private Thread? _thread;
    private volatile bool _stopped;
    private long _normalProbeAt = long.MinValue;
    private bool _lost;
    private long _lastConsoleCheck = -ConsoleCheckMs;
    private string? _lastError;
    private string? _lastCrash;
    private readonly HashSet<string> _causes = [];
    private readonly Lock _times = new();
    private readonly Dictionary<RemoteDesktopKind, long> _ms = [];
    private RemoteDesktopKind? _countedKind;
    private long _countedAt;

    /// <param name="locked">拿着锁、每看一次都调：(之前的界面, 现在的界面, 生效了没有)。</param>
    /// <param name="applied">生效了（锁外调）。</param>
    /// <param name="consoleLost">控制台换了会话（说明）：只调一次。</param>
    public DesktopWatch(IDesktopProbe probe, object gateLock, DesktopGate gate, uint ownSession, Func<bool> sourceDenied,
        Action<RemoteDesktopKind, RemoteDesktopKind, bool> locked, Action applied, Action<string> consoleLost)
    {
        _probe = probe;
        _gateLock = gateLock;
        _gate = gate;
        _console = new ConsoleOwnership(ownSession);
        _sourceDenied = sourceDenied;
        _locked = locked;
        _applied = applied;
        _consoleLost = consoleLost;
        Now = gate.Clock;
    }

    /// <summary>毫秒时钟：默认是 gate 的那个（看多久没看了的也是它），测试换成假的。</summary>
    internal Func<long> Now { get; init; }

    /// <summary>写日志用的说明（界面变了、认不出来的原因）。在这个线程上触发。</summary>
    public event Action<string>? Note;

    /// <summary>每种暂停原因在本次会话首次出现时报告一次（已脱敏）。</summary>
    public event Action<string>? UnknownCause;
    /// <summary>每次连续进入某种认不出来的原因时报告一次（按区间去重、已脱敏，供结构化桌面遥测计数）。</summary>
    public event Action<string>? UnknownCauseEntered;
    private string? _lastTelemetryCause;

    /// <summary>每看一次、交给 gate 之前（拿着锁，同一个时间）：锁屏那边要先知道电脑前的人动没动键鼠、锁屏标志（Start 之前设）。</summary>
    public Action<DesktopSnapshot, long>? BeforeObserve { get; set; }
    /// <summary>看的时候出了意外的错（同样的错只报一次）。在这个线程上触发。</summary>
    public event Action<Exception>? Error;

    /// <summary>最近一次探测仍然新鲜，并且在未锁定的普通桌面。采集线程据此重试截屏和唤醒显示器。</summary>
    public bool ProbeSaysNormal
    {
        get
        {
            var at = Interlocked.Read(ref _normalProbeAt);
            return at != long.MinValue && Now() - at <= DesktopGate.FreshMs;
        }
    }

    /// <summary>在桌面锁内查询。服务要求按锁屏处理时，即使探测暂时还报普通桌面也不能唤醒。</summary>
    public bool NormalForDisplayPower(bool canTryCapture) => ProbeSaysNormal && !_gate.LockHeld && _gate.Kind switch
    {
        RemoteDesktopKind.Normal => canTryCapture && !_gate.FollowFailed,
        RemoteDesktopKind.Unknown => _sourceDenied(),
        _ => false,
    };

    public void Start()
    {
        if (_thread is not null) throw new InvalidOperationException("desktop-watch 已经起来了");
        var thread = new Thread(Run) { IsBackground = true, Name = ThreadName };
        if (OperatingSystem.IsWindows())
        {
            thread.SetApartmentState(ApartmentState.MTA);
            // 每 50 ms 醒一次、只忙几毫秒：调高一档，电脑很忙时别的线程不容易把它挤掉（太久没看 gate 就先停了）
            thread.Priority = ThreadPriority.AboveNormal;
        }
        _thread = thread;
        thread.Start();
    }

    /// <summary>马上再看一次（键鼠没送进系统、截屏被拒）。从不等，拿着锁也能调。</summary>
    public void RequestRecheck() => Wake();

    /// <summary>停下来，最多等 timeout。返回 false = 没等到。</summary>
    public bool Stop(TimeSpan timeout)
    {
        _stopped = true;
        Wake();
        var thread = _thread;
        return thread is null || thread == Thread.CurrentThread || thread.Join(timeout);
    }

    /// <summary>每种界面上待了多久（"平常的桌面 35 秒，安全提示 2 秒"）。</summary>
    public string Summary()
    {
        lock (_times)
        {
            Count(Now());
            return _ms.Count == 0 ? "（没看到过）" : string.Join("，", _ms.Where(e => e.Value > 0).Select(e => $"{Describe(e.Key)} {e.Value / 1000.0:0.#} 秒"));
        }
    }

    /// <summary>日志里的说法。</summary>
    public static string Describe(RemoteDesktopKind kind) => kind switch
    {
        RemoteDesktopKind.Normal => "平常的桌面",
        RemoteDesktopKind.SecurePrompt => "安全提示（UAC、Ctrl+Alt+Del）",
        RemoteDesktopKind.LockScreen => "锁屏",
        RemoteDesktopKind.SignIn => "登录界面（没人登录）",
        _ => "认不出来的界面",
    };

    private void Wake()
    {
        try
        {
            _wake.Set();
        }
        catch (ObjectDisposedException)
        {
            // 线程已经退出了
        }
    }

    private void Run()
    {
        try
        {
            while (!_stopped)
            {
                try
                {
                    Probe();
                }
                catch (Exception ex)
                {
                    // 出了意外的错也接着看（不然 gate 就一直停在上一次的样子）；同样的错只报一次
                    if (ex.Message != _lastCrash) Report(ex);
                    _lastCrash = ex.Message;
                }
                if (_stopped) break;
                _wake.WaitOne(IntervalMs);
            }
        }
        catch (Exception ex)
        {
            Report(ex);
        }
        finally
        {
            lock (_times) Count(Now());
            _wake.Dispose();
        }
    }

    /// <summary>看一次（这个线程上调；测试直接调，不起线程）。</summary>
    internal void Probe()
    {
        var now = Now();
        var failed = false;
        DesktopSnapshot s;
        try
        {
            s = _probe.Snapshot();
            _lastError = null;
        }
        catch (Exception ex)
        {
            // 看不了就当认不出来（先停下），不当成控制台换了
            failed = true;
            s = Broken;
            if (ex.Message != _lastError)
            {
                _lastError = ex.Message;
                Report(ex);
            }
        }
        var raw = DesktopPolicy.Classify(s);
        var denied = raw == RemoteDesktopKind.Normal && _sourceDenied();
        var kind = denied ? RemoteDesktopKind.Unknown : raw;
        if (kind == RemoteDesktopKind.Unknown)
        {
            var cause = failed ? "看输入桌面时出错" : denied ? "截屏被拒（桌面复制说是安全桌面），系统却说是平常的桌面" : DesktopPolicy.UnknownCause(s);
            // 自定义桌面的名字可能包含第三方程序或敏感信息：遥测只保留 Windows 自带类别，其余归入“其他”
            var safe = cause is null ? null : TelemetryPrivacy.IsUnknownCause(cause) ? cause : DesktopPolicy.UnknownCause(s with { Name = "其他" });
            Cause(cause, safe);
            if (UnknownCauseEntered is { } entered && safe is not null && safe != _lastTelemetryCause)
            {
                try { entered(safe); }
                catch (Exception ex) { Report(ex); }
            }
            _lastTelemetryCause = safe;
        }
        else _lastTelemetryCause = null;

        bool applied, known;
        RemoteDesktopKind before, after;
        DesktopAccess access;
        RemoteDesktopReason reason;
        int epoch;
        bool uac;
        lock (_gateLock)
        {
            Interlocked.Exchange(ref _normalProbeAt, raw == RemoteDesktopKind.Normal ? now : long.MinValue);
            before = _gate.Kind;
            known = _gate.Known;
            if (BeforeObserve is { } observing)
            {
                try { observing(s, now); }
                catch (Exception ex) when (ex is not OutOfMemoryException) { Report(ex); }
            }
            applied = _gate.Observe(s, kind, now);
            (after, access, reason, epoch) = (_gate.Kind, _gate.Access, _gate.Reason, _gate.Epoch);
            uac = _gate.RequiresConsentForeground;
            _locked(before, after, applied);
        }
        if (applied)
        {
            lock (_times)
            {
                Count(now);
                _countedKind = after;
            }
            _applied();
            // 安全提示是哪一种：认准了的 UAC 提示（前台要是 consent.exe），还是 Ctrl+Alt+Del 之类 LogonUI 画的界面
            var which = after == RemoteDesktopKind.SecurePrompt ? uac ? "，UAC 提示" : "，不是 UAC（Ctrl+Alt+Del 之类）" : "";
            var state = $"输入桌面 {s.Name ?? "打不开"}{which}，第 {epoch} 段，" + (access.See ? access.Operate ? "能看能操作" : "只能看" : $"暂停：{reason}");
            Say(!known ? $"桌面：一开始是{Describe(after)}（{state}）"
                : before == after ? $"桌面：还是{Describe(after)}，重新算一段（{state}）"
                : $"桌面：{Describe(before)} → {Describe(after)}（{state}）");
        }

        if (failed || _lost || now - _lastConsoleCheck < ConsoleCheckMs) return;
        _lastConsoleCheck = now;
        if (!_console.Lost(s.ActiveConsole, s.ConnectState)) return;
        _lost = true;
        _consoleLost($"控制台换成了会话 {s.ActiveConsole}（工作进程在会话 {_console.Session}，连接状态 {s.ConnectState}）");
    }

    /// <summary>把上一种界面待到 now 的时间记上（拿着 _times 调）。</summary>
    private void Count(long now)
    {
        if (_countedKind is { } kind) _ms[kind] = _ms.GetValueOrDefault(kind) + Math.Max(0, now - _countedAt);
        _countedAt = now;
    }

    private void Cause(string? cause, string? safe)
    {
        if (cause is null || !_causes.Add(cause)) return;
        Say($"桌面：认不出来，先暂停（{cause}；同样的原因不再记）");
        if (safe is null) return;
        try { UnknownCause?.Invoke(safe); }
        catch (Exception ex) { Report(ex); }
    }

    private void Say(string note)
    {
        try
        {
            Note?.Invoke(note);
        }
        catch (Exception)
        {
            // 写日志出错也不能让这个线程停下
        }
    }

    private void Report(Exception ex)
    {
        try
        {
            Error?.Invoke(ex);
        }
        catch (Exception)
        {
            // 同上
        }
    }
}
