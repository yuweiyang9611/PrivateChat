using System.Text.Json.Nodes;
using PrivateChat.Agent.Input;
using PrivateChat.Agent.Platform;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent.Session;

/// <summary>
/// 服务模式：锁屏和键鼠最后的几道闸（docs/DESIGN.md"远程协助：UAC、锁屏"）。
/// - 电脑前的人动了真的键鼠（<see cref="IPresenceSource"/>）：安全界面、锁屏上远程的操作停 5 秒（DesktopGate.LocalUserMs，还能看）。
///   看不到真键鼠时（这台电脑上建不起来）日志里说一次，远程照常操作；重新锁屏要不要做由服务定（它问界面进程）。
/// - 每个输入（拖着的鼠标移动也算）之前，在键鼠线程上、锁外、挂上目标桌面以后看一眼现在的样子（<see cref="PrepareInput"/>：界面、锁屏标志、
///   控制台、Winlogon 上最上面的窗口、前台窗口和它是不是 consent.exe）；锁里只对这一眼够不够新、代数变没变、和 gate 看准的是不是一回事
///   （<see cref="InputStillShown"/>）。这样慢的探测不占着大家共用的那把锁。
/// - 安全界面、锁屏上每一段第一次放进去的那个输入，记下前台窗口；这一段之后的都要还是那个窗口，换了就让 gate 重新确认（段号换掉，要再画一次新画面）。
/// - UAC：前台窗口要是系统的 consent.exe 的（不光是最上面看得见的窗口）。
/// - 锁屏上的每一下操作之前先拿服务给的许可（<see cref="PrepareInput"/>：服务先落盘、给一个编号和到期时刻，到期时刻在服务那边定，用两边共用的
///   含睡眠的时钟）；送进去了（InputController.Delivered 真的变了）再带着编号报一声。没拿到许可就不做，告诉控制端"没送到，请再输一次"（网页不自动重发）。
/// - 全部松开和输入一样过这些闸，还要围栏开着、最近看过、没在收尾（<see cref="ReleaseAllowedHere"/>）。
/// 普通模式没有这些。
/// </summary>
public sealed partial class SessionRunner
{
    private IPresenceSource? _presence;
    private long? _physicalSeen;
    /// <summary>键鼠线程上用的探测（每个线程各用各的）。</summary>
    private IDesktopProbe? _injectProbe;
    // "很久以前"：不用 long.MinValue（now - MinValue 会溢出成负数，"刚刚做过"就成立了）
    private const long LongAgo = -(1L << 40);
    /// <summary>键鼠线程锁外看的那一眼（只有键鼠线程读写）。At：Environment.TickCount64。</summary>
    private (DesktopSnapshot Snapshot, long At, int Generation, nint Window, bool Consent)? _observation;
    /// <summary>这一眼最多用这么久（锁外看完到锁里注入之间）。</summary>
    private const int ObservationMs = 250;
    /// <summary>安全界面、锁屏上这一段放进去的输入落在哪个前台窗口上（拿着 _desktop 锁读写）。</summary>
    private (int Epoch, nint Window)? _inputWindow;
    /// <summary>按着没松开的鼠标键有几个（拖着的时候移动也要过闸）。</summary>
    private int _buttonsHeld;
    /// <summary>服务给的锁屏操作许可（编号、到期时刻：SleepClock）。键鼠线程写，锁里读。</summary>
    private (long Id, long ExpiresAt)? _permit;
    private long _lockOperationReportedAt = LongAgo;
    private (long At, long Permit)? _lastLockOperation;
    private bool _quiesced;
    private (bool UnlockedByRemote, bool Relocked) _secureOutcome;
    private long _dropNoticeAt = LongAgo;
    private int _presenceMissingLogged;

    /// <summary>许可还剩不到这么久就先换一个新的（别在一串字中间过期）。</summary>
    private const int PermitRenewMs = 1000;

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

    /// <summary>desktop-watch 每次把看到的交给 gate 之前（拿着 _desktop 锁）：电脑前的人动没动键鼠（时刻是 SleepClock 上的，换成 gate 的钟）。</summary>
    private void ObserveLockScreen(DesktopSnapshot snapshot, long now)
    {
        if (_presence is not { } presence) return;
        if (!presence.Available)
        {
            if (Interlocked.Exchange(ref _presenceMissingLogged, 1) == 0)
                AgentLog.Warn("看不到电脑前的人有没有动真的键鼠：锁屏、安全界面上远程不会因为有人在而停下（重新锁屏照样按服务看到的来）");
            return;
        }
        if (presence.LastPhysicalAt is not { } physical || physical == _physicalSeen) return;
        _physicalSeen = physical;
        _gate!.NotePhysical(_gate.Clock() - Math.Max(0, SleepClock.Now - physical));
    }

