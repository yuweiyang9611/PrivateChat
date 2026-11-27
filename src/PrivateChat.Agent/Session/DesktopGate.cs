using PrivateChat.Agent.Input;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent.Session;

// 这个文件不碰 Windows（测试项目把它直接编进去）。

/// <summary>收到一个输入时桌面状态的样子（拿着锁取的）：之后代数、段（epoch）对不上了，或者那时围栏还关着，这个输入就不发。</summary>
public readonly record struct GateStamp(int Generation, int Epoch, bool FenceOpen);

/// <summary><see cref="DesktopGate.OnControl"/> 的结果。</summary>
public enum GateControl
{
    /// <summary>不是给这里的帧（照常处理）。</summary>
    NotMine,
    /// <summary>处理了，能不能看 / 操作没变。</summary>
    Handled,
    /// <summary>处理了，能不能看 / 操作变了（新的一段，要全部松开）。</summary>
    Changed,
}

/// <summary>
/// 服务模式：现在在哪种界面上、这次远程能不能看 / 操作，只有这一份（docs/DESIGN.md"远程协助：UAC、锁屏"）。
/// 只在它的锁里改、读（SessionRunner 的桌面状态锁；键鼠线程注入时也拿这把锁）。desktop-watch 线程每 50 ms 告诉它看到的（<see cref="Observe"/>），
/// 采集线程、键鼠线程、收数据的线程只读它；它们自己发现不对时只能让它更紧（请 desktop-watch 马上再看一次）。
/// - 变紧（能看 / 能操作变成不能，或者换到一种给得更少的界面）马上生效；变松要连着两次、隔至少 100 ms 看到同样的才生效
///   （锁屏的那一下，输入桌面先换、锁屏标志后到，中间那一刻会被认成 UAC）。两次之间隔了 1 秒以上（睡眠、线程卡住）：等着变松的从头看；
///   安全界面上、有围栏时也算新的一段，平常桌面上、没有围栏时不算（和 0.8.13 一样，排着的键鼠不丢、不全部松开）。
///   换到另一个界面（种类或桌面名变了）时，原来那里能看 / 能操作的马上停（新的一段，先什么都不给），新界面上能给的也要这样看准了才给。
///   控制端换了（ViewerHello）能给的多了，也要现在这个界面已经看准了；只看了一次的等 desktop-watch 再看。
/// - 每次生效都是新的一段：代数（Generation）、段号（Epoch，u16）都加一；之前收到、还排着的输入都作废。
/// - 围栏：能看的安全界面上的每一段、以及这之后回到平常桌面的第一段，控制端说"画出来了"（DesktopSeen）之前点的都不算
///   （它点的是旧画面）。只认会回 DesktopSeen 的控制端说的（ViewerHello 说过 AcksDesktop）；画面确认（FrameAck）不算。
/// - 没说过 AcksDesktop 的控制端在平常桌面以外一律看不了（围栏要它来开，它不会开）：老网页（没说过 ViewerHello）和 0.8.12 一样只收到"安全桌面"的状态；
///   只说了 FollowsDesktop 的还收到 Desktop 帧，知道在哪种界面上、为什么停了。
/// - <see cref="Report"/>：跟着走的控制端先收到 Desktop 帧；然后能看了 / 看不了时发一条 Status（Ok / SecureDesktop，和以前一样）。都发出去了才算报过。
/// - 太久没看（desktop-watch 超过 <see cref="FreshMs"/> 没告诉它看到的：线程卡住、电脑刚睡醒）：<see cref="CanSee"/>、<see cref="CanApply"/>、
///   <see cref="CanUseClipboard"/> 都按认不出来算（先停），不换段、不报给控制端；desktop-watch 再看一次就恢复。这中间没发出去的键鼠当时就说
///   （<see cref="StaleDropped"/>）：松开没送到的要马上全部松开一次，别的告诉控制端没送到；移动不算。
///   一直这样超过 <see cref="StuckMs"/>（<see cref="WatchStuck"/>）：desktop-watch 卡死了，结束这次远程。
/// 普通（按用户运行）模式不用它，还是 NormalDesktopGuard。
/// </summary>
public sealed class DesktopGate
{
    /// <summary>变松要连着两次看到、隔至少这么久（以后按虚拟机里量到的锁屏标志延迟定）。</summary>
    public const int WidenAfterMs = 100;
    /// <summary>
    /// Winlogon 上认不出是 UAC 提示的（最上面的窗口不是系统的 consent.exe 的：Ctrl+Alt+Del 界面，也可能是锁屏标志还没跟上的锁屏）要连着看这么久才给。
    /// 暂定时间，按虚拟机实测的锁屏通知、WTS 标志延迟再定。
    /// </summary>
    public const int WinlogonWithoutConsentMs = 2000;
    /// <summary>电脑前的人用了键盘鼠标（真的键鼠，不是远程注入的）：安全界面、锁屏上远程的操作停这么久（还能看）。</summary>
    public const int LocalUserMs = 5000;
    private bool _lockHeld;
    private bool _hadConsent;
    /// <summary>Winlogon 上最上面的窗口（上一次看到的）：换了就重新确认。</summary>
    private nint _topWindow;
    private long? _physicalAt;
    internal bool SawConsentProcess => _hadConsent;

