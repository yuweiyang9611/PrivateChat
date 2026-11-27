using System.Runtime.InteropServices;
using PrivateChat.Agent.Platform;
using PrivateChat.Agent.Session;

namespace PrivateChat.Agent.Service;

/// <summary>重新锁屏那一次的结果。</summary>
internal enum RelockResult
{
    /// <summary>服务看到那一次登录锁上了（或者断开了）。</summary>
    Locked,
    /// <summary>不用锁了，有确定的理由：已经锁上、换了一次登录、电脑前的人在解锁之后用了电脑、记录没了。</summary>
    NotNeeded,
    /// <summary>说不准（问不到锁屏标志、登录时间，界面进程不在、锁了没看到锁上）：记录留着，过一会儿再试。</summary>
    Uncertain,
}

/// <summary>
/// 把电脑锁回去（结束时、后台重试、还没定下来的记录、服务起来时处理上次留下的都走这里），一次只做一件（<see cref="Gate"/>）。
/// - 每次动手之前（每一次锁、断开会话之前都是）：再读一次那一份记录（Id 对得上、还要锁）、再看一次控制台（同一个会话、同一次登录、没锁），
///   再问一次电脑前的人在解锁之后有没有用过（界面进程的真键鼠，绝对时刻）。哪一样说不准就不动手，记录留着。
/// - 请界面进程 LockWorkStation（它说"好"只是发起了）；服务自己看到那一次登录锁上了才算，最多等 5 秒；没锁上再试两次；
///   真服务再试一次断开那个会话（WTSDisconnectSession），要服务看到同一次登录确实断开了（连接状态问得到、而且不是 Active）才算。
/// - 删记录只凭确定的事：锁上了、断开了、换了一次登录、电脑前的人在解锁之后用了电脑。说不准的一律留着，后台每 30 秒再试，服务停了下次起来再处理。
/// - Pending（远程在锁屏上操作过、还没看到解锁）：只在那次操作之后 10 秒内看到解锁才变成要锁回去；过了 10 秒还锁着、或者看不准，就删掉：
///   之后电脑前的人自己解的锁不会被锁回去。
/// 写记录一个一个来，带版本号（旧的盖不掉新的）。
/// </summary>
internal static class RelockAtStart
{
    private const int HelperWaitMs = 120_000;
    private const int ConfirmMs = 5000;
    private const int RetryEveryMs = 30_000;

    internal static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly Lock FileLock = new();
    /// <summary>服务起来以后有没有起过工作进程（起过的话 GetLastInputInfo 里可能有远程注入的）。</summary>
    internal static volatile bool WorkerStartedSinceServiceStart;
    private static readonly long ServiceStartedAt = SleepClock.Now;

    /// <summary>写记录：一个一个来，磁盘上有更新的版本就不写。返回写了没有。</summary>
    public static bool Save(string dataDir, RelockMarker marker)
    {
        lock (FileLock) return marker.SaveIfNewer(dataDir);
    }

    /// <summary>删记录（调的一方已经有确定的结果；同一份记录同一时刻只有一个地方在写：远程跑着时是它自己，收尾以后是这里的后台）。</summary>
    public static void Delete(string dataDir, RelockMarker marker)
    {
        lock (FileLock) RelockMarker.Delete(dataDir, marker.Id);
    }

    /// <summary>锁回去之前看一眼：还要锁吗（null = 要；不要的话是不要的理由）。</summary>
    private static async Task<RelockResult?> CheckAsync(IConsoleState console, RelockMarker marker, string dataDir, Func<uint, Task<(bool Known, long? At)>> presence)
    {
        var saved = RelockMarker.Read(RelockMarker.PathFor(dataDir, marker.Id));
        if (saved is null || saved.Id != marker.Id || saved.State == RelockState.LocalUse) return RelockResult.NotNeeded;
        var info = console.Info(marker.WindowsSession);
        if (marker.LogonTime is null || info.LogonTime is null) return RelockResult.Uncertain;
        if (info.LogonTime != marker.LogonTime) return RelockResult.NotNeeded;
        if (info.Lock == ConsoleSession.LockState.Locked) return RelockResult.NotNeeded;
        if (info.Lock != ConsoleSession.LockState.Unlocked) return RelockResult.Uncertain;
        if (console.ActiveId() != marker.WindowsSession)
            return info.ConnectState >= 0 && info.ConnectState != ConsoleOwnership.Active ? RelockResult.NotNeeded : RelockResult.Uncertain;
        var (_, at) = await presence(marker.WindowsSession);
        if (at is { } physical && marker.UnlockedAt is { } unlocked && physical > unlocked)
        {
            Save(dataDir, saved with { State = RelockState.LocalUse, Version = saved.Version + 1 });
            return RelockResult.NotNeeded;
        }
        return null;
    }

