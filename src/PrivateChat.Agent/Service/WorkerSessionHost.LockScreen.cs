using System.Text.Json.Nodes;
using PrivateChat.Agent.Platform;
using PrivateChat.Agent.Session;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent.Service;

/// <summary>
/// 锁屏（服务这边，按用户定的规则：解锁前 10 秒内远程在锁屏上真的操作过、之后电脑前没人用，结束时才锁回去）。用的都是服务自己能确认的：
/// - 许可：工作进程在锁屏上操作之前要先拿许可（lockOperating）。服务按自己的上限、自己看到会话锁着、同一次登录才给，先落盘一份记录
///   （relock-{Id}.json，Pending，带版本号）再回答：许可编号和到期时刻（服务定的，SleepClock）。
/// - 送进去了：工作进程带着许可编号报（lockOperated）。按那个许可当时给没给算，之后调低上限也不抹掉它（只会让服务多锁）。
/// - 锁没锁：服务自己每 250 ms 看一次会话的锁屏标志，解锁的时刻就是看到的那一刻（和问界面进程分开，不会被拖慢）；过 1 秒再按规则判。
/// - 电脑前有没有人：每秒问一次那个会话里的界面进程（它自己的原始输入，绝对时刻）；有一阵看不到就记在这次的记录上（之后看得到了也不抹掉）。
/// - 收尾：要锁回去的照规则锁（RelockAtStart）；还没看到解锁、但 10 秒之内远程在锁屏上操作过的，交给后台接着看完那 10 秒；
///   记录只在有确定的事时才删（锁上了、断开了、换了一次登录、电脑前的人在解锁之后用了电脑、那 10 秒过了没看到解锁）。
/// - 给电脑前的人的话：第一次批锁屏的画面时就先记下一段（还不发），收尾时换成结果；"操作了"只在真送进去过时说。
/// </summary>
internal sealed partial class WorkerSessionHost
{
    /// <summary>一个许可管多久（够打一串密码；工作进程剩不到 1 秒就换新的）。</summary>
    private const int PermitMs = 3000;

    private readonly RelockTracker _ledger = new();
    private readonly Dictionary<long, (long IssuedAt, long ExpiresAt)> _permits = [];
    private long _permitSeq;
    private RelockMarker? _marker;
    private bool _presenceKnown = true;
    private bool _lockObservedLocked;
    private Guid? _disclosure;
    private Func<uint, Task<(bool Known, long? At)>>? _presence;
    private CancellationTokenSource? _watchStop;
    private Task _watch = Task.CompletedTask;
    private Task _presenceWatch = Task.CompletedTask;

    private string DataDir => SessionLauncher.CurrentUserOnly ? logDir : ServicePaths.DataDir;

    private DesktopAccess LockAccess() => DesktopPolicy.Decide(RemoteDesktopKind.LockScreen, Request.Mode, Request.Consent, _grant);

    /// <summary>拿着 _authority 调：改记录（版本号加一）。</summary>
    private RelockMarker Update(Func<RelockMarker, RelockMarker> change)
    {
        var current = _marker ?? NewMarker();
        return _marker = change(current) with { Version = current.Version + 1 };
    }

    /// <summary>工作进程问：现在要在锁屏上操作，给个许可吗？给的话先落盘再回答。</summary>
    private JsonObject OnLockOperating()
    {
        RelockMarker marker;
        long id, expires;
        lock (_authority)
        {
            if (_finished.Task.IsCompleted || _closing || _suspended || !LockAccess().Operate) return new JsonObject { ["ok"] = false };
            // 服务自己也要看到这一次登录锁着（锁定通知还没确认解锁、或者锁屏标志说锁着）
            var info = _console.Info(_session);
            if (!LogonMatches(info.LogonTime) || !(SessionLockNotice.IsHeld(_session) || info.Lock == ConsoleSession.LockState.Locked))
                return new JsonObject { ["ok"] = false };
            var now = SleepClock.Now;
            id = ++_permitSeq;
            expires = now + PermitMs;
            _permits[id] = (now, expires);
            _ledger.OnOperating(now);
            marker = Update(m => m with { LastOperatingAt = now });
        }
        try
        {
            RelockAtStart.Save(DataDir, marker);
            return new JsonObject { ["ok"] = true, ["permit"] = id, ["expiresAt"] = expires };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            lock (_authority) _permits.Remove(id);
            AgentLog.Warn($"远程 {Id}：记不下锁屏上的操作，这一下不让操作：{ex.Message}");
            return new JsonObject { ["ok"] = false };
        }
    }