    /// <summary>
    /// 现在这个"安全提示"是认准了的 UAC 提示（Winlogon 上最上面的是系统的 consent.exe，或者平常桌面上前台是它）：
    /// 采集、注入之前都要前台也是 consent.exe 的。Winlogon 上认不出是 UAC 的（Ctrl+Alt+Del 界面，LogonUI 画的，只给能看锁屏的远程）不要求：
    /// 以前一律要求，Ctrl+Alt+Del 界面上每一帧、每一下点击和按键都被丢掉，只剩鼠标移动（2026-11-27 虚拟机第三轮：黑屏、点不了）。
    /// </summary>
    internal bool RequiresConsentForeground => Kind == RemoteDesktopKind.SecurePrompt
        && (_hadConsent || !SameName(Name, DesktopPolicy.WinlogonDesktop));
    /// <summary>Winlogon 上看准了的那个最上面的窗口（采集线程核对用；不在 Winlogon 上是 0）。</summary>
    internal nint TopWindow => _topWindow;

    /// <summary>
    /// 服务说这个会话按锁屏算（收到了锁定通知、还没确认解锁，见 Platform/SessionLockNotice）：平常的桌面、UAC 一律当锁屏
    /// （认不出来的、登录界面照旧）。按上马上生效；放开以后要 desktop-watch 再看准才给。
    /// </summary>
    public void HoldLock(bool held)
    {
        if (_lockHeld == held) return;
        _lockHeld = held;
        if (!held || !_known || Kind is not (RemoteDesktopKind.Normal or RemoteDesktopKind.SecurePrompt)) return;
        _candidate = null;
        _screenConfirmed = false;
        Apply(RemoteDesktopKind.LockScreen, Name, DesktopAccess.None, Resolve(RemoteDesktopKind.LockScreen).Reason);
    }

    public bool LockHeld => _lockHeld;

    /// <summary>电脑前的人最近一次真的用键盘鼠标是什么时候（<see cref="Clock"/> 上的毫秒；desktop-watch 每次看之前告诉它）。</summary>
    public void NotePhysical(long? at)
    {
        if (at is { } t && (_physicalAt is not { } old || t > old)) _physicalAt = t;
    }

    /// <summary>电脑前的人最近 <see cref="LocalUserMs"/> 里用过键盘鼠标。</summary>
    public bool LocalUserActive => _physicalAt is { } at && Clock() - at < LocalUserMs;

