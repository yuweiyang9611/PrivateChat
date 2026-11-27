using PrivateChat.Agent.Platform;

namespace PrivateChat.Agent.Service;

/// <summary>
/// 服务起来时：上一次远程替人解了锁，还没来得及处理（服务重启、升级、崩了）就留着记录（relock.json）。
/// 只有同一次开机、同一个会话、同一次登录、现在的控制台就是它、而且没锁，这份记录才算数；然后等那个会话的界面进程连上（最多 2 分钟），
/// 问它多久没人动键鼠（这时没有远程在注入，GetLastInputInfo 才准）：远程最后一次打字之后 2 秒以上还有人动过就不锁，否则锁回去。
/// 不算数的记录直接删掉。都写事件日志、给电脑前的人留话。
/// </summary>
internal static class RelockAtStart
{
    private const int HelperWaitMs = 120_000;
    private const int LocalUseMarginMs = 2000;

    public static async Task RunAsync(HelperBridgeUi bridge, string dataDir, string? testDesktop, CancellationToken ct)
    {
        try
        {
            var path = Path.Combine(dataDir, RelockMarker.FileName);
            if (!File.Exists(path)) return;
            var marker = RelockMarker.Read(path);
            var console = ConsoleState.For(testDesktop);
            var session = marker?.WindowsSession ?? ConsoleSession.None;
            var info = console.Info(session);
            if (marker is null || !marker.StillApplies(RelockMarker.CurrentBoot(DateTimeOffset.UtcNow, Environment.TickCount64), session, info.LogonTime)
                || console.ActiveId() != session || info.Lock != ConsoleSession.LockState.Unlocked)
            {
                AgentLog.Info("上次远程留下的重新锁屏记录不算数了（重启过、换了用户或已经锁上），删掉");
                RelockMarker.Delete(path);
                return;
            }
            var waited = 0;
            while (bridge.AttachedSession != session && waited < HelperWaitMs)
            {
                await Task.Delay(1000, ct);
                waited += 1000;
            }
            var idle = await bridge.IdleMsAsync(session);
            var lastInput = idle is { } ms ? Environment.TickCount64 - ms : (long?)null;
            RelockOutcome outcome;
            if (lastInput is { } at && at > marker.LastInjectedAt + LocalUseMarginMs) outcome = RelockOutcome.SkippedLocalUse;
            else outcome = await bridge.LockAsync(session) ? idle is null ? RelockOutcome.RelockedUnsure : RelockOutcome.Relocked : RelockOutcome.Failed;
            RelockMarker.Delete(path);
            AgentLog.Info($"上次远程替人解了锁（远程 {marker.RemoteSessionId}），服务起来后处理：{outcome}");
            SessionAudit.Write(outcome switch
            {
                RelockOutcome.Relocked or RelockOutcome.RelockedUnsure => $"远程 {marker.RemoteSessionId}：服务重启后重新锁屏了",
                RelockOutcome.SkippedLocalUse => $"远程 {marker.RemoteSessionId}：服务重启后看到电脑前的人用过电脑，没有重新锁屏",
                _ => $"远程 {marker.RemoteSessionId}：服务重启后没能重新锁屏",
            });
            if (RelockRules.Notice(marker.Controller, marker.Operated, -1, outcome) is { } text) bridge.ShowRemoteNotice(text, session);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            AgentLog.Error("处理上次远程留下的重新锁屏记录时出错", ex);
        }
    }
}
