#if DEBUG
namespace PrivateChat.Agent.Service;

// 只从 --headless --switch-dev 进入。测试可先布置远程会话、让手动查更新等清单，再放行交接。
internal static class SwitchTest
{
    internal static async Task StopRelaunchedAsync(string dir, CancellationTokenSource lifetime)
    {
        if (!SessionWorker.TestSeamsAllowed()) return;
        File.WriteAllText(Path.Combine(dir, "resumed"), Environment.ProcessId.ToString());
        while (!lifetime.IsCancellationRequested && !File.Exists(Path.Combine(dir, "stop-resumed"))) await Task.Delay(100);
        await lifetime.CancelAsync();
    }

    internal static async Task RunAsync(SwitchCoordinator coordinator, AgentService agent, Task run, CancellationToken ct)
    {
        if (!SessionWorker.TestSeamsAllowed()) return;
        var kind = Environment.GetEnvironmentVariable("PRIVATECHAT_AGENT_TEST_SWITCH");
        if (kind != "adopt") return;
        var trigger = Environment.GetEnvironmentVariable("PRIVATECHAT_AGENT_TEST_SWITCH_TRIGGER");
        while (!run.IsCompleted && !agent.ConnectedForSwitchTest) await Task.Delay(50, ct);
        if (run.IsCompleted) return;
        Task<string>? check = null;
        if (Environment.GetEnvironmentVariable("PRIVATECHAT_AGENT_TEST_SWITCH_UPDATE") == "1")
            check = agent.CheckForUpdateAsync((_, _, _) => Task.FromResult(false), ct);
        while (trigger is not null && !File.Exists(trigger)) await Task.Delay(50, ct);
        var result = await coordinator.SwitchAsync();
        AgentLog.Info($"测试交接结果 {result.Code}：{result.Message}");
        if (check is not null) AgentLog.Info("手动检查结果：" + await check);
    }
}
#endif
