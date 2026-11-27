namespace PrivateChat.Agent.Session;

// 调用方持有会话锁时摘下旧进程。等它退出时让出这把锁，新请求、重新设置和本机断开都能撤销替换。
internal sealed class RunnerTeardown
{
    internal static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(15);
    internal Task Drained { get; private set; } = Task.CompletedTask;
    internal Guid? Replacement { get; private set; }
    private long _generation;

    internal Task DisposeOutsideGate(IAsyncDisposable runner) =>
        Drained = Task.Run(async () => await runner.DisposeAsync());

    internal void Invalidate()
    {
        _generation++;
        Replacement = null;
    }

    internal async Task<bool> WaitForReplacementAsync(Guid session, SemaphoreSlim gate, Func<bool> current)
    {
        var generation = ++_generation;
        var drain = Drained;
        if (drain.IsCompletedSuccessfully)
        {
            Replacement = null;
            return current();
        }
        Replacement = session;
        gate.Release();
        try { await drain.WaitAsync(StopTimeout); }
        finally
        {
            await gate.WaitAsync();
            if (generation == _generation) Replacement = null;
        }
        return generation == _generation && current();
    }
}
