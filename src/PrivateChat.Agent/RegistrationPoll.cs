namespace PrivateChat.Agent;

// 一次查询覆盖请求、收到批准、保存令牌的全过程。交接或换版本也先取得同一把锁。
internal sealed class RegistrationPoll
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    internal async Task<IDisposable> EnterAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        return new Lease(_gate);
    }

    private sealed class Lease(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }
}