    private static bool IsOperation(ControlFrame frame)
        => frame is ControlFrame.Key { Down: true } or ControlFrame.MouseButton { Down: true } or ControlFrame.Text or ControlFrame.SpecialKey or ControlFrame.Wheel;

    /// <summary>这个输入要不要过最后那道闸（移动只在拖着的时候要）。</summary>
    private bool NeedsCheck(ControlFrame frame) => frame is not ControlFrame.MouseMove || Volatile.Read(ref _buttonsHeld) > 0;

    /// <summary>
    /// 键鼠线程上、锁外、挂上目标桌面以后：看一眼现在的样子（慢的探测在这里做，不占着锁）；锁屏上的操作先拿服务的许可。
    /// 返回 false = 这一下不做（全部松开就先欠着）。
    /// </summary>
    private bool PrepareInput(InputItem item)
    {
        if (_service is not { } service || !NeedsCheck(item.Frame)) return true;
        var probe = _injectProbe ??= service.Probe is SystemDesktopProbe ? new SystemDesktopProbe(service.OwnSession) : service.Probe;
        int generation;
        RemoteDesktopKind kind;
        lock (_desktop) (generation, kind) = (_gate!.Generation, _gate.Kind);
        try
        {
            var s = probe.Snapshot();
            var (window, consent) = probe.InputTarget(s);
            _observation = (s, Environment.TickCount64, generation, window, consent);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or System.ComponentModel.Win32Exception)
        {
            _observation = null;
            _watch?.RequestRecheck();
            return false;
        }
        if (kind != RemoteDesktopKind.LockScreen || !IsOperation(item.Frame)) return true;
        var now = SleepClock.Now;
        if (_permit is { } held && held.ExpiresAt - now > PermitRenewMs) return true;
        var permit = service.AnnounceLockOperation?.Invoke(now, _cts.Token);
        if (permit is { Ok: true } p)
        {
            _permit = (p.Permit, p.ExpiresAt);
            return true;
        }
        TellDropped(item.Frame, "锁屏上这一下没送到对方电脑，请再试一次");
        return false;
    }

