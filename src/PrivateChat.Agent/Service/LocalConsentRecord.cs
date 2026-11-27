using System.Text.Json;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent.Service;

internal sealed record LocalConsentRecord(Guid SessionId, RemoteSessionMode Mode, DateTimeOffset WrittenAt, long BootTime)
{
    // 比较同一次服务进程中取得的开机时间。重启服务后清空记录，也不再有待确认的请求。
    internal static readonly long CurrentBoot = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - Environment.TickCount64;
    internal const int WindowSeconds = 30;

    internal bool Matches(AgentSessionRequest request, DateTimeOffset now) =>
        SessionId == request.SessionId && Mode == request.Mode && request.Consent == RemoteConsentType.Prompt
        && BootTime == CurrentBoot && now >= WrittenAt && now - WrittenAt <= TimeSpan.FromSeconds(WindowSeconds);

    internal void Save(string path)
    {
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(this));
        File.Move(path + ".tmp", path, true);
    }

    internal static LocalConsentRecord? Read(string path) =>
        JsonSerializer.Deserialize<LocalConsentRecord>(File.ReadAllText(path));
}
