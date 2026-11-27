using System.Text.Json.Nodes;
using PrivateChat.Agent.Input;
using PrivateChat.Agent.Platform;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent.Session;

/// <summary>
/// 服务模式：锁屏和键鼠最后的几道闸（docs/DESIGN.md"远程协助：UAC、锁屏"）。
/// - 电脑前的人动了真的键鼠（<see cref="IPresenceSource"/>）：安全界面、锁屏上远程的操作停 5 秒（DesktopGate.LocalUserMs，还能看）。
///   重新锁屏要不要做由服务定（它自己问界面进程看真键鼠），这里看到的只用来让远程停一下。
/// - 锁屏上的每一下操作（按键、文字、鼠标键、特殊键）之前先问服务（每秒最多问一次，<see cref="AnnounceLockOperation"/>）：服务记下来才做；
///   送进去了再报一声（<see cref="NoteDelivered"/>）。重新锁屏按服务看到的解锁和这两样来定。
/// - 注入之前最后再看一眼（<see cref="StillShownForInput"/>）：现在的界面、锁屏标志、控制台、Winlogon 上最上面的窗口要和 gate 看准的一样，
///   不一样就丢掉、请 desktop-watch 马上再看（同一个桌面名字上换了界面：UAC 换成了锁屏密码框、平常桌面换成了锁屏幕布）。
/// - 全部松开只在现在确实允许的界面上发（<see cref="ReleaseAllowedHere"/>）。
/// - 收尾：服务先说 quiesce（键鼠都不再发），再决定要不要锁回去，最后 stop 里告诉结果（写进最后的遥测）。
/// 普通模式没有这些。
/// </summary>
public sealed partial class SessionRunner
{
    private IPresenceSource? _presence;
    private long? _physicalSeen;
    /// <summary>键鼠线程上用的探测（每个线程各用各的）。</summary>
    private IDesktopProbe? _injectProbe;
    /// <summary>服务最近一次说"可以在锁屏上操作"是什么时候（SleepClock）。</summary>
    // "很久以前"：不用 long.MinValue（now - MinValue 会溢出成负数，"刚刚做过"就成立了）
    private const long LongAgo = -(1L << 40);
    private long _lockOperationAnnouncedAt = LongAgo;
    private long _lockOperationReportedAt = LongAgo;
    private long? _lastLockOperation;
    private bool _quiesced;
    private (bool UnlockedByRemote, bool Relocked) _secureOutcome;
    /// <summary>说过"服务不让在锁屏上操作"没有（每次远程说一次）。</summary>
    private int _announceRefusedLogged;

    /// <summary>服务问一次"这一下可以在锁屏上做吗"最多管这么久。</summary>
    private const int LockAnnounceMs = 1000;

    /// <summary>最后报给服务的是第几次桌面状态（剪贴板、Ctrl+Alt+Del 的请求带上，服务对不上就不做）。</summary>
    internal int DesktopSequence => Volatile.Read(ref _auditSequence) - 1;

    /// <summary>desktop-watch 起来之前调：建看键鼠的那个（它自己一个线程）。</summary>
    private void StartLockScreen(ServiceSession service)
    {
        try { _presence = service.Presence?.Invoke() ?? new NoPresence(); }
        catch (Exception ex)
        {
            AgentLog.Warn($"看不到电脑前的人有没有动键鼠：{ex.Message}");
            _presence = new NoPresence();
        }
    }

    /// <summary>desktop-watch 每次把看到的交给 gate 之前（拿着 _desktop 锁）：电脑前的人动没动键鼠。</summary>
    private void ObserveLockScreen(DesktopSnapshot snapshot, long now)
    {
        if (_presence?.LastPhysicalAt is not { } physical || physical == _physicalSeen) return;
        _physicalSeen = physical;
        _gate!.NotePhysical(physical);
    }

    private static bool IsOperation(ControlFrame frame)
        => frame is ControlFrame.Key { Down: true } or ControlFrame.MouseButton { Down: true } or ControlFrame.Text or ControlFrame.SpecialKey or ControlFrame.Wheel;

    /// <summary>
    /// 键鼠线程上、锁外：锁屏上的操作先问服务（服务按自己手里的上限放行，先落盘再回答）。问不到、不让：这一下不做。
    /// 一秒里问过一次就不再问（服务那边只要知道"什么时候还在操作"，精确到一秒就够）。
    /// </summary>
    private bool AnnounceLockOperation(InputItem item)
    {
        if (!IsOperation(item.Frame)) return true;
        lock (_desktop)
            if (_gate!.Kind != RemoteDesktopKind.LockScreen) return true;
        var now = SleepClock.Now;
        if (now - Volatile.Read(ref _lockOperationAnnouncedAt) < LockAnnounceMs) return true;
        if (_service?.AnnounceLockOperation is not { } announce) return false;
        if (!announce(now, _cts.Token))
        {
            if (Interlocked.Exchange(ref _announceRefusedLogged, 1) == 0) AgentLog.Warn("服务这次没让在锁屏上操作（或者没回话），这一下没做");
            return false;
        }
        Volatile.Write(ref _lockOperationAnnouncedAt, now);
        return true;
    }