    public void ReconfirmForeground()
    {
        _candidate = null;
        _screenSince = Clock();
        _screenConfirmed = false;
        Apply(Kind, Name, DesktopAccess.None, _reason);
    }
    /// <summary>两次看之间隔了这么久以上：等着变松的从头看；安全界面上、有围栏时算新的一段（之前看到的画面不算数了，见 <see cref="GapBump"/>）。</summary>
    public const int GapMs = 1000;
    /// <summary>
    /// 这么久没看（desktop-watch 没告诉它）就不敢用了：能不能看、操作、用剪贴板都按认不出来算，等它再看一次。
    /// 它每 50 ms 看一次（优先级调高了一档），平常离这个数很远。键鼠线程连着发长文字时它要等锁，电脑又很忙的话会慢到一两百毫秒
    /// （键鼠线程不让的话模拟里量到过三四百毫秒，所以它连着发一阵会让一下，见 InputPump.GiveWayAfterMs）。真电脑上会不会误停还没看过。
    /// </summary>
    public const int FreshMs = 500;
    /// <summary>
    /// 一直太久没看到这么久（问它的连着这么久看到的都是超过 <see cref="FreshMs"/> 没看）：desktop-watch 卡死了，
    /// 结束这次远程（<see cref="WatchStuck"/>）。
    /// </summary>
    public const int StuckMs = 5000;
    /// <summary>看不了时 Status 里的说明（和以前一样）。</summary>
    public const string PausedText = "对方电脑在锁屏或系统安全提示界面";

    private readonly RemoteSessionMode _mode;
    private readonly Func<RemoteDesktopKind, (DesktopAccess Access, RemoteDesktopReason Reason)> _decide;

    /// <summary>第一次看到之前什么都不给、什么都不报。</summary>
    private bool _known;
    private RemoteDesktopReason _reason = RemoteDesktopReason.Unknown;
    /// <summary>切不过去（ReportFollowFailure）：这一段的原因改成 CannotFollow，下一段就清掉。</summary>
    private bool _followFailed;
    private (RemoteDesktopKind Kind, string? Name, DesktopAccess Access, RemoteDesktopReason Reason, long Since, nint Top)? _candidate;
    private long? _lastProbeAt;
    /// <summary>现在这个界面（Kind、Name）从什么时候起一直看到（中间隔了 1 秒以上就从那次重新算）；看准了没有（连着两次、隔至少 100 ms）。</summary>
    private long _screenSince;
    private bool _screenConfirmed;
    /// <summary>上一段能看安全界面：之后回到平常桌面的第一段也要围栏。</summary>
    private bool _armNextNormal;
    private bool _reportPending;
    /// <summary>给这个控制端报过的 Status 是能看（true）还是看不了（false）；还没报过是 null。</summary>
    private bool? _statusSee;
    /// <summary>这一回太久没看已经说过了（<see cref="Stale"/>）；下一次 Observe 清掉。</summary>
    private bool _staleNoted;
    /// <summary>从什么时候起问到的都是太久没看（<see cref="WatchStuck"/>）；问到一次最近看过的、desktop-watch 按时告诉了一次就清掉。</summary>
    private long? _staleSince;

    /// <param name="decide">这种界面上这次远程能不能看 / 操作、看不了的原因（<see cref="DesktopPolicy.Decide"/>、<see cref="DesktopPolicy.Reason"/>）。</param>
    /// <param name="clock">毫秒时钟（测试换成假的）。desktop-watch 也用它：Observe 给的时间要和它是同一个钟。</param>
    public DesktopGate(RemoteSessionMode mode, Func<RemoteDesktopKind, (DesktopAccess Access, RemoteDesktopReason Reason)> decide, Func<long>? clock = null)
    {
        _mode = mode;
        _decide = decide;
        Clock = clock ?? (() => Environment.TickCount64);
    }

    /// <summary>毫秒时钟：看多久没看了。</summary>
    public Func<long> Clock { get; }

    /// <summary>
    /// 太久没看了（超过 <see cref="FreshMs"/>）：每一回（到下一次 Observe 为止）第一次发现时触发，参数是隔了多少毫秒。
    /// 拿着锁、在问它的那个线程上触发（采集、键鼠、剪贴板）。
    /// </summary>
    public event Action<long>? Stale;

    /// <summary>
    /// 一个键鼠只因为太久没看没发出去（<see cref="CanApply"/>；移动不算，下一个移动会盖掉它）。参数：是不是松开（键、鼠标键）。
    /// 松开没送到：那个键在对方电脑上还按着，要马上全部松开一次，不等 desktop-watch 再看（它要是一直卡着，就一直按着了）。
    /// 别的（按下、滚轮、文字、特殊键）在对方电脑上没留下什么，告诉控制端没送到就行。拿着锁、在键鼠线程上触发。
    /// </summary>
    public event Action<bool>? StaleDropped;

