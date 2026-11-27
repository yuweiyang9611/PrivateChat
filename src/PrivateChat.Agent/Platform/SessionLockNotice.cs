namespace PrivateChat.Agent.Platform;

/// <summary>
/// 服务收到的"会话锁定 / 解锁"通知（SCM 的 SERVICE_CONTROL_SESSIONCHANGE，7 = 锁定、8 = 解锁），按 Windows 会话记一个"按锁屏算"的标志：
/// - 锁定通知一到就按锁屏算（WTS 的锁屏标志、输入桌面可能还没跟上）；
/// - 只有收到解锁通知、而且会话自己的锁屏标志也说没锁（WTSSessionInfoEx）才放开：两样都对上才算"确认解锁了"，没确认就一直按锁屏算；
/// - 服务（这个进程）第一次问到某个会话时先对一下现在的锁屏标志：没锁就不按锁屏算；锁着或问不到就按锁屏算，要等之后的解锁通知加锁屏标志
///   一起确认了才放开（服务刚起来、错过了之前的锁定通知也不会漏，光看锁屏标志不放开）；
/// - 每变一次代数（Generation）加一，只增不减：工作进程只认比自己手里新的（通知晚到、乱序都不会把已经锁上的又放开）。
/// 工作进程里的 DesktopGate 按这个标志把平常桌面、UAC 都当锁屏（见 <see cref="Session.DesktopGate.HoldLock"/>）；
/// 服务自己批 UAC 的画面、Ctrl+Alt+Del 时也看它。
/// </summary>
internal static class SessionLockNotice
{
    /// <summary>收到解锁通知后，最多这么久里每 100 ms 对一次锁屏标志（标志比通知晚一点）。</summary>
    private const int ConfirmMs = 10_000;

    private sealed class State
    {
        public long Generation;
        public bool Held;
        /// <summary>收到过解锁通知（或者是刚起来对过的）：锁屏标志说没锁就可以放开。</summary>
        public bool UnlockSeen;
    }

    private static readonly Lock Sync = new();
    private static readonly Dictionary<uint, State> States = [];
    private static long _generation;

    /// <summary>某个会话按不按锁屏算变了：(会话, 代数, 按锁屏算)。在线程池上触发。</summary>
    internal static event Action<uint, long, bool>? Changed;

    /// <summary>问会话的锁屏标志（默认问 Windows）。</summary>
    internal static Func<uint, ConsoleSession.LockState> LockFlag { get; set; } = ConsoleSession.Lock;

    /// <summary>现在这个会话按不按锁屏算、是第几代（顺便看一眼能不能放开）。</summary>
    internal static (long Generation, bool Held) Current(uint session)
    {
        (long, bool) result;
        bool released;
        lock (Sync)
        {
            var state = Get(session);
            released = TryRelease(session, state);
            result = (state.Generation, state.Held);
        }
        if (released) Raise(session, result.Item1, false);
        return result;
    }

    internal static bool IsHeld(uint session) => Current(session).Held;

    /// <summary>锁定通知（SCM 线程上调，不等）。</summary>
    internal static void Record(uint session)
    {
        long generation;
        lock (Sync)
        {
            var state = Get(session);
            state.Generation = generation = ++_generation;
            state.Held = true;
            state.UnlockSeen = false;
        }
        Raise(session, generation, true);
    }

    /// <summary>解锁通知（SCM 线程上调，不等）：后台对锁屏标志，确认了才放开。</summary>
    internal static void Unlocked(uint session)
    {
        long generation;
        lock (Sync)
        {
            var state = Get(session);
            if (!state.Held) return;
            state.UnlockSeen = true;
            generation = state.Generation;
        }
        _ = Task.Run(async () =>
        {
            for (var waited = 0; waited <= ConfirmMs; waited += 100)
            {
                lock (Sync)
                {
                    // 这中间又锁上了（新的一代）：这一轮不管了，等下一次解锁通知
                    if (!States.TryGetValue(session, out var state) || state.Generation != generation || !state.Held) return;
                }
                if (Current(session) is { Held: false }) return;
                await Task.Delay(100);
            }
            AgentLog.Warn($"会话 {session} 收到了解锁通知，但 {ConfirmMs / 1000} 秒里锁屏标志一直没说已解锁：仍按锁屏算");
        });
    }

    private static State Get(uint session)
    {
        if (States.TryGetValue(session, out var state)) return state;
        // 第一次问到这个会话：对一下现在的锁屏标志（服务刚起来，之前的通知收不到）
        var unlocked = SafeLockFlag(session) == ConsoleSession.LockState.Unlocked;
        state = new State { Generation = ++_generation, Held = !unlocked, UnlockSeen = false };
        States[session] = state;
        return state;
    }

    /// <summary>拿着 Sync 调：收到过解锁通知、锁屏标志也说没锁了，就放开（新的一代）。返回 true = 刚放开。</summary>
    private static bool TryRelease(uint session, State state)
    {
        if (!state.Held || !state.UnlockSeen || SafeLockFlag(session) != ConsoleSession.LockState.Unlocked) return false;
        state.Held = false;
        state.Generation = ++_generation;
        return true;
    }

    private static ConsoleSession.LockState SafeLockFlag(uint session)
    {
        try { return LockFlag(session); }
        catch (Exception) { return ConsoleSession.LockState.Unknown; }
    }

    private static void Raise(uint session, long generation, bool held)
    {
        var notify = Changed;
        if (notify is not null) _ = Task.Run(() => notify(session, generation, held));
    }
}
