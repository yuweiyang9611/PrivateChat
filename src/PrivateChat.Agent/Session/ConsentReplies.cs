using System.Collections.Concurrent;

namespace PrivateChat.Agent.Session;

// 窗口关闭后，已经点下的答复独立于窗口的取消信号。交接前还没有送到的再送一次。
internal sealed class ConsentReplies<T> where T : class
{
    private readonly ConcurrentDictionary<Guid, Func<CancellationToken, Task<T?>>> _pending = new();

    internal async Task<T?> SubmitAsync(Guid session, bool? answer, Func<bool, CancellationToken, Task<T?>> send)
    {
        if (answer is not { } choice) return null;
        Task<T?> Deliver(CancellationToken ct) => send(choice, ct);
        _pending[session] = Deliver;
        var result = await Deliver(CancellationToken.None);
        _pending.TryRemove(new KeyValuePair<Guid, Func<CancellationToken, Task<T?>>>(session, Deliver));
        return result;
    }

    internal void Forget(Guid session) => _pending.TryRemove(session, out _);

    internal async Task SettleAsync(CancellationToken ct)
    {
        foreach (var entry in _pending)
        {
            await entry.Value(ct);
            _pending.TryRemove(entry);
        }
    }
}
