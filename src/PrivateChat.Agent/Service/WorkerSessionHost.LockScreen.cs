using System.Text.Json.Nodes;
using PrivateChat.Agent.Platform;
using PrivateChat.Agent.Session;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent.Service;

/// <summary>
/// 锁屏（服务这边，按用户定的规则：解锁前 10 秒内远程在锁屏上成功操作过、之后电脑前没人用，结束时才锁回去）。
/// 用的都是服务自己能确认的：
/// - 工作进程在锁屏上操作之前要先问服务（lockOperating）：服务按自己的上限放行，先落盘一份记录（relock-{Id}.json，Pending）再回答，
///   工作进程拿不到"可以"就不操作。送进去了以后它再报一声（lockOperated）。这两样只会让服务更小心（多一个锁回去的理由）。
/// - 锁没锁：服务自己每 250 ms 看一次会话的锁屏标志（WTS），看到解锁、过 1 秒（等"送进去了"那一声）再按规则判（<see cref="RelockTracker"/>）。
/// - 电脑前有没有人用：问那个会话里的界面进程（登录用户的身份，它自己的原始输入，不算注入的）；看不到就按"不知道"算，宁可锁回去，留话里说清楚。
/// - 锁回去：请界面进程 LockWorkStation，服务自己看到锁屏标志变成"锁着"才算锁上；没锁上再试两次，真服务再试一次断开这个会话
///   （WTSDisconnectSession，屏幕回到登录界面）；还不行就把记录留着，后台每 30 秒再试（RelockAtStart）。
/// 工作进程说的"锁屏上待了多久"不用，服务按自己看到的锁着的时间算。
/// </summary>
internal sealed partial class WorkerSessionHost
{
    private readonly RelockTracker _ledger = new();
    private RelockMarker? _marker;
    private bool _presenceKnown = true;
    private bool _lockObservedLocked;
    private Func<uint, Task<(bool Known, long? At)>>? _presence;
    private CancellationTokenSource? _watchStop;
    private Task _watch = Task.CompletedTask;

    private string DataDir => SessionLauncher.CurrentUserOnly ? logDir : ServicePaths.DataDir;

    private DesktopAccess LockAccess() => DesktopPolicy.Decide(RemoteDesktopKind.LockScreen, Request.Mode, Request.Consent, _grant);

    /// <summary>工作进程问：现在要在锁屏上操作，可以吗？可以的话先落盘再回答。</summary>
    private JsonObject OnLockOperating()
    {
        RelockMarker marker;
        lock (_authority)
        {
            if (_finished.Task.IsCompleted || _closing || _suspended || !LockAccess().Operate) return new JsonObject { ["ok"] = false };
            var now = SleepClock.Now;
            _ledger.OnOperating(now);
            marker = _marker = (_marker ?? NewMarker()) with { LastOperatingAt = now, Operated = true };
        }
        try
        {
            RelockAtStart.Save(DataDir, marker);
            return new JsonObject { ["ok"] = true };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AgentLog.Warn($"远程 {Id}：记不下锁屏上的操作，这一下不让操作：{ex.Message}");
            return new JsonObject { ["ok"] = false };
        }
    }

    /// <summary>拿着 _authority 调。</summary>
    private RelockMarker NewMarker() => new(Id, _session, _launchLogon, SleepClock.BootMinute(DateTimeOffset.UtcNow, SleepClock.Now), RelockState.Pending,
        null, null, null, false, true, Id, AuditFields.Controller(Request.ControllerName), false);

    /// <summary>工作进程报：锁屏上的这一下送进去了（at：它那边的时刻，不晚于服务收到的时刻）。</summary>
    private void OnLockOperated(JsonObject message)
    {
        var now = SleepClock.Now;
        var at = Math.Min(message["at"]?.GetValue<long>() ?? now, now);
        lock (_authority)
            if (LockAccess().Operate) _ledger.OnOperated(at);
    }

    private void StartLockWatch(IConsoleState console, Func<uint, Task<(bool, long?)>> presence)
    {
        _presence = presence;
        _watchStop = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        _watch = Task.Run(() => WatchLockAsync(console, _watchStop.Token));
    }

