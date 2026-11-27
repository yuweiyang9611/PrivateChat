using System.Collections.Concurrent;
using PrivateChat.Agent.Session;

namespace PrivateChat.Agent.Platform;

internal static class SessionLockNotice
{
    private static readonly ConcurrentDictionary<uint, long> Until = new();
    internal static event Action<uint, long>? Locked;
    internal static long Deadline(uint session) => Until.GetValueOrDefault(session);

    internal static void Record(uint session)
    {
        var until = Environment.TickCount64 + DesktopGate.RecentLockMs;
        Until[session] = until;
        var notify = Locked;
        if (notify is not null) _ = Task.Run(() => notify(session, until));
    }
}