    /// <summary>换一次控制端加一。</summary>
    public int PeerGeneration { get; private set; }
    /// <summary>每次生效、换控制端都加一：之前收到的输入、剪贴板都作废。</summary>
    public int Generation { get; private set; }
    /// <summary>第几段（u16，会绕回 0）：Desktop 帧、DesktopSeen 里带的就是它。</summary>
    public int Epoch { get; private set; }
    public RemoteDesktopKind Kind { get; private set; } = RemoteDesktopKind.Unknown;
    /// <summary>输入桌面的名字（Default、Winlogon……；打不开时 null）。</summary>
    public string? Name { get; private set; }
    public DesktopAccess Access { get; private set; } = DesktopAccess.None;
    public RemoteDesktopReason Reason => _followFailed ? RemoteDesktopReason.CannotFollow : _reason;
    /// <summary>这个控制端说过它跟着走（ViewerHello 带 FollowsDesktop）：给它发 Desktop 帧。</summary>
    public bool ViewerFollows { get; private set; }
    /// <summary>这个控制端还说过它会回 DesktopSeen（ViewerHello 带 FollowsDesktop 和 AcksDesktop）：只有它能看、操作安全界面，围栏只给它开。</summary>
    public bool ViewerAcks { get; private set; }
    /// <summary>控制端说画出来了的那一段（还没说过 -1）。</summary>
    public int SeenEpoch { get; private set; } = -1;
    /// <summary>这一段有围栏：控制端说画出来了之前，收到的输入都不发。</summary>
    public bool FenceArmed { get; private set; }
    public bool FenceOpen => !FenceArmed || SeenEpoch == Epoch;
    /// <summary>已经看到过一次了（之前什么都不给、什么都不报）。</summary>
    public bool Known => _known;
    /// <summary>有变化还没报给控制端。</summary>
    public bool ReportPending => _known && _reportPending;
    /// <summary>desktop-watch 最近一次看是什么时候（毫秒，<see cref="Clock"/> 上的时间）；还没看过是 null。</summary>
    public long? LastProbeAt => _lastProbeAt;