    /// <summary>告诉控制端刚才的没送到（网页不会自己重发，请人再输一次），最多 3 秒一次。</summary>
    private void TellDropped(ControlFrame frame, string text)
    {
        if (!IsOperation(frame)) return;
        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref _dropNoticeAt);
        if (now - last < 3000 || Interlocked.CompareExchange(ref _dropNoticeAt, now, last) != last) return;
        Send(RemoteFrames.Status(RemoteStatusCode.Unsupported, text));
    }

    /// <summary>
    /// 拿着 _desktop 锁：锁外看的那一眼够新（250 ms 内）、这中间 gate 没换代、看到的和 gate 看准的是一回事；租约没过期、没在收尾；
    /// UAC 上前台是 consent.exe 的；安全界面、锁屏上前台窗口还是这一段第一次放进去时的那个；锁屏上的操作有没过期的许可。
    /// 对不上：这一下不做，请 desktop-watch 再看；前台窗口换了还让 gate 重新确认（段号换掉）。
    /// </summary>
    private bool InputStillShown(InputItem item, bool releaseOnNormal = false)
    {
        if ((_quiesced && !releaseOnNormal) || Suspended() && _gate!.Kind != RemoteDesktopKind.Normal) return false;
        if (!NeedsCheck(item.Frame)) return true;
        var gate = _gate!;
        if (_observation is not { } o || Environment.TickCount64 - o.At > ObservationMs || o.Generation != gate.Generation) return Mismatch(item);
        var kind = DesktopPolicy.Classify(o.Snapshot);
        if (gate.LockHeld && kind is RemoteDesktopKind.Normal or RemoteDesktopKind.SecurePrompt) kind = RemoteDesktopKind.LockScreen;
        if (kind != gate.Kind || !string.Equals(o.Snapshot.Name, gate.Name, StringComparison.OrdinalIgnoreCase)
            || (gate.TopWindow != 0 && o.Snapshot.TopWindow != gate.TopWindow) || (gate.SawConsentProcess && !o.Snapshot.ConsentRunning))
            return Mismatch(item);
        if (gate.Kind == RemoteDesktopKind.Normal) return true;
        // UAC：前台（键鼠落到的）是系统的 consent.exe 的，不光是最上面看得见的窗口（Ctrl+Alt+Del 界面上没有 consent.exe，不要求）
        if (gate.RequiresConsentForeground && !o.Consent) return Mismatch(item);
        if (_inputWindow is { } bound && bound.Epoch == gate.Epoch)
        {
            if (bound.Window != o.Window)
            {
                AgentLog.Info("安全界面上前台窗口换了：这一下不做，重新确认这个界面");
                gate.ReconfirmForeground();
                return Mismatch(item);
            }
        }
        else _inputWindow = (gate.Epoch, o.Window);
        if (gate.Kind == RemoteDesktopKind.LockScreen && IsOperation(item.Frame) && (_permit is not { } p || SleepClock.Now > p.ExpiresAt))
        {
            TellDropped(item.Frame, "锁屏上这一下没送到对方电脑，请再试一次");
            return false;
        }
        return true;
    }

    private bool Mismatch(InputItem item)
    {
        _watch?.RequestRecheck();
        if (item.Frame is ControlFrame.Text) TellDropped(item.Frame, "对方电脑的界面刚换了，刚才的字没打完，请看一下再输");
        return false;
    }

    /// <summary>拿着 _desktop 锁：这一下送进去了（InputController 真的往系统里送了）。锁屏上的带着许可编号报给服务（最多半秒一次，quiesce 里再报最后一次）。</summary>
    private void NoteDelivered(ControlFrame frame, bool reached)
    {
        switch (frame)
        {
            case ControlFrame.MouseButton { Down: true }:
                Interlocked.Increment(ref _buttonsHeld);
                break;
            case ControlFrame.MouseButton { Down: false }:
                if (Volatile.Read(ref _buttonsHeld) > 0) Interlocked.Decrement(ref _buttonsHeld);
                break;
            case ControlFrame.ReleaseAll:
                Volatile.Write(ref _buttonsHeld, 0);
                break;
        }
        if (!reached || _gate!.Kind != RemoteDesktopKind.LockScreen || !IsOperation(frame) || _permit is not { } permit) return;
        var now = SleepClock.Now;
        _lastLockOperation = (now, permit.Id);
        if (now - _lockOperationReportedAt < 500) return;
        _lockOperationReportedAt = now;
        _service?.NotifyService?.Invoke("lockOperated", new JsonObject { ["at"] = now, ["permit"] = permit.Id });
    }

    /// <summary>
    /// 拿着 _desktop 锁：全部松开能不能在 current 这个桌面上发。允许操作的那个安全桌面上：还要围栏开着、最近看过、租约没过期、没在收尾；
    /// 平常的桌面上要 gate 现在确实看到的是平常的桌面（没锁、服务没说按锁屏算）。都要和锁外看的那一眼对得上（<see cref="InputStillShown"/>）。
    /// </summary>
    private bool ReleaseAllowedHere(string? current, string? target)
    {
        var gate = _gate!;
        if (current is null) return false;
        var onTarget = target is not null && string.Equals(current, target, StringComparison.OrdinalIgnoreCase) && gate.Access.Operate
            && gate.FenceOpen && gate.CanSee() && !_quiesced && !Suspended();
        var onNormal = gate.Known && gate.Kind == RemoteDesktopKind.Normal && !gate.LockHeld
            && string.Equals(current, InputDesktop.Default, StringComparison.OrdinalIgnoreCase) && string.Equals(gate.Name, InputDesktop.Default, StringComparison.OrdinalIgnoreCase);
        if (!onTarget && !onNormal) return false;
        // 平常桌面上的全部松开收尾时也要发（别把键留在按下）；安全界面上的照输入的规矩
        return InputStillShown(new InputItem(new ControlFrame.ReleaseAll(), gate.Generation), releaseOnNormal: onNormal && !onTarget);
    }

    /// <summary>服务说要收尾了：键鼠都不再发（平常桌面上的全部松开除外），返回最后一次锁屏上送进去的操作和它的许可编号。</summary>
    internal JsonObject Quiesce()
    {
        lock (_desktop)
        {
            _quiesced = true;
            return new JsonObject { ["lastOperatedAt"] = _lastLockOperation?.At, ["permit"] = _lastLockOperation?.Permit };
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
