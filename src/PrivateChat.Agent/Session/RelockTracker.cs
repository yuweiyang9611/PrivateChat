namespace PrivateChat.Agent.Session;

// 这个文件不碰 Windows（测试项目把它直接编进去）。

/// <summary>
/// 远程替人解了锁（服务这边认出来的）。At：服务看到会话解锁的那一刻；LastOperationAt：解锁前远程最后一次在锁屏上操作的时刻；
/// Certain：那次操作是工作进程报了"已经送进去"的（false = 只有"要操作了"的记录，工作进程没来得及报就没了）。
/// 都是 <see cref="SleepClock"/> 上的毫秒（含睡眠的开机以来毫秒数，同一次开机里各进程一样）。
/// </summary>
public sealed record RemoteUnlock(long At, long LastOperationAt, bool Certain);

/// <summary>
/// 结束时要不要把电脑锁回去（docs/DESIGN.md"远程协助：UAC、锁屏"；用户定的规则，照字面做）：
/// 解锁前 10 秒内远程在锁屏上成功操作过（按键、文字、鼠标键、特殊键，真送进去了的才算），而且解锁之后电脑前没人用过，结束时才锁回去。
/// 解锁之前电脑前的人动过键鼠不算数（不否决）。
/// 服务拿着自己的锁用，输入都是服务自己能确认的：
/// - <see cref="OnOperating"/>：工作进程在锁屏上操作之前问过服务（服务先记下来、落盘，才让它操作）；
/// - <see cref="OnOperated"/>：工作进程报"送进去了"（只会让服务更小心：多一个锁回去的理由）；
/// - <see cref="OnLockFlag"/>：服务自己看到的锁屏标志（WTS）；
/// - <see cref="OnLocalUse"/>：界面进程（登录用户的身份）看到的真键鼠。
/// 解锁之后等 <see cref="GraceMs"/>（"送进去了"可能比服务看到解锁晚一点到）再判（<see cref="Evaluate"/>）：
/// 有"送进去了"在窗口里：确定；工作进程已经没了、只有"要操作了"在窗口里：不确定，也锁回去（宁可让人再解一次）。
/// </summary>
public sealed class RelockTracker
{
    /// <summary>解锁前多久以内远程操作过才算远程解的锁。</summary>
    public const int WindowMs = 10_000;
    /// <summary>看到解锁以后等这么久再判。</summary>
    public const int GraceMs = 1000;

    private bool? _locked;
    private long? _lockedSince;
    private long _lockedMs;
    private long? _lastOperating;
    private long? _lastOperated;
    private long? _pendingUnlock;

    /// <summary>远程替人解了锁、还没被"之后有人用了"取消（结束时要锁回去）。</summary>
    public RemoteUnlock? Obligation { get; private set; }
    /// <summary>远程解锁之后电脑前有人用过。</summary>
    public bool LocalUseAfterUnlock { get; private set; }
    /// <summary>这次远程里远程在锁屏上操作过（"要操作了"的也算：用来写给电脑前的人的话"看了 / 操作了"）。</summary>
    public bool Operated => _lastOperating is not null || _lastOperated is not null;
    /// <summary>服务看到的锁屏标志最近是锁着。</summary>
    public bool Locked => _locked == true;
    /// <summary>有一次解锁在等着判。</summary>
    public long? PendingUnlock => _pendingUnlock;

    /// <summary>这次远程里会话锁着的总时间（到 now 为止）。</summary>
    public long LockedMs(long now) => _lockedMs + (_lockedSince is { } since ? Math.Max(0, now - since) : 0);

    public void OnOperating(long at) => _lastOperating = Max(_lastOperating, at);

    public void OnOperated(long at) => _lastOperated = Max(_lastOperated, at);

    /// <summary>服务看到的锁屏标志（问不到是 null，不算变化）。返回 true = 刚解锁（过 <see cref="GraceMs"/> 再调 <see cref="Evaluate"/>）。</summary>
    public bool OnLockFlag(bool? locked, long at)
    {
        if (locked is not { } now) return false;
        var was = _locked;
        _locked = now;
        if (now)
        {
            _lockedSince ??= at;
            return false;
        }
        if (_lockedSince is { } since)
        {
            _lockedMs += Math.Max(0, at - since);
            _lockedSince = null;
        }
        if (was != true) return false;
        _pendingUnlock = at;
        return true;
    }

    /// <summary>
    /// 判那一次解锁是不是远程解的。workerAlive：工作进程还在（在的话只认"送进去了"）。返回 true = 刚定下要锁回去。
    /// 判出来是电脑前的人自己解的：之前那次远程解锁作废（电脑前的人回来了）。
    /// </summary>
    public bool Evaluate(bool workerAlive)
    {
        if (_pendingUnlock is not { } at) return false;
        _pendingUnlock = null;
        var operated = InWindow(_lastOperated, at);
        var attempted = !workerAlive && InWindow(_lastOperating, at);
        if (operated || attempted)
        {
            Obligation = new RemoteUnlock(at, operated ? _lastOperated!.Value : _lastOperating!.Value, operated);
            LocalUseAfterUnlock = false;
            return true;
        }
        Obligation = null;
        LocalUseAfterUnlock = false;
        return false;
    }

    /// <summary>电脑前的人用了真键鼠（界面进程看到的）。返回 true = 这是远程解锁之后第一次（不用锁回去了）。</summary>
    public bool OnLocalUse(long at)
    {
        if (Obligation is not { } unlock || at <= unlock.At || LocalUseAfterUnlock) return false;
        LocalUseAfterUnlock = true;
        return true;
    }

    private static bool InWindow(long? t, long at) => t is { } v && v <= at && at - v <= WindowMs;

    private static long? Max(long? a, long b) => a is { } x && x > b ? x : b;
}

/// <summary>
/// 含睡眠的毫秒时钟（GetTickCount64：开机以来，睡眠也算）。.NET 11 起 Environment.TickCount64 在 Windows 上不算睡眠的时间，
/// "解锁前 10 秒"、开机时间都要用这个，不然睡一觉回来的旧时间会像是刚刚的。
/// </summary>
public static class SleepClock
{
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern ulong GetTickCount64();

    /// <summary>测试换成假的。</summary>
    public static Func<long> Source { get; set; } = () => OperatingSystem.IsWindows() ? (long)GetTickCount64() : Environment.TickCount64;

    public static long Now => Source();

    /// <summary>这次开机（Unix 分钟，含睡眠的时钟算的，睡醒前后一样）。</summary>
    public static long BootMinute(DateTimeOffset now, long sleepInclusiveTicks) => (now.ToUnixTimeMilliseconds() - sleepInclusiveTicks + 30_000) / 60_000;
}
