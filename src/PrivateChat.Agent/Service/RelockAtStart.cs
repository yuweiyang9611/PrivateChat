using System.Runtime.InteropServices;
using PrivateChat.Agent.Platform;
using PrivateChat.Agent.Session;

namespace PrivateChat.Agent.Service;

/// <summary>
/// 把电脑锁回去（结束时、后台重试、服务起来时处理上次留下的记录都走这里），一次只做一件（<see cref="Gate"/>）：
/// - 动手之前再读一次那一份记录（Id 要对得上、还是"要锁回去"），再看一次控制台：还是那个会话、同一次登录、没锁；不是的话不用锁。
/// - 请那个会话里的界面进程 LockWorkStation（它说"好"只是发起了）；服务自己看到锁屏标志变成"锁着"才算锁上，最多等 5 秒；
///   没锁上再试两次；真服务再试一次断开那个会话（WTSDisconnectSession：屏幕回到登录界面，要输密码才回得来），服务看到断开了也算。
/// - 都不行：记录留着，后台每 30 秒再试（最多 10 分钟），之后下次服务起来再处理。
/// 服务起来时：同一次开机（含睡眠的时钟算的开机时刻）、同一个会话、同一次登录的记录才算数；Pending（远程在锁屏上操作过、服务没来得及看到解锁）
/// 和 Obligation 都按"要锁回去"算（宁可让人再解一次），LocalUse 直接删掉。界面进程连上以后（最多等 2 分钟）先看一眼：服务起来以后电脑前
/// 有人动过真键鼠（没有远程在注入的那段时间里 GetLastInputInfo 变新了也算）就不锁。
/// </summary>
internal static class RelockAtStart
{
    private const int HelperWaitMs = 120_000;
    private const int ConfirmMs = 5000;
    private const int RetryEveryMs = 30_000;
    private const int RetryForMs = 600_000;

    /// <summary>一次只做一件：结束时的、后台重试的、服务起来时的不同时去锁、去删。</summary>
    internal static readonly SemaphoreSlim Gate = new(1, 1);
    private static readonly Lock FileLock = new();
    /// <summary>服务起来以后有没有起过工作进程（起过的话 GetLastInputInfo 里可能有远程注入的）。</summary>
    internal static volatile bool WorkerStartedSinceServiceStart;
    private static readonly long ServiceStartedAt = SleepClock.Now;

    public static void Save(string dataDir, RelockMarker marker)
    {
        lock (FileLock) marker.Save(dataDir);
    }