    /// <summary>
    /// desktop-watch 看到的：snapshot（名字用它的）、认出来的界面、什么时候看的（毫秒）。返回 true = 生效了（新的一段：要全部松开、告诉采集线程、报给控制端）。
    /// </summary>
    public bool Observe(DesktopSnapshot snapshot, RemoteDesktopKind kind, long nowMs)
    {
        // 隔了 1 秒以上（睡眠、线程卡住）：等着变松的从头看；安全界面上、有围栏时之前的画面、排着的输入也不算数了（GapBump）
        var gap = _lastProbeAt is { } last && nowMs - last > GapMs;
        _lastProbeAt = nowMs;
        _staleNoted = false;
        // 这一次是按时告诉的（看、等锁加起来没超过 FreshMs）：desktop-watch 没卡死，"一直太久没看"从头算
        if (Clock() - nowMs <= FreshMs) _staleSince = null;
        if (gap) _candidate = null;
        // 服务说按锁屏算：平常的桌面、UAC 都当锁屏（认不出来的、登录界面不改：那些本来就什么都不给）
        if (_lockHeld && kind is RemoteDesktopKind.Normal or RemoteDesktopKind.SecurePrompt) kind = RemoteDesktopKind.LockScreen;
        // Winlogon 上认不出是 UAC 提示（最上面看得见的窗口不是系统的 consent.exe 的：Ctrl+Alt+Del 界面，也可能是锁屏标志还没跟上的锁屏密码框）：
        // 只给本来就能看锁屏的远程（PIN、免同意、档位 3），别的一律按认不出来盖住
        // 盖住时说真正的原因：这次远程连 UAC 都不能看（没勾、本机关了、主人关了……）就照那条原因说，不说"认不出来"（网页上就能说清该怎么办）
        RemoteDesktopReason? coverReason = null;
        if (kind == RemoteDesktopKind.SecurePrompt && SameName(snapshot.Name, DesktopPolicy.WinlogonDesktop) && !snapshot.ConsentRunning
            && !_decide(RemoteDesktopKind.LockScreen).Access.See)
        {
            var prompt = _decide(RemoteDesktopKind.SecurePrompt);
            if (!prompt.Access.See && prompt.Reason != RemoteDesktopReason.None) coverReason = prompt.Reason;
            kind = RemoteDesktopKind.Unknown;
        }
        var winlogon = kind == RemoteDesktopKind.SecurePrompt && SameName(snapshot.Name, DesktopPolicy.WinlogonDesktop);
        var hold = winlogon && !snapshot.ConsentRunning ? WinlogonWithoutConsentMs : WidenAfterMs;
        var evidenceLost = winlogon && _hadConsent && !snapshot.ConsentRunning;
        // 同一个界面上后来才认出是 UAC 提示（Ctrl+Alt+Del 界面上点了要管理员的东西不算：那是换了进程，上面会重新确认）：网页的标签跟着改
        if (winlogon && !_hadConsent && snapshot.ConsentRunning && _known && Kind == kind) _reportPending = true;
        // 最上面的窗口换了（UAC 提示后面接着是锁屏、另一个提示）：同一个界面也重新确认
        var topChanged = winlogon && _topWindow != 0 && snapshot.TopWindow != _topWindow;
        _hadConsent = winlogon && snapshot.ConsentRunning;
        _topWindow = winlogon ? snapshot.TopWindow : 0;
        if ((evidenceLost || topChanged) && Kind == kind && SameName(Name, snapshot.Name))
        {
            ReconfirmForeground();
            return true;
        }
        var (access, reason) = Resolve(kind);
        if (coverReason is { } cover && access == DesktopAccess.None) reason = cover;
        var name = snapshot.Name;
        var sameScreen = _known && kind == Kind && SameName(name, Name);
        if (sameScreen)
        {
            // 同一个界面又看到一次：和这一轮第一次看到隔了至少 100 ms 就算看准了（隔了 1 秒以上的从这次重新算）
            if (gap) (_screenSince, _screenConfirmed) = (nowMs, false);
            else if (nowMs - _screenSince >= hold) _screenConfirmed = true;
            if (access == Access && reason == _reason)
            {
                _candidate = null;
                return gap && GapBump();
            }
            // 同一个界面上能给的变了（ViewerHello 时还没看准、先没给的）：变紧马上；变松要这个界面看准了
            _candidate = null;
            if (Gains(access) && !_screenConfirmed) return gap && GapBump();
            Apply(kind, name, access, reason);
            return true;
        }
        if (access == DesktopAccess.None)
        {
            // 换到了看不了的界面：马上
            _candidate = null;
            (_screenSince, _screenConfirmed) = (nowMs, false);
            Apply(kind, name, access, reason);
            return true;
        }
        if (_known && Access != DesktopAccess.None)
        {
            // 从能看的界面换到了另一个能看的：原来那里的马上停（先什么都不给），新界面上的等看准了再给（上面"同一个界面"那里）
            _candidate = null;
            (_screenSince, _screenConfirmed) = (nowMs, false);
            Apply(kind, name, DesktopAccess.None, reason);
            return true;
        }
        // 从看不了的换到能看的：原来那里没什么可停的，先不动，连着两次看到同样的再换过去
        if (_candidate is not { } c || c.Kind != kind || !SameName(c.Name, name) || c.Access != access || c.Reason != reason || c.Top != snapshot.TopWindow)
        {
            _candidate = (kind, name, access, reason, nowMs, snapshot.TopWindow);
            return gap && GapBump();
        }
        if (nowMs - c.Since < hold) return false;
        _candidate = null;
        (_screenSince, _screenConfirmed) = (c.Since, true);
        Apply(kind, name, access, reason);
        return true;
    }

    /// <summary>比现在多给了（多了能看或能操作）。</summary>
    private bool Gains(DesktopAccess access) => (access.See && !Access.See) || (access.Operate && !Access.Operate);

