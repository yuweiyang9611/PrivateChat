namespace PrivateChat.Agent.Session;

// 这个文件不碰 Windows（测试项目把它直接编进去）。

/// <summary>
/// 远程替人解了锁（<see cref="RelockTracker"/> 认出来的）。At：解锁的那一刻；LastInjectedAt：解锁前远程最后一次在锁屏上打字、按键；
/// Certain：解锁前 10 秒里电脑前有没有人动键鼠是确实看得到的（看不到 LogonUI 上的真键鼠时 false）。都是 Environment.TickCount64 上的毫秒。
/// </summary>
public sealed record RemoteUnlock(long At, long LastInjectedAt, bool Certain);

/// <summary>锁屏标志变了以后要告诉服务的：远程替人解了锁 / 后来是电脑前的人自己解的锁（之前那次不算了）。</summary>
public enum UnlockEvent { None, Remote, Local }

/// <summary>
/// 结束时要不要把电脑锁回去（docs/DESIGN.md"远程协助：UAC、锁屏"；用户定的：解锁前 10 秒内远程在锁屏上操作过、之后电脑前没人用，结束时才锁回去）。
/// 只看会话的锁屏标志（WTS）从"锁着"变成"没锁"的那一下，不看界面种类：锁屏 → UAC → 平常桌面这样的解锁动画也认得出来。
/// - <see cref="OnInjected"/>：远程注入了按键、文字（锁屏标志说锁着时才记）。
/// - <see cref="OnPhysical"/>：电脑前的人动了真的键鼠（原始输入里设备号不是 0；远程注入的是 0）。
/// - <see cref="OnLockFlag"/>：锁屏标志。锁着 → 没锁，而且 10 秒内远程打过字、这 10 秒里（锁着的时候）没看到电脑前有人动：远程替人解了锁。
///   不是这样的解锁（电脑前的人自己解的、睡醒以后解的）：之前记的远程解锁作废。
/// - <see cref="LocalSinceUnlock"/>：远程解锁之后电脑前有人用过（true）、没有（false）、看不到真键鼠所以不知道（null）。
/// 拿着桌面状态锁调。
/// </summary>
public sealed class RelockTracker(bool presenceAvailable, bool coversLogonUi)
{
    /// <summary>解锁前多久以内远程打过字才算远程解的锁；也是"解锁前电脑前有没有人动"看的那一段。</summary>
    public const int WindowMs = 10_000;

    private bool? _locked;
    private long? _injectedWhileLocked;
    /// <summary>锁屏标志说锁着时最近一次真的键鼠（锁屏之前的不算：自己按 Win+L 走开的不算"有人在"）。</summary>
    private long? _physicalWhileLocked;
    private bool _localSinceUnlock;

    /// <summary>这次远程里最近一次远程替人解了锁（之后电脑前的人自己锁上又解开的话清掉）。</summary>
    public RemoteUnlock? UnlockedByRemote { get; private set; }

    /// <summary>锁屏标志最近说的是锁着。</summary>
    public bool Locked => _locked == true;

    public bool? LocalSinceUnlock => UnlockedByRemote is null ? null : _localSinceUnlock ? true : presenceAvailable ? false : null;

    /// <summary>远程注入了按键、文字。</summary>
    public void OnInjected(long at)
    {
        if (_locked == true) _injectedWhileLocked = at;
    }

    /// <summary>电脑前的人动了真的键鼠。返回 true = 这是远程解锁之后第一次（要告诉服务）。</summary>
    public bool OnPhysical(long at)
    {
        if (_locked == true && (_physicalWhileLocked is not { } old || at > old)) _physicalWhileLocked = at;
        if (UnlockedByRemote is not { } unlock || at <= unlock.At || _localSinceUnlock) return false;
        _localSinceUnlock = true;
        return true;
    }

    /// <summary>锁屏标志（问不到是 null，不算变化）。</summary>
    public UnlockEvent OnLockFlag(bool? locked, long at)
    {
        if (locked is not { } now) return UnlockEvent.None;
        var was = _locked;
        _locked = now;
        if (was != true || now) return UnlockEvent.None;
        var injected = _injectedWhileLocked;
        _injectedWhileLocked = null;
        var remote = injected is { } i && at - i <= WindowMs;
        var someoneHere = _physicalWhileLocked is { } p && p > at - WindowMs && p <= at;
        _physicalWhileLocked = null;
        if (remote && !someoneHere)
        {
            UnlockedByRemote = new RemoteUnlock(at, injected!.Value, presenceAvailable && coversLogonUi);
            _localSinceUnlock = false;
            return UnlockEvent.Remote;
        }
        var had = UnlockedByRemote is not null;
        UnlockedByRemote = null;
        _localSinceUnlock = false;
        return had ? UnlockEvent.Local : UnlockEvent.None;
    }
}
