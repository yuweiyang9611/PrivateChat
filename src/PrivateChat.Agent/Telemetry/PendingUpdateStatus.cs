using System.Text.Json;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent.Telemetry;

internal sealed record PendingUpdateStatus(Guid Device, string OriginHash, AgentUpdateStatusReport Status)
{
    internal static PendingUpdateStatus Parse(string text)
    {
        var saved = JsonSerializer.Deserialize<PendingUpdateStatus>(text);
        if (saved is not { OriginHash.Length: 64, Status: not null } || saved.Device == Guid.Empty || !saved.OriginHash.All(Uri.IsHexDigit))
            throw new JsonException("待上报的更新状态读不出来");
        return saved;
    }
}
