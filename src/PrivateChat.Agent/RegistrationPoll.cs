using PrivateChat.Agent.Service;

namespace PrivateChat.Agent;

public sealed record DevicePoll(string Status, string? DeviceToken, Guid? DeviceId);

// 一次查询覆盖请求、收到批准、保存令牌的全过程。交接或换版本也先取得同一把锁。
internal sealed class RegistrationPoll
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    internal async Task<DevicePoll?> PollAndSaveAsync(Func<Task<DevicePoll?>> query, Func<bool> leaving,
        AgentConfig config, string directory, SemaphoreSlim settings, CancellationToken ct, Func<string, string>? protect = null)
    {
        using var lease = await EnterAsync(ct);
        if (leaving()) return null;
        var reply = await query();
        if (reply is { Status: "approved", DeviceToken: { } token })
        {
            // 批准已经收到，注销或更新的取消信号不能再丢掉这次写入。
            await settings.WaitAsync();
            try
            {
                config.DeviceTokenProtected = (protect ?? Dpapi.Protect)(token);
                config.DeviceId = reply.DeviceId;
                config.Adoption = null;
                config.Save(directory);
            }
            finally { settings.Release(); }
        }
        return reply;
    }

    internal Task<(HandoverPayload? Payload, string? Refusal)> RetireAsync(AgentConfig config, HandoverPreview? shown,
        string name, Func<bool> leaving, Action retire, SemaphoreSlim settings, CancellationToken ct) =>
        BeforeLeavingAsync<(HandoverPayload?, string?)>(() =>
        {
            if (SwitchDecision.Refusal(true, leaving()) is { } refusal) return (null, refusal);
            var payload = SwitchDecision.Snapshot(config);
            if (shown != HandoverPreview.From(payload with { DeviceName = name })) return (null, "配对刚刚变了，请重新开始安装。");
            retire();
            return (payload, null);
        }, settings, ct);

    internal Task<bool> ApplyUpdateAsync(Func<bool> busy, Action apply, SemaphoreSlim settings, CancellationToken ct) =>
        BeforeLeavingAsync(() =>
        {
            if (busy()) return false;
            apply();
            return true;
        }, settings, ct);

    private async Task<T> BeforeLeavingAsync<T>(Func<T> action, SemaphoreSlim settings, CancellationToken ct)
    {
        using var lease = await EnterAsync(ct);
        await settings.WaitAsync(ct);
        try { ct.ThrowIfCancellationRequested(); return action(); }
        finally { settings.Release(); }
    }

    private async Task<IDisposable> EnterAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        return new Lease(_gate);
    }

    private sealed class Lease(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }
}