    /// <summary>
    /// 隔了 1 秒以上、看到的没变：安全界面上（认不出来、暂停着的界面也算）、有围栏时算新的一段——控制端看到的画面可能早就不是这样了，
    /// 之前收到的输入不发。平常桌面上、没有围栏时不算（和 0.8.13 一样：排着的键鼠不丢，也不全部松开）。返回 true = 生效了。
    /// </summary>
    private bool GapBump() => (Kind != RemoteDesktopKind.Normal || FenceArmed) && BumpEpoch();

    /// <summary>以后用的：同一种界面上换了一个提示（前台窗口变了）、换了显示器，也算新的一段。返回 true = 生效了。</summary>
    public bool BumpEpoch()
    {
        if (!_known) return false;
        Apply(Kind, Name, Access, _reason);
        return true;
    }

    /// <summary>采集线程跟不过去（切桌面失败）：这一段的原因改成 CannotFollow，报给控制端，下一段就清掉。</summary>
    public void ReportFollowFailure()
    {
        if (_followFailed) return;
        _followFailed = true;
        FreshTimestamp = null;
        SeenEpoch = -1;
        Generation++;
        _reportPending = true;
    }

    public void Restrict()
    {
        _candidate = null;
        if (!_known) return;
        var (access, reason) = Resolve(Kind);
        if (!Gains(access) && (access != Access || reason != _reason)) Apply(Kind, Name, access, reason);
    }

    public bool FollowFailed => _followFailed;
    public void FollowRecovered()
    {
        if (_followFailed) BumpEpoch();
    }

    /// <summary>ViewerHello：这个控制端能不能跟着走、会不会回 DesktopSeen。返回 true = 能不能看 / 操作因此变了（新的一段）。</summary>
    public bool SetViewer(RemoteViewerFeatures features)
    {
        // 同一个控制端说过的只增不减：说过会回 DesktopSeen、又说不会了，围栏照旧（不然它能借这一下把回到平常桌面那一段的围栏清掉，
        // 对着旧画面点）。换了控制端（ResetPeer）才从头算
        ViewerFollows |= (features & RemoteViewerFeatures.FollowsDesktop) != 0;
        ViewerAcks |= ViewerFollows && (features & RemoteViewerFeatures.AcksDesktop) != 0;
        _reportPending = true;
        if (!_known) return false;
        var (access, reason) = Resolve(Kind);
        if (access == Access && reason == _reason) return false;
        // 多给了：这个界面要已经看准了（连着两次、隔至少 100 ms）。只看了一次的（锁屏那一下会被认成 UAC）等 desktop-watch 再看
        if (Gains(access) && !_screenConfirmed) return false;
        Apply(Kind, Name, access, reason);
        return true;
    }

    /// <summary>DesktopSeen：控制端画出了这一段的新画面。只认会回 DesktopSeen 的控制端说的、只认现在这一段。返回 true = 记下了。</summary>
    public uint? FreshTimestamp { get; private set; }

    public void MarkFresh(uint timestamp)
    {
        if (FreshTimestamp.HasValue || !ViewerAcks || !Access.See || _followFailed) return;
        FreshTimestamp = timestamp;
        _reportPending = true;
    }

    public bool OnSeen(int epoch)
    {
        if (!ViewerAcks || !_known || epoch != Epoch || (FenceArmed && !FreshTimestamp.HasValue)) return false;
        SeenEpoch = epoch;
        return true;
    }

    /// <summary>
    /// 控制端发来的帧里给这里的（ViewerHello、DesktopSeen）；别的（画面确认 FrameAck 也一样）都是 NotMine，不碰围栏。
    /// </summary>
    public GateControl OnControl(ControlFrame frame)
    {
        switch (frame)
        {
            case ControlFrame.ViewerHello h:
                return SetViewer(h.Features) ? GateControl.Changed : GateControl.Handled;
            case ControlFrame.DesktopSeen s:
                OnSeen(s.Epoch);
                return GateControl.Handled;
            default:
                return GateControl.NotMine;
        }
    }