    /// <summary>拿着 _desktop 锁：锁屏上的操作要服务刚刚说过"可以"（问完到真做之间界面换成了锁屏的，没问过，不做）。</summary>
    private bool LockOperationAnnounced(InputItem item)
        => _gate!.Kind != RemoteDesktopKind.LockScreen || !IsOperation(item.Frame)
           || SleepClock.Now - Volatile.Read(ref _lockOperationAnnouncedAt) <= LockAnnounceMs + 500;

    /// <summary>拿着 _desktop 锁：这一下送进去了。锁屏上的要报给服务（最多半秒一次，收尾时 quiesce 里再报最后一次）。</summary>
    private void NoteDelivered(ControlFrame frame)
    {
        if (_gate!.Kind != RemoteDesktopKind.LockScreen || !IsOperation(frame)) return;
        var now = SleepClock.Now;
        _lastLockOperation = now;
        if (now - _lockOperationReportedAt < 500) return;
        _lockOperationReportedAt = now;
        _service?.NotifyService?.Invoke("lockOperated", new JsonObject { ["at"] = now });
    }

    /// <summary>
    /// 拿着 _desktop 锁、在键鼠线程上：注入之前最后看一眼现在的样子和 gate 看准的是不是一回事（移动不看：落在哪都不会点下去）。
    /// 不一样：这一下不做，请 desktop-watch 马上再看（它会换段，排着的都作废）。
    /// </summary>
    private bool StillShownForInput(ControlFrame frame)
    {
        if (frame is ControlFrame.MouseMove || _service is not { } service) return true;
        var gate = _gate!;
        var probe = _injectProbe ??= service.Probe is SystemDesktopProbe ? new SystemDesktopProbe(service.OwnSession) : service.Probe;
        DesktopSnapshot s;
        try { s = probe.Snapshot(); }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
        {
            _watch?.RequestRecheck();
            return false;
        }
        var kind = DesktopPolicy.Classify(s);
        if (gate.LockHeld && kind is RemoteDesktopKind.Normal or RemoteDesktopKind.SecurePrompt) kind = RemoteDesktopKind.LockScreen;
        var same = kind == gate.Kind && string.Equals(s.Name, gate.Name, StringComparison.OrdinalIgnoreCase)
            && (gate.TopWindow == 0 || s.TopWindow == gate.TopWindow) && (!gate.SawConsentProcess || s.ConsentRunning);
        if (!same) _watch?.RequestRecheck();
        return same;
    }

    /// <summary>
    /// 拿着 _desktop 锁：全部松开能不能在 current 这个桌面上发。允许操作的那个桌面上可以；平常的桌面上要 gate 现在确实看到的是平常的桌面
    /// （没锁、服务没说按锁屏算）；最后都要和现在的样子对得上（<see cref="StillShownForInput"/>）。
    /// </summary>
    private bool ReleaseAllowedHere(string? current, string? target)
    {
        var gate = _gate!;
        if (current is null) return false;
        var onTarget = target is not null && string.Equals(current, target, StringComparison.OrdinalIgnoreCase) && gate.Access.Operate;
        var onNormal = gate.Known && gate.Kind == RemoteDesktopKind.Normal && !gate.LockHeld
            && string.Equals(current, InputDesktop.Default, StringComparison.OrdinalIgnoreCase) && string.Equals(gate.Name, InputDesktop.Default, StringComparison.OrdinalIgnoreCase);
        return (onTarget || onNormal) && StillShownForInput(new ControlFrame.ReleaseAll());
    }

    /// <summary>服务说要收尾了：键鼠都不再发（gate 那边不放行），返回最后一次锁屏上的操作。</summary>
    internal JsonObject Quiesce()
    {
        lock (_desktop)
        {
            _quiesced = true;
            return new JsonObject { ["lastOperatedAt"] = _lastLockOperation };
        }
    }

    /// <summary>服务定下的结果（远程替人解了锁没有、服务看到锁回去了没有），写进最后的遥测。</summary>
    internal void SetSecureOutcome(bool unlockedByRemote, bool relocked)
    {
        lock (_desktop) _secureOutcome = (unlockedByRemote, relocked);
    }

    private void StopLockScreen()
    {
        try { _presence?.Dispose(); }
        catch (Exception ex) { AgentLog.Warn($"收看键鼠的线程时出错：{ex.Message}"); }
    }
}
