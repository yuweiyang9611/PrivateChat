using System.Text.Json;

namespace PrivateChat.Api.Features.Remote;

/// <summary>
/// 被控端接通快速线路时先直连还是先只走 TURN（<see cref="PrivateChat.Contracts.Remote.RemoteRealtimeInfo.PreferRelay"/>）：
/// 看这台电脑最近几次远程被控端报的接通记录（AgentSessionTelemetry.PublisherAttempts，strategy "all" = 先直连、"relay" = 只走 TURN）。
/// 从最近的一次往前看，第一次有接通记录的远程说了算：直连接通过就不提示；直连没接通、只走 TURN 接通了就提示先走 TURN；
/// 只有失败的那次跳过、再往前看。2026-12-05 加：弱网那台电脑直连 Cloudflare 的 UDP 走不通，每次接通都先白等 6 秒直连超时。
/// </summary>
public static class RealtimeIceHint
{
    public const int LookbackDays = 7;
    public const int MaxSessions = 5;

    /// <param name="agentTelemetryNewestFirst">被控端遥测的 JSON（库里存的 AgentSessionTelemetry），新的在前。</param>
    public static bool PreferRelay(IEnumerable<string> agentTelemetryNewestFirst)
    {
        foreach (var json in agentTelemetryNewestFirst)
        {
            bool direct = false, relay = false;
            try
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind != JsonValueKind.Object
                    || !doc.RootElement.TryGetProperty("publisherAttempts", out var attempts) || attempts.ValueKind != JsonValueKind.Array) continue;
                foreach (var a in attempts.EnumerateArray())
                {
                    if (a.ValueKind != JsonValueKind.Object || Text(a, "outcome") != "connected") continue;
                    switch (Text(a, "strategy"))
                    {
                        case "all": direct = true; break;
                        case "relay": relay = true; break;
                    }
                }
            }
            catch (JsonException)
            {
                continue;
            }
            if (direct) return false;
            if (relay) return true;
        }
        return false;
    }

    private static string? Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