    /// <summary>换了控制端（或者走了）：新来的还没说过 ViewerHello、什么都没看过，重新算一段。</summary>
    public void ResetPeer()
    {
        PeerGeneration++;
        Generation++;
        ViewerFollows = false;
        ViewerAcks = false;
        SeenEpoch = -1;
        FenceArmed = false;
        _armNextNormal = false;
        _statusSee = null;
        _reportPending = true;
        if (!_known) return;
        var (access, reason) = Resolve(Kind);
        Apply(Kind, Name, access, reason);
    }

    /// <summary>收到一个输入时取（拿着锁）：交给键鼠线程的那一份就是它。</summary>
    public GateStamp Snapshot() => new(Generation, Epoch, FenceOpen);

    // 在拆成小段之前检查整条文字，超长时连第一段也不发。
    public bool TextTooLong(string text) => Kind != RemoteDesktopKind.Normal && text.Length > 256;

    /// <summary>
    /// 键鼠线程拿着锁问：这个输入现在还能不能发。attachedName：键鼠线程挂着的桌面，要和当前允许的桌面一致。
    /// 太久没看时不发；本来能发、只因为这个没发的（移动除外）当时就说（<see cref="StaleDropped"/>）。
    /// </summary>
    public bool CanApply(InputItem item, string? attachedName)
    {
        if (!(_known && _mode == RemoteSessionMode.Control && Access.Operate && !_followFailed
                && item.Generation == Generation && item.Epoch == Epoch && item.FenceOpen && FenceOpen
                && attachedName is not null && SameName(attachedName, Name)))
            return false;
        if (Fresh()) return true;
        // 只因为太久没看才没发的。移动不用管；松开没送到的话那个键在对方电脑上还按着，按下、滚轮、文字、特殊键没留下什么
        if (item.Frame is not ControlFrame.MouseMove)
        {
            try
            {
                StaleDropped?.Invoke(item.Frame is ControlFrame.Key { Down: false } or ControlFrame.MouseButton { Down: false });
            }
            catch (Exception)
            {
                // 同 Stale：外面出错也不能让键鼠线程出错
            }
        }
        return false;
    }

    /// <summary>剪贴板只在平常的桌面上、控制模式、现在能操作（刚从安全界面回来、还没看准的那一下不算）、代数没变、最近看过时读写。</summary>
    public bool CanUseClipboard(int generation)
        => _known && Kind == RemoteDesktopKind.Normal && _mode == RemoteSessionMode.Control && Access.Operate && FenceOpen && !_followFailed && generation == Generation && Fresh();

    /// <summary>采集线程拿着锁问：现在能不能看（太久没看时不能：这一帧不编不发）。</summary>
    public bool CanTryCapture() => Access.See && Fresh();
    public bool CanSee() => !_followFailed && CanTryCapture();

    /// <summary>
    /// 采集线程每一轮拿着锁问：desktop-watch 是不是卡死了——连着 <see cref="StuckMs"/> 问到的都是太久没看（它一直没告诉，
    /// 或者每次告诉的都已经是 <see cref="FreshMs"/> 以前看的）。从第一次问到太久没看起算：电脑睡了一觉刚醒，第一次问只是开始算。
    /// 这时画面、键鼠一直停着，控制端那边也没有"已暂停"，不会自己好：结束这次远程、告诉它原因（和键鼠线程卡住一样）。
    /// 现在能不能看都问（暂停着时它卡死了，回到桌面也恢复不了）。
    /// </summary>
    public bool WatchStuck()
    {
        if (_lastProbeAt is not { } last) return false;
        var now = Clock();
        if (now - last <= FreshMs)
        {
            _staleSince = null;
            return false;
        }
        _staleSince ??= now;
        return now - _staleSince >= StuckMs;
    }

    /// <summary>desktop-watch 最近 <see cref="FreshMs"/> 里看过（拿着锁调）。太久没看的这一回第一次发现时触发 <see cref="Stale"/>。</summary>
    private bool Fresh()
    {
        if (_lastProbeAt is not { } last) return false;
        var age = Clock() - last;
        if (age <= FreshMs) return true;
        if (!_staleNoted)
        {
            _staleNoted = true;
            try
            {
                Stale?.Invoke(age);
            }
            catch (Exception)
            {
                // 写日志出错也不能让问它的线程出错
            }
        }
        return false;
    }

