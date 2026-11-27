using System.Text.Json.Nodes;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent.Session;

/// <summary>
/// 服务模式：锁屏（docs/DESIGN.md"远程协助：UAC、锁屏"）。PIN、免同意名单的远程在级别够时能看、能操作锁屏（幕布和密码框）：
/// - 电脑前的人动了真的键鼠（<see cref="IPresenceSource"/>）：安全界面、锁屏上远程的操作停 5 秒（DesktopGate.LocalUserMs，还能看）；
/// - 远程替人解了锁（<see cref="RelockTracker"/>）：告诉服务（它记下来，结束时决定要不要锁回去）；之后电脑前的人第一次动键鼠也告诉它；
/// - 结束时 stop 的回答里带上汇总（<see cref="LockScreenReport"/>）。
/// 普通模式没有这些。
/// </summary>
public sealed partial class SessionRunner
{
    private IPresenceSource? _presence;
    /// <summary>拿着 _desktop 锁用。</summary>
    private RelockTracker _relock = new(false, false);
    private long? _physicalSeen;

    /// <summary>最后报给服务的是第几次桌面状态（剪贴板、Ctrl+Alt+Del 的请求带上，服务对不上就不做）。</summary>
    internal int DesktopSequence => Volatile.Read(ref _auditSequence) - 1;

    /// <summary>desktop-watch 起来之前调：建看键鼠的那个（它自己一个线程）、解锁的账本。</summary>
    private void StartLockScreen(ServiceSession service)
    {
        IPresenceSource presence;
        try { presence = service.Presence?.Invoke() ?? new NoPresence(); }
        catch (Exception ex)
        {
            AgentLog.Warn($"看不到电脑前的人有没有动键鼠：{ex.Message}");
            presence = new NoPresence();
        }
        _presence = presence;
        lock (_desktop) _relock = new RelockTracker(presence.Available, presence.CoversLogonUi);
    }

    /// <summary>desktop-watch 每次把看到的交给 gate 之前（拿着 _desktop 锁）：电脑前的人动没动键鼠、锁屏标志。</summary>
    private void ObserveLockScreen(DesktopSnapshot snapshot, long now)
    {
        var gate = _gate!;
        if (_presence?.LastPhysicalAt is { } physical && physical != _physicalSeen)
        {
            _physicalSeen = physical;
            gate.NotePhysical(physical);
            if (_relock.OnPhysical(physical))
            {
                AgentLog.Info("远程解锁之后电脑前的人用了键鼠：结束时不重新锁屏");
                _service?.NotifyService?.Invoke("physicalInput", new JsonObject { ["at"] = physical });
            }
        }
        switch (_relock.OnLockFlag(snapshot.Locked, now))
        {
            case UnlockEvent.Remote when _relock.UnlockedByRemote is { } unlock:
                AgentLog.Info($"远程替人解了锁（解锁前 {(unlock.At - unlock.LastInjectedAt) / 1000.0:0.#} 秒远程还在锁屏上打字；{(unlock.Certain ? "" : "看不到锁屏密码框上有没有人动键鼠，")}结束时没人用就重新锁上）");
                _service?.NotifyService?.Invoke("unlockedByRemote", new JsonObject
                {
                    ["at"] = unlock.At, ["lastInjectedAt"] = unlock.LastInjectedAt, ["certain"] = unlock.Certain,
                });
                break;
            case UnlockEvent.Local:
                AgentLog.Info("电脑前的人自己解了锁：之前远程那次解锁不算了，结束时不重新锁屏");
                _service?.NotifyService?.Invoke("unlockedLocally", new JsonObject { ["at"] = now });
                break;
        }
    }

    /// <summary>键鼠线程注入之前（拿着 _desktop 锁）：锁屏上远程打字、按键记一笔（认"远程替人解了锁"用）。</summary>
    private void NoteInjected(ControlFrame frame)
    {
        if (_gate is null) return;
        if (frame is ControlFrame.Key { Down: true } or ControlFrame.Text or ControlFrame.SpecialKey) _relock.OnInjected(Environment.TickCount64);
    }

    /// <summary>结束时给服务的：远程替人解过锁没有、之后电脑前有没有人用（不知道是 null）、在锁屏上待了多久。</summary>
    internal JsonObject LockScreenReport()
    {
        lock (_desktop)
        {
            var locked = _lockMs + (_reportedDesktop is { Kind: RemoteDesktopKind.LockScreen, See: true } ? Environment.TickCount64 - _enteredAt : 0);
            return new JsonObject
            {
                ["unlockedByRemote"] = _relock.UnlockedByRemote is not null,
                ["certain"] = _relock.UnlockedByRemote?.Certain ?? false,
                ["localSinceUnlock"] = _relock.LocalSinceUnlock,
                ["lockSeconds"] = (int)(locked / 1000),
            };
        }
    }

    private void StopLockScreen()
    {
        try { _presence?.Dispose(); }
        catch (Exception ex) { AgentLog.Warn($"收看键鼠的线程时出错：{ex.Message}"); }
    }
}
