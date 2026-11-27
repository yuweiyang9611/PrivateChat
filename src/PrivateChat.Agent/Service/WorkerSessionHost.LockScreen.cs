using System.Text.Json.Nodes;
using PrivateChat.Agent.Platform;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent.Service;

/// <summary>
/// 锁屏（服务这边）：工作进程说远程替人解了锁，就在数据目录里记一份（relock.json）、写事件日志；结束时（所有结束的路子都走 DisposeAsync）
/// 远程解过锁、之后电脑前没人用（不知道也算）、控制台还是那个会话而且没锁，就请那个会话里的界面进程锁屏（LockWorkStation，以登录用户的身份），
/// 然后删掉记录、写事件日志，给电脑前的人留一段话（解锁以后才弹，服务重启也不丢）。
/// 工作进程说的"有人用了"只会让它少锁，说的"替人解了锁"只会让它多锁：都不会多给远程什么。
/// </summary>
internal sealed partial class WorkerSessionHost
{
    private RelockMarker? _unlock;
    private bool _localSinceUnlock;

    private string DataDir => SessionLauncher.CurrentUserOnly ? logDir : ServicePaths.DataDir;
    private string MarkerPath => Path.Combine(DataDir, RelockMarker.FileName);

    private void OnLockScreenEvent(string cmd, JsonObject message)
    {
        switch (cmd)
        {
            case "unlockedByRemote":
            {
                var info = _console.Info(_session);
                var marker = new RelockMarker(_session, info.LogonTime, RelockMarker.CurrentBoot(DateTimeOffset.UtcNow, Environment.TickCount64),
                    message["at"]?.GetValue<long>() ?? Environment.TickCount64, message["lastInjectedAt"]?.GetValue<long>() ?? Environment.TickCount64,
                    Id, AuditFields.Controller(Request.ControllerName), message["certain"]?.GetValue<bool>() == true, Request.Mode == RemoteSessionMode.Control);
                lock (_authority)
                {
                    _unlock = marker;
                    _localSinceUnlock = false;
                }
                try { marker.Save(MarkerPath); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { AgentLog.Warn($"记不下重新锁屏的记录：{ex.Message}"); }
                AgentLog.Info($"远程 {Id}：远程替人解了锁，结束时电脑前没人用就重新锁上");
                SessionAudit.Write($"{marker.Controller} 远程替电脑前的人解了锁（远程 {Id}）");
                break;
            }
            case "unlockedLocally":
                lock (_authority) _unlock = null;
                RelockMarker.Delete(MarkerPath);
                AgentLog.Info($"远程 {Id}：电脑前的人自己解了锁，结束时不重新锁屏");
                break;
            case "physicalInput":
                lock (_authority) _localSinceUnlock = true;
                AgentLog.Info($"远程 {Id}：远程解锁之后电脑前的人用了键鼠，结束时不重新锁屏");
                break;
        }
    }

    /// <summary>这次远程收尾（工作进程已经停了）：要不要锁回去，给电脑前的人留话。stopped：工作进程 stop 的回答（没回话是 null）。</summary>
    private async Task FinishLockScreenAsync(JsonObject? stopped)
    {
        try
        {
            RelockMarker? marker;
            bool localSeen;
            lock (_authority) (marker, localSeen) = (_unlock, _localSinceUnlock);
            var lockSeconds = stopped?["lockSeconds"]?.GetValue<int>() ?? 0;
            // 工作进程说的"之后有人用过"：true / false；没回话、看不到真键鼠的是 null（按不知道算，要锁回去）
            bool? local = localSeen ? true : stopped?["localSinceUnlock"] is JsonValue reported && reported.TryGetValue<bool>(out var said) ? said : null;
            var outcome = RelockOutcome.NotNeeded;
            if (marker is not null)
            {
                var info = _console.Info(_session);
                var consoleIsSession = _console.ActiveId() == _session && info.LogonTime == marker.LogonTime;
                var unlocked = info.Lock == ConsoleSession.LockState.Unlocked;
                if (local == true) outcome = RelockOutcome.SkippedLocalUse;
                else if (!RelockRules.ShouldRelock(true, local, consoleIsSession, unlocked)) outcome = RelockOutcome.SkippedNotNeeded;
                else outcome = await LockAsync() ? local is null ? RelockOutcome.RelockedUnsure : RelockOutcome.Relocked : RelockOutcome.Failed;
                RelockMarker.Delete(MarkerPath);
                SessionAudit.Write(outcome switch
                {
                    RelockOutcome.Relocked or RelockOutcome.RelockedUnsure => $"远程 {Id} 结束：已重新锁屏",
                    RelockOutcome.SkippedLocalUse => $"远程 {Id} 结束：电脑前的人回来用了电脑，没有重新锁屏",
                    RelockOutcome.Failed => $"远程 {Id} 结束：没能重新锁屏",
                    _ => $"远程 {Id} 结束：电脑已经锁上或换了用户，不用重新锁屏",
                });
            }
            var operated = Request.Mode == RemoteSessionMode.Control;
            if (RelockRules.Notice(AuditFields.Controller(Request.ControllerName), operated, lockSeconds, outcome) is { } text)
                ui.ShowRemoteNotice(text, _session);
        }
        catch (Exception ex)
        {
            AgentLog.Error($"远程 {Id}：结束时处理锁屏出错", ex);
        }
    }

    /// <summary>请工作进程所在会话里的界面进程锁屏（以登录用户的身份；开发模式的界面进程只写一行日志，不真锁）。</summary>
    private async Task<bool> LockAsync()
    {
        var ok = await ui.LockAsync(_session);
        AgentLog.Info(ok ? $"远程 {Id}：重新锁屏了" : $"远程 {Id}：没能重新锁屏（界面进程不在这个会话里，或者锁屏失败）");
        return ok;
    }
}