    /// <summary>
    /// 有变化就报给控制端（拿着锁调；send 只往发送队列里放，不等）：跟着走的先发 Desktop 帧；能看 / 看不了变了（或者这个控制端还没收到过）再发 Status。
    /// 有一样没发出去就还算没报，下次再来。
    /// </summary>
    public void Report(Func<DesktopFrame, bool> sendDesktop, Func<bool, bool> sendStatus)
    {
        if (!ReportPending) return;
        if (ViewerFollows && !sendDesktop(Frame())) return;
        var see = Access.See && !_followFailed;
        if (_statusSee != see)
        {
            if (!sendStatus(see)) return;
            _statusSee = see;
        }
        _reportPending = false;
    }

    /// <summary>现在的样子写成 Desktop 帧（这一步还不发"有新画面了"、不发能按 Ctrl+Alt+Del）。</summary>
    public DesktopFrame Frame()
        => new(Epoch, Kind, (Access.See && !_followFailed ? RemoteDesktopFlags.See : 0) | (Access.Operate && !_followFailed ? RemoteDesktopFlags.Operate : 0)
            | (FreshTimestamp.HasValue && !_followFailed ? RemoteDesktopFlags.Fresh : 0) | (UacPrompt ? RemoteDesktopFlags.UacPrompt : 0), Reason, FreshTimestamp ?? 0);

    /// <summary>
    /// 现在这个"安全提示"确实是 UAC 提示：Winlogon 上最上面的是系统的 consent.exe，或者平常桌面上前台是它（PromptOnSecureDesktop=0）。
    /// 不是的（Ctrl+Alt+Del 界面等 LogonUI 画的）网页上不写"管理员确认"。
    /// </summary>
    private bool UacPrompt => Access.See && Kind == RemoteDesktopKind.SecurePrompt && (!SameName(Name, DesktopPolicy.WinlogonDesktop) || _hadConsent);

    /// <summary>
    /// 不会回 DesktopSeen 的控制端（老网页、只说了 FollowsDesktop 的）在平常桌面以外一律看不了：围栏要它来开，它不会开。
    /// 本来能看的，原因说成"还不支持"（是它这个版本不行）。
    /// </summary>
    private (DesktopAccess Access, RemoteDesktopReason Reason) Resolve(RemoteDesktopKind kind)
    {
        var (access, reason) = _decide(kind);
        if (kind == RemoteDesktopKind.Normal) return (access, RemoteDesktopReason.None);
        if (!ViewerAcks) return (DesktopAccess.None, access.See ? RemoteDesktopReason.NotYet : reason);
        // 电脑前的人在用（真的键盘鼠标）：安全界面、锁屏上远程只能看，停一会儿
        if (access.Operate && LocalUserActive) return (access with { Operate = false }, RemoteDesktopReason.LocalUser);
        return (access, reason);
    }

    private void Apply(RemoteDesktopKind kind, string? name, DesktopAccess access, RemoteDesktopReason reason)
    {
        // 上一段有围栏、控制端还没说画出来了：这一段接着围（不然隔了一下的同一种界面会把围栏放开）
        var carried = FenceArmed && SeenEpoch != Epoch;
        Generation++;
        FreshTimestamp = null;
        SeenEpoch = -1;
        Epoch = (Epoch + 1) & 0xFFFF;
        Kind = kind;
        Name = name;
        Access = access;
        _reason = reason;
        _followFailed = false;
        _known = true;
        _reportPending = true;
        var secureSeen = access.See && kind != RemoteDesktopKind.Normal;
        FenceArmed = ViewerAcks && (secureSeen || (kind == RemoteDesktopKind.Normal && (_armNextNormal || carried)));
        if (secureSeen) _armNextNormal = true;
        else if (kind == RemoteDesktopKind.Normal) _armNextNormal = false;
    }

    private static bool SameName(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
