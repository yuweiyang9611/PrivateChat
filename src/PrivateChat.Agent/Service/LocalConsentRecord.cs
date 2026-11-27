using System.Text.Json;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent.Service;

/// <summary>
/// 本机勾过"也允许处理管理员确认"的那一次远程。WindowsSession、LogonTime：勾的人在哪个 Windows 会话、哪一次登录（起工作进程时要对上）。
/// </summary>
internal sealed record LocalConsentRecord(Guid SessionId, RemoteSessionMode Mode, DateTimeOffset WrittenAt, long BootTime,
    uint WindowsSession = uint.MaxValue, DateTime? LogonTime = null)
{
    // 比较同一次服务进程中取得的开机时间。重启服务后清空记录，也不再有待确认的请求。
    internal static readonly long CurrentBoot = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - Environment.TickCount64;
    internal const int WindowSeconds = 30;

    internal bool Matches(AgentSessionRequest request, DateTimeOffset now) =>
        SessionId == request.SessionId && Mode == request.Mode && request.Consent == RemoteConsentType.Prompt
        && BootTime == CurrentBoot && now >= WrittenAt && now - WrittenAt <= TimeSpan.FromSeconds(WindowSeconds)
        && WindowsSession != uint.MaxValue && LogonTime is not null;

    internal void Save(string path)
    {
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(this));
        File.Move(path + ".tmp", path, true);
    }

    internal static LocalConsentRecord? Read(string path) =>
        JsonSerializer.Deserialize<LocalConsentRecord>(File.ReadAllText(path));
}