    private async Task WatchLockAsync(IConsoleState console, CancellationToken ct)
    {
        long? evaluateAt = null;
        var lastPresence = 0L;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                evaluateAt = SampleLock(console, evaluateAt);
                var now = SleepClock.Now;
                bool watchPresence;
                lock (_authority) watchPresence = LockAccess().Operate;
                if (watchPresence && now - lastPresence >= 1000)
                {
                    lastPresence = now;
                    await CheckPresenceAsync();
                }
                _audit.Tick();
                await Task.Delay(250, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { AgentLog.Error($"远程 {Id}：看锁屏状态时出错", ex); }
    }

    /// <summary>看一次锁屏标志；到时间了判那一次解锁。返回下一次要判的时刻（没有是 null）。</summary>
    private long? SampleLock(IConsoleState console, long? evaluateAt)
    {
        var lockState = console.Info(_session).Lock;
        bool? locked = lockState switch { ConsoleSession.LockState.Locked => true, ConsoleSession.LockState.Unlocked => false, _ => null };
        var now = SleepClock.Now;
        RelockMarker? save = null;
        string? note = null;
        lock (_authority)
        {
            if (_ledger.OnLockFlag(locked, now)) evaluateAt = now + RelockTracker.GraceMs;
            if (LockAccess().See && locked is { } l && l != _lockObservedLocked)
            {
                _lockObservedLocked = l;
                _audit.LockObserved(l);
            }
            if (evaluateAt is { } at && now >= at)
            {
                evaluateAt = null;
                if (_ledger.Evaluate(_workerAlive) && _ledger.Obligation is { } unlock && _marker is { } marker)
                {
                    save = _marker = marker with
                    {
                        State = RelockState.Obligation, UnlockedAt = unlock.At, LastOperationAt = unlock.LastOperationAt, Certain = unlock.Certain,
                    };
                    note = $"远程 {Id}：远程替人解了锁（解锁前 {(unlock.At - unlock.LastOperationAt) / 1000.0:0.#} 秒远程还在锁屏上操作" +
                        $"{(unlock.Certain ? "" : "，工作进程没报送进去了")}），结束时电脑前没人用就重新锁上";
                }
                else if (_ledger.Obligation is null && _marker is { State: RelockState.Obligation } stale)
                {
                    save = _marker = stale with { State = RelockState.Pending };
                    note = $"远程 {Id}：后来是电脑前的人自己解的锁，之前那次远程解锁不算了";
                }
            }
        }
        if (save is not null) Persist(save);
        if (note is not null)
        {
            AgentLog.Info(note);
            if (save is { State: RelockState.Obligation } m) SessionAudit.Write($"{m.Controller} 远程替电脑前的人解了锁（远程 {Id}）");
        }
        return evaluateAt;
    }

    /// <summary>问界面进程（开发模式按文件）电脑前的人最近一次动真键鼠是什么时候；在远程解锁之后就不锁回去了。</summary>
    private async Task CheckPresenceAsync()
    {
        if (_presence is null) return;
        var (known, at) = await _presence(_session);
        RelockMarker? save = null;
        lock (_authority)
        {
            _presenceKnown = known;
            if (_marker is { } marker && marker.PresenceKnown != known) save = _marker = marker with { PresenceKnown = known };
            if (at is { } t && _ledger.OnLocalUse(t) && _marker is { } m)
                save = _marker = m with { State = RelockState.LocalUse, PresenceKnown = known };
        }
        if (save is null) return;
        Persist(save);
        if (save.State == RelockState.LocalUse) AgentLog.Info($"远程 {Id}：远程解锁之后电脑前的人用了键鼠，结束时不重新锁屏");
    }

    private void Persist(RelockMarker marker)
    {
        try { RelockAtStart.Save(DataDir, marker); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { AgentLog.Warn($"记不下重新锁屏的记录：{ex.Message}"); }
    }

    /// <summary>
    /// 这次远程收尾（工作进程已经不再注入了）：最后看一次锁屏标志、判完还没判的解锁、再问一次电脑前有没有人，按规则锁回去，给电脑前的人留话。
    /// 返回 (远程替人解了锁, 服务看到已经锁回去了)，给工作进程最后的遥测。
    /// </summary>
    private async Task<(bool UnlockedByRemote, bool Relocked)> FinishLockScreenAsync()
    {
        try
        {
            if (_watchStop is { } stop) await stop.CancelAsync();
            try { await _watch; }
            catch (Exception) { }
            if (_presence is null) return (false, false);
            SampleLock(_console, null);
            lock (_authority)
                if (_ledger.PendingUnlock is not null) _ledger.Evaluate(_workerAlive);
            // 远程已经停了：现在再问一次电脑前有没有人（停之前那一下回来的也算）
            await CheckPresenceAsync();
            RelockMarker? marker;
            RemoteUnlock? obligation;
            bool localUse, presenceKnown, seen;
            int lockSeconds;
            lock (_authority)
            {
                marker = _marker;
                obligation = _ledger.Obligation;
                localUse = _ledger.LocalUseAfterUnlock;
                presenceKnown = _presenceKnown;
                seen = LockAccess().See;
                lockSeconds = seen ? (int)(_ledger.LockedMs(SleepClock.Now) / 1000) : 0;
                if (seen && _lockObservedLocked) _audit.LockObserved(false);
            }
            var outcome = RelockOutcome.NotNeeded;
            if (obligation is not null && marker is not null)
            {
                if (localUse) outcome = RelockOutcome.SkippedLocalUse;
                else
                {
                    var relock = await RelockAtStart.RelockAsync(ui, _console, marker, DataDir);
                    outcome = relock switch
                    {
                        true => RelockRules.Relocked(obligation.Certain, presenceKnown),
                        false => RelockOutcome.Failed,
                        null => RelockOutcome.SkippedNotNeeded,
                    };
                }
                SessionAudit.Write(outcome switch
                {
                    RelockOutcome.Relocked or RelockOutcome.RelockedUnsure or RelockOutcome.RelockedNoPresence => $"远程 {Id} 结束：已重新锁屏（服务看到锁上了）",
                    RelockOutcome.SkippedLocalUse => $"远程 {Id} 结束：电脑前的人回来用了电脑，没有重新锁屏",
                    RelockOutcome.Failed => $"远程 {Id} 结束：还没能重新锁屏，接着试",
                    _ => $"远程 {Id} 结束：电脑已经锁上或换了用户，不用重新锁屏",
                });
            }
            if (outcome == RelockOutcome.Failed) RelockAtStart.RetryLater(ui, _console, marker!, DataDir, _presence);
            else if (marker is not null) RelockMarker.Delete(DataDir, marker.Id);
            var operated = _ledger.Operated;
            if ((seen && lockSeconds > 0) || obligation is not null)
            {
                if (RelockRules.Notice(AuditFields.Controller(Request.ControllerName), operated, Math.Max(lockSeconds, 1), outcome) is { } text)
                    ui.ShowRemoteNotice(text, _session, _launchLogon);
            }
            return (obligation is not null, outcome is RelockOutcome.Relocked or RelockOutcome.RelockedUnsure or RelockOutcome.RelockedNoPresence);
        }
        catch (Exception ex)
        {
            AgentLog.Error($"远程 {Id}：结束时处理锁屏出错（记录留着，下次服务起来再处理）", ex);
            return (false, false);
        }
    }
}