    /// <summary>锁回去并确认（见类说明）。</summary>
    public static async Task<RelockResult> RelockAsync(HelperBridgeUi bridge, IConsoleState console, RelockMarker marker, string dataDir,
        Func<uint, Task<(bool Known, long? At)>> presence)
    {
        await Gate.WaitAsync();
        try
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                if (await CheckAsync(console, marker, dataDir, presence) is { } skip) return skip;
                var started = await bridge.LockAsync(marker.WindowsSession);
                if (started) console.SimulateLock();
                if (await ConfirmedAsync(console, marker, disconnected: false)) return RelockResult.Locked;
                AgentLog.Warn($"重新锁屏第 {attempt + 1} 次没看到锁上（界面进程{(started ? "说发起了" : "不在或者失败了")}）");
            }
            if (await CheckAsync(console, marker, dataDir, presence) is { } skipped) return skipped;
            if (!SessionLauncher.CurrentUserOnly && Native.WTSDisconnectSession(IntPtr.Zero, marker.WindowsSession, false)
                && await ConfirmedAsync(console, marker, disconnected: true))
            {
                AgentLog.Info($"界面进程锁不了屏：断开了会话 {marker.WindowsSession}（屏幕回到登录界面）");
                return RelockResult.Locked;
            }
            var current = RelockMarker.Read(RelockMarker.PathFor(dataDir, marker.Id)) ?? marker;
            Save(dataDir, current with { Attempts = current.Attempts + 1, Version = current.Version + 1 });
            return RelockResult.Uncertain;
        }
        finally { Gate.Release(); }
    }

    /// <summary>服务自己看到那一次登录锁上了（或者确实断开了：连接状态问得到、不是 Active）。</summary>
    private static async Task<bool> ConfirmedAsync(IConsoleState console, RelockMarker marker, bool disconnected)
    {
        for (var waited = 0; waited <= ConfirmMs; waited += 100)
        {
            var info = console.Info(marker.WindowsSession);
            var sameLogon = info.LogonTime is { } logon && logon == marker.LogonTime;
            if (sameLogon && info.Lock == ConsoleSession.LockState.Locked) return true;
            if (disconnected && sameLogon && info.ConnectState >= 0 && info.ConnectState != ConsoleOwnership.Active) return true;
            await Task.Delay(100);
        }
        return false;
    }

    /// <summary>还没锁上：后台每 30 秒再试，直到锁上、确定不用锁（服务停了下次起来再处理）。</summary>
    public static void RetryLater(HelperBridgeUi bridge, IConsoleState console, RelockMarker marker, string dataDir, Func<uint, Task<(bool Known, long? At)>> presence)
    {
        _ = Task.Run(async () =>
        {
            while (true)
            {
                await Task.Delay(RetryEveryMs);
                var current = RelockMarker.Read(RelockMarker.PathFor(dataDir, marker.Id));
                if (current is null) return;
                var result = await RelockAsync(bridge, console, current, dataDir, presence);
                if (result == RelockResult.Uncertain) continue;
                Delete(dataDir, current);
                AgentLog.Info(result == RelockResult.Locked ? "后来重新锁屏了（服务看到锁上了）" : "后来不用重新锁屏了（已经锁上、换了登录、或者电脑前的人用了电脑）");
                if (result == RelockResult.Locked) SessionAudit.Write($"远程 {current.RemoteSessionId}：后来重新锁屏了");
                return;
            }
        });
    }

    /// <summary>
    /// 还没定下来的 Pending（远程在锁屏上操作过，结束时还没看到解锁）：接着看锁屏标志，到那次操作之后 10 秒为止。这中间看到同一次登录解了锁：
    /// 变成要锁回去，照常锁；到点还没看到解锁（还锁着、看不准）：删掉（之后电脑前的人自己解的锁不算）。
    /// </summary>
    public static void WatchPending(HelperBridgeUi bridge, IConsoleState console, RelockMarker marker, string dataDir, bool workerLost,
        Func<uint, Task<(bool Known, long? At)>> presence)
    {
        _ = Task.Run(async () =>
        {
            if (marker.LastActivityAt(workerLost) is not { } last)
            {
                Delete(dataDir, marker);
                return;
            }
            while (SleepClock.Now - last <= RelockTracker.WindowMs)
            {
                var info = console.Info(marker.WindowsSession);
                if (info.LogonTime is { } logon && logon == marker.LogonTime && info.Lock == ConsoleSession.LockState.Unlocked)
                {
                    var owed = marker with
                    {
                        State = RelockState.Obligation, UnlockedAt = SleepClock.Now, LastOperationAt = last, Certain = !workerLost && marker.LastOperatedAt is not null,
                        Version = marker.Version + 1,
                    };
                    Save(dataDir, owed);
                    AgentLog.Info($"远程 {marker.RemoteSessionId} 结束以后看到解锁（远程在锁屏上操作过）：重新锁屏");
                    SessionAudit.Write($"{marker.Controller} 远程替电脑前的人解了锁（远程 {marker.RemoteSessionId}，远程结束以后才解开）");
                    var result = await RelockAsync(bridge, console, owed, dataDir, presence);
                    if (result == RelockResult.Uncertain) RetryLater(bridge, console, owed, dataDir, presence);
                    else Delete(dataDir, owed);
                    return;
                }
                await Task.Delay(250);
            }
            Delete(dataDir, marker);
        });
    }

    public static async Task RunAsync(HelperBridgeUi bridge, string dataDir, string? testDesktop, bool pattern, CancellationToken ct)
    {
        try
        {
            var console = ConsoleState.For(testDesktop, pattern);
            var presence = ConsoleState.Presence(bridge, testDesktop);
            bridge.ReadyLeftoverNotices();
            foreach (var path in RelockMarker.All(dataDir))
            {
                var marker = RelockMarker.Read(path);
                if (marker is null || marker.State == RelockState.LocalUse)
                {
                    TryDelete(path);
                    continue;
                }
                var session = marker.WindowsSession;
                var info = console.Info(session);
                if (!marker.StillApplies(SleepClock.BootMinute(DateTimeOffset.UtcNow, SleepClock.Now), session, info.LogonTime))
                {
                    // 重启过、换了一次登录：确定不用了。问不到登录时间：留着，下次再看
                    if (info.LogonTime is not null || !marker.StillApplies(marker.BootMinute, session, marker.LogonTime)) RelockMarker.Delete(dataDir, marker.Id);
                    continue;
                }
                if (marker.State == RelockState.Pending)
                {
                    // 服务停着的时候没人看着：那次操作之后 10 秒还没过才接着看；过了就不知道是谁解的锁，不锁（电脑前的人自己解的不能被锁回去）
                    if (marker.LastActivityAt(workerLost: true) is { } last && SleepClock.Now - last <= RelockTracker.WindowMs)
                        WatchPending(bridge, console, marker, dataDir, workerLost: true, presence);
                    else
                    {
                        AgentLog.Info($"上次远程在锁屏上操作过（远程 {marker.RemoteSessionId}），之后有没有解锁、是谁解的看不准：不重新锁屏");
                        Delete(dataDir, marker);
                    }
                    continue;
                }
                var waited = 0;
                while (bridge.AttachedSession != session && waited < HelperWaitMs)
                {
                    await Task.Delay(1000, ct);
                    waited += 1000;
                }
                // 解锁以后电脑前的人动过：真键鼠（界面进程看到的绝对时刻，和记录里的解锁时刻同一个钟），或者没起过工作进程时 GetLastInputInfo 变新了
                var (known, physical) = await presence(session);
                var idle = WorkerStartedSinceServiceStart ? null : await bridge.IdleMsAsync(session);
                var localUse = physical is { } p && p > (marker.UnlockedAt ?? ServiceStartedAt) || idle is { } ms && SleepClock.Now - ms > ServiceStartedAt + 2000;
                RelockOutcome outcome;
                if (localUse) outcome = RelockOutcome.SkippedLocalUse;
                else
                {
                    var result = await RelockAsync(bridge, console, marker, dataDir, presence);
                    if (result == RelockResult.Uncertain)
                    {
                        RetryLater(bridge, console, marker, dataDir, presence);
                        continue;
                    }
                    outcome = result == RelockResult.Locked ? RelockRules.Relocked(marker.Certain, known && marker.PresenceKnown) : RelockOutcome.SkippedNotNeeded;
                }
                Delete(dataDir, marker);
                AgentLog.Info($"上次远程替人解了锁（远程 {marker.RemoteSessionId}），服务起来后处理：{outcome}");
                SessionAudit.Write(outcome switch
                {
                    RelockOutcome.Relocked or RelockOutcome.RelockedUnsure or RelockOutcome.RelockedNoPresence => $"远程 {marker.RemoteSessionId}：服务重启后重新锁屏了",
                    RelockOutcome.SkippedLocalUse => $"远程 {marker.RemoteSessionId}：服务重启后看到电脑前的人用过电脑，没有重新锁屏",
                    _ => $"远程 {marker.RemoteSessionId}：服务重启后不用重新锁屏了",
                });
                if (outcome != RelockOutcome.SkippedNotNeeded && RelockRules.Notice(marker.Controller, marker.Operated, -1, outcome) is { } text)
                    bridge.ShowRemoteNotice(text, session, info.LogonTime);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            AgentLog.Error("处理上次远程留下的重新锁屏记录时出错", ex);
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static class Native
    {
        [DllImport("wtsapi32.dll", SetLastError = true)] public static extern bool WTSDisconnectSession(IntPtr server, uint session, bool wait);
    }
}