    /// <summary>拿着 _authority 调。</summary>
    private RelockMarker NewMarker() => new(Id, _session, _launchLogon, SleepClock.BootMinute(DateTimeOffset.UtcNow, SleepClock.Now), RelockState.Pending,
        null, null, null, false, true, Id, AuditFields.Controller(Request.ControllerName), false);

    /// <summary>工作进程报：锁屏上的这一下送进去了。按它带的许可算（许可有效期内的、不晚于服务收到的时刻），之后调低了上限也照样算。</summary>
    private void OnLockOperated(JsonObject message)
    {
        var now = SleepClock.Now;
        var at = Math.Min(message["at"]?.GetValue<long>() ?? now, now);
        RelockMarker marker;
        lock (_authority)
        {
            if (message["permit"]?.GetValue<long>() is not { } id || !_permits.TryGetValue(id, out var permit) || at < permit.IssuedAt || at > permit.ExpiresAt + 1000)
                return;
            _ledger.OnOperated(at);
            marker = Update(m => m with { LastOperatedAt = Math.Max(m.LastOperatedAt ?? 0, at), Operated = true });
        }
        Persist(marker);
    }

    private void StartLockWatch(IConsoleState console, Func<uint, Task<(bool, long?)>> presence)
    {
        _presence = presence;
        _watchStop = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        _watch = Task.Run(() => WatchLockAsync(console, _watchStop.Token));
        _presenceWatch = Task.Run(() => WatchPresenceAsync(_watchStop.Token));
    }

    /// <summary>每 250 ms 看一次锁屏标志（只做这一件，不等别的）。</summary>
    private async Task WatchLockAsync(IConsoleState console, CancellationToken ct)
    {
        long? evaluateAt = null;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                evaluateAt = SampleLock(console, evaluateAt);
                _audit.Tick();
                await Task.Delay(250, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { AgentLog.Error($"远程 {Id}：看锁屏状态时出错", ex); }
    }

    /// <summary>每秒问一次电脑前有没有人（能操作锁屏的远程才问）。</summary>
    private async Task WatchPresenceAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                bool ask;
                lock (_authority) ask = LockAccess().Operate || _ledger.Obligation is not null;
                if (ask) await CheckPresenceAsync();
                await Task.Delay(1000, ct);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { AgentLog.Error($"远程 {Id}：问电脑前有没有人时出错", ex); }
    }