    /// <summary>
    /// 锁回去并确认。返回 true = 服务看到锁上了（或断开了），记录可以删；false = 该锁但没锁上（记录留着）；null = 不用锁了（记录可以删）。
    /// </summary>
    public static async Task<bool?> RelockAsync(HelperBridgeUi bridge, IConsoleState console, RelockMarker marker, string dataDir)
    {
        await Gate.WaitAsync();
        try
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                if (!StillOwed(console, marker, dataDir)) return null;
                var started = await bridge.LockAsync(marker.WindowsSession);
                if (started) console.SimulateLock();
                if (await ConfirmedAsync(console, marker.WindowsSession, disconnected: false)) return true;
                AgentLog.Warn($"重新锁屏第 {attempt + 1} 次没看到锁上（界面进程{(started ? "说发起了" : "不在或者失败了")}）");
            }
            if (!StillOwed(console, marker, dataDir)) return null;
            if (!SessionLauncher.CurrentUserOnly && Native.WTSDisconnectSession(IntPtr.Zero, marker.WindowsSession, false))
            {
                if (await ConfirmedAsync(console, marker.WindowsSession, disconnected: true))
                {
                    AgentLog.Info($"界面进程锁不了屏：断开了会话 {marker.WindowsSession}（屏幕回到登录界面）");
                    return true;
                }
            }
            Save(dataDir, marker with { Attempts = marker.Attempts + 1 });
            return false;
        }
        finally { Gate.Release(); }
    }

    /// <summary>记录还在、还是这一份、还要锁；控制台还是那个会话、同一次登录、没锁。</summary>
    private static bool StillOwed(IConsoleState console, RelockMarker marker, string dataDir)
    {
        var saved = RelockMarker.Read(RelockMarker.PathFor(dataDir, marker.Id));
        if (saved is null || saved.Id != marker.Id || saved.State == RelockState.LocalUse) return false;
        var info = console.Info(marker.WindowsSession);
        return RelockRules.ShouldRelock(true, false, console.ActiveId() == marker.WindowsSession && info.LogonTime == marker.LogonTime,
            info.Lock == ConsoleSession.LockState.Unlocked);
    }

    private static async Task<bool> ConfirmedAsync(IConsoleState console, uint session, bool disconnected)
    {
        for (var waited = 0; waited <= ConfirmMs; waited += 100)
        {
            var info = console.Info(session);
            if (info.Lock == ConsoleSession.LockState.Locked || (disconnected && info.ConnectState != ConsoleOwnership.Active)) return true;
            await Task.Delay(100);
        }
        return false;
    }

    /// <summary>结束时没锁上：后台每 30 秒再试，最多 10 分钟；这中间电脑前的人回来用了（界面进程看到真键鼠）就不锁了。</summary>
    public static void RetryLater(HelperBridgeUi bridge, IConsoleState console, RelockMarker marker, string dataDir, Func<uint, Task<(bool Known, long? At)>> presence)
    {
        _ = Task.Run(async () =>
        {
            var until = SleepClock.Now + RetryForMs;
            while (SleepClock.Now < until)
            {
                await Task.Delay(RetryEveryMs);
                var (_, at) = await presence(marker.WindowsSession);
                if (at is { } t && marker.UnlockedAt is { } unlocked && t > unlocked)
                {
                    AgentLog.Info("重新锁屏还没成，电脑前的人回来用了电脑：不锁了");
                    RelockMarker.Delete(dataDir, marker.Id);
                    return;
                }
                var result = await RelockAsync(bridge, console, marker, dataDir);
                if (result != false)
                {
                    RelockMarker.Delete(dataDir, marker.Id);
                    AgentLog.Info(result == true ? "后来重新锁屏了（服务看到锁上了）" : "后来不用重新锁屏了（已经锁上或换了用户）");
                    if (result == true) SessionAudit.Write($"远程 {marker.RemoteSessionId}：后来重新锁屏了");
                    return;
                }
            }
            AgentLog.Warn("10 分钟里一直没能重新锁屏：记录留着，下次服务起来再处理");
        });
    }

    public static async Task RunAsync(HelperBridgeUi bridge, string dataDir, string? testDesktop, bool pattern, CancellationToken ct)
    {
        try
        {
            var console = ConsoleState.For(testDesktop, pattern);
            var presence = ConsoleState.Presence(bridge, testDesktop);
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
                if (!marker.StillApplies(SleepClock.BootMinute(DateTimeOffset.UtcNow, SleepClock.Now), session, info.LogonTime)
                    || console.ActiveId() != session || info.Lock != ConsoleSession.LockState.Unlocked)
                {
                    AgentLog.Info("上次远程留下的重新锁屏记录不算数了（重启过、换了用户或已经锁上），删掉");
                    RelockMarker.Delete(dataDir, marker.Id);
                    continue;
                }
                var waited = 0;
                while (bridge.AttachedSession != session && waited < HelperWaitMs)
                {
                    await Task.Delay(1000, ct);
                    waited += 1000;
                }
                // 服务起来以后电脑前的人动过：真键鼠（界面进程看到的），或者没起过工作进程时 GetLastInputInfo 变新了
                var (known, physical) = await presence(session);
                var idle = WorkerStartedSinceServiceStart ? null : await bridge.IdleMsAsync(session);
                var localUse = physical is { } p && p > ServiceStartedAt || idle is { } ms && SleepClock.Now - ms > ServiceStartedAt + 2000;
                RelockOutcome outcome;
                if (localUse) outcome = RelockOutcome.SkippedLocalUse;
                else
                {
                    var result = await RelockAsync(bridge, console, marker, dataDir);
                    outcome = result switch
                    {
                        true => RelockRules.Relocked(marker.State == RelockState.Obligation && marker.Certain, known),
                        false => RelockOutcome.Failed,
                        null => RelockOutcome.SkippedNotNeeded,
                    };
                    if (result == false)
                    {
                        RetryLater(bridge, console, marker, dataDir, presence);
                        continue;
                    }
                }
                RelockMarker.Delete(dataDir, marker.Id);
                AgentLog.Info($"上次远程在锁屏上操作过（远程 {marker.RemoteSessionId}），服务起来后处理：{outcome}");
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