    /// <summary>看一次锁屏标志（时刻是看的这一刻）；到时间了判那一次解锁。返回下一次要判的时刻（没有是 null）。</summary>
    private long? SampleLock(IConsoleState console, long? evaluateAt)
    {
        var info = console.Info(_session);
        var now = SleepClock.Now;
        bool? locked = info.Lock switch { ConsoleSession.LockState.Locked => true, ConsoleSession.LockState.Unlocked => false, _ => null };
        RelockMarker? save = null;
        string? note = null;
        lock (_authority)
        {
            // 换了一次登录看到的锁屏标志不算这次远程的
            if (!LogonMatches(info.LogonTime)) locked = null;
            if (_ledger.OnLockFlag(locked, now)) evaluateAt = now + RelockTracker.GraceMs;
            if (LockAccess().See && locked is { } l && l != _lockObservedLocked)
            {
                _lockObservedLocked = l;
                _audit.LockObserved(l);
            }
            if (evaluateAt is { } at && now >= at)
            {
                evaluateAt = null;
                if (_ledger.Evaluate(_workerAlive) && _ledger.Obligation is { } unlock)
                {
                    save = Update(m => m with
                    {
                        State = RelockState.Obligation, UnlockedAt = unlock.At, LastOperationAt = unlock.LastOperationAt, Certain = unlock.Certain,
                        PresenceKnown = m.PresenceKnown && _presenceKnown,
                    });
                    note = $"远程 {Id}：远程替人解了锁（解锁前 {(unlock.At - unlock.LastOperationAt) / 1000.0:0.#} 秒远程还在锁屏上操作" +
                        $"{(unlock.Certain ? "" : "，工作进程没报送进去了")}），结束时电脑前没人用就重新锁上";
                }
                else if (_ledger.Obligation is null && _marker is { State: RelockState.Obligation })
                {
                    save = Update(m => m with { State = RelockState.Pending, UnlockedAt = null });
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

    /// <summary>问界面进程（开发模式按文件）电脑前的人最近一次动真键鼠是什么时候；在远程解锁之后就不锁回去了。看不到的那一阵记在记录上。</summary>
    private async Task CheckPresenceAsync()
    {
        if (_presence is null) return;
        var (known, at) = await _presence(_session);
        RelockMarker? save = null;
        lock (_authority)
        {
            if (!known && _presenceKnown)
            {
                _presenceKnown = false;
                if (_marker is not null) save = Update(m => m with { PresenceKnown = false });
            }
            if (at is { } t && _ledger.OnLocalUse(t) && _marker is not null)
                save = Update(m => m with { State = RelockState.LocalUse, PresenceKnown = m.PresenceKnown && _presenceKnown });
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

    /// <summary>拿着 _authority 调：第一次批锁屏的画面——先给电脑前的人记一段话（还不发；服务崩了下次起来照样告诉他）。</summary>
    private void DiscloseLockScreen()
    {
        if (_disclosure is not null) return;
        _disclosure = ui.NoteDisclosure($"刚才你锁屏的时候，{AuditFields.Controller(Request.ControllerName)} 远程看了这台电脑。", _session, _launchLogon);
    }

    /// <summary>
    /// 这次远程收尾（工作进程已经不再注入了）：最后看一次锁屏标志、判完还没判的解锁、再问一次电脑前有没有人，按规则锁回去或者交给后台接着看，
    /// 给电脑前的人留话。返回 (远程替人解了锁, 服务看到已经锁回去了)，给工作进程最后的遥测。
    /// </summary>
    private async Task<(bool UnlockedByRemote, bool Relocked)> FinishLockScreenAsync()
    {
        try
        {
            if (_watchStop is { } stop) await stop.CancelAsync();
            try { await Task.WhenAll(_watch, _presenceWatch); }
            catch (Exception) { }
            if (_presence is not { } presence) return (false, false);
            SampleLock(_console, null);
            lock (_authority)
                if (_ledger.PendingUnlock is not null) _ledger.Evaluate(_workerAlive);
            // 远程已经停了：现在再问一次电脑前有没有人（停之前那一下回来的也算）
            await CheckPresenceAsync();
            RelockMarker? marker;
            RemoteUnlock? obligation;
            bool localUse, presenceKnown, workerLost;
            int lockSeconds;
            lock (_authority)
            {
                marker = _marker;
                obligation = _ledger.Obligation;
                localUse = _ledger.LocalUseAfterUnlock;
                presenceKnown = _presenceKnown && (marker?.PresenceKnown ?? true);
                workerLost = !_workerAlive;
                lockSeconds = _disclosure is null ? 0 : Math.Max(1, (int)(_ledger.LockedMs(SleepClock.Now) / 1000));
                if (_lockObservedLocked) _audit.LockObserved(false);
            }
            var outcome = RelockOutcome.NotNeeded;
            if (obligation is not null && marker is not null)
            {
                if (localUse) outcome = RelockOutcome.SkippedLocalUse;
                else
                {
                    var relock = await RelockAtStart.RelockAsync(ui, _console, marker, DataDir, presence);
                    outcome = relock switch
                    {
                        RelockResult.Locked => RelockRules.Relocked(obligation.Certain, presenceKnown),
                        RelockResult.Uncertain => RelockOutcome.Failed,
                        _ => RelockMarker.Read(RelockMarker.PathFor(DataDir, marker.Id))?.State == RelockState.LocalUse
                            ? RelockOutcome.SkippedLocalUse : RelockOutcome.SkippedNotNeeded,
                    };
                }
                SessionAudit.Write(outcome switch
                {
                    RelockOutcome.Relocked or RelockOutcome.RelockedUnsure or RelockOutcome.RelockedNoPresence => $"远程 {Id} 结束：已重新锁屏（服务看到锁上了）",
                    RelockOutcome.SkippedLocalUse => $"远程 {Id} 结束：电脑前的人回来用了电脑，没有重新锁屏",
                    RelockOutcome.Failed => $"远程 {Id} 结束：还没能重新锁屏，接着试",
                    _ => $"远程 {Id} 结束：电脑已经锁上或换了用户，不用重新锁屏",
                });
                if (outcome == RelockOutcome.Failed) RelockAtStart.RetryLater(ui, _console, marker, DataDir, presence);
                else RelockAtStart.Delete(DataDir, marker);
            }
            else if (marker is not null)
            {
                // 还没看到解锁：远程在锁屏上操作过、离现在不到 10 秒的，交给后台接着看完那 10 秒（Enter 已经送进去、Windows 还没解开的那一下）
                if (marker.LastActivityAt(workerLost) is { } last && SleepClock.Now - last <= RelockTracker.WindowMs)
                    RelockAtStart.WatchPending(ui, _console, marker, DataDir, workerLost, presence);
                else RelockAtStart.Delete(DataDir, marker);
            }
            if (_disclosure is { } disclosure || obligation is not null)
            {
                if (RelockRules.Notice(AuditFields.Controller(Request.ControllerName), _ledger.Operated, Math.Max(lockSeconds, 1), outcome) is { } text)
                    ui.ShowRemoteNotice(text, _session, _launchLogon, _disclosure);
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
