using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PrivateChat.Agent.Service;

internal sealed class HandoverException(int code = InstallerExit.HandoverFailed, bool refused = false) : Exception(InstallerExit.Message(code))
{
    internal int Code => code;
    internal bool Refused => refused;
}

internal sealed record HandoverPayload(int V, string Kind, string ServerUrl, string AccessClientId, string AccessClientSecret,
    Guid? DeviceId, string? DeviceToken, string? OwnerSid)
{
    internal static HandoverPayload Parse(JsonNode? node)
    {
        try
        {
            return node?.Deserialize<HandoverPayload>(JsonSerializerOptions.Web)?.Validate() ?? throw new HandoverException();
        }
        catch (JsonException) { throw new HandoverException(); }
    }

    internal HandoverPayload Validate()
    {
        if (V != 1 || !Field(ServerUrl, 2048) || !Uri.TryCreate(ServerUrl, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https")
            || string.IsNullOrEmpty(url.Host) || url.UserInfo.Length != 0 || url.Query.Length != 0 || url.Fragment.Length != 0
            || !Field(AccessClientId, 512) || !Field(AccessClientSecret, 1024) || !ValidOwner(OwnerSid))
            throw new HandoverException();
        if (Kind switch
        {
            "setup" => DeviceId is not null || !string.IsNullOrEmpty(DeviceToken),
            "adopt" => DeviceId is null || DeviceId == Guid.Empty || !MatchesDevice(DeviceToken, DeviceId.Value),
            _ => true,
        }) throw new HandoverException();
        return this with { ServerUrl = url.AbsoluteUri.TrimEnd('/') };
    }

    private static bool Field(string? value, int bytes) => value is not null && value.Length <= bytes
        && !value.Any(char.IsControl) && Encoding.UTF8.GetByteCount(value) <= bytes;

    private static bool ValidOwner(string? sid)
    {
        if (sid is null) return true;
        if (!Field(sid, 128)) return false;
        if (!sid.StartsWith("S-1-5-21-", StringComparison.Ordinal) && !sid.StartsWith("S-1-12-1-", StringComparison.Ordinal)) return false;
        var parts = sid[9..].Split('-');
        return parts.Length == 4 && parts.All(p => uint.TryParse(p, NumberStyles.None, CultureInfo.InvariantCulture, out _));
    }

    private static bool MatchesDevice(string? token, Guid device)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 4096) return false;
        var parts = token.Split('.');
        if (parts.Length != 2 || !parts.All(p => p.Length > 0 && p.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))) return false;
        try
        {
            var encoded = parts[0].Replace('-', '+').Replace('_', '/');
            var bytes = Convert.FromBase64String(encoded.PadRight((encoded.Length + 3) / 4 * 4, '='));
            var fields = Encoding.ASCII.GetString(bytes).Split('.');
            return fields.Length == 3 && Guid.TryParseExact(fields[0], "N", out var id) && id == device
                && Guid.TryParseExact(fields[1], "N", out _) && long.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out _);
        }
        catch (FormatException) { return false; }
    }

    public override string ToString() => $"HandoverPayload(V={V}, Kind={Kind}, DeviceId={DeviceId})";
}

internal sealed record HandoverResult(int Code, bool Committed, bool ServiceRemoved, Guid? DeviceId, string Message)
{
    internal static HandoverResult FromCode(int code, Guid? id = null, bool removed = false) =>
        new(code, code == InstallerExit.Ok, removed, id, code == 0 ? "设置已保存" : InstallerExit.Message(code));
}

internal static class SwitchRules
{
    // 调用方已经等到安装进程退出。只认这一笔的回执、持久结果和真正的子进程退出码。
    internal static int FinalCode(int? receipt, int? outcome, int? exit)
    {
        if (receipt == InstallerExit.RollbackIncomplete || exit == InstallerExit.RollbackIncomplete) return InstallerExit.RollbackIncomplete;
        if (receipt is > 0) return receipt.Value;
        if (outcome is > 0) return outcome.Value;
        if (receipt == 0 || outcome == 0) return 0;
        return exit is >= 0 and <= InstallerExit.RollbackIncomplete ? exit.Value : InstallerExit.HandoverFailed;
    }

    internal static bool Retire(bool registered, bool hasTransaction, int? outcome) =>
        registered && (!hasTransaction || outcome == InstallerExit.Ok);
}

internal sealed record HandoverApproval(string Address, bool Replace)
{
    internal static HandoverApproval Describe(AgentConfig? previous, HandoverPayload request, bool registered)
    {
        var address = ImportRules.AlreadySaved(previous, request) ? previous!.ServerUrl : request.ServerUrl;
        return new(AgentConfig.DisplayServer(address), ImportRules.Replaces(previous, request) || (registered && previous is null));
    }

    internal bool Covers(HandoverApproval current) => Address == current.Address && (Replace || !current.Replace);
}

internal static class ImportRules
{
    internal static bool AlreadySaved(AgentConfig? config, HandoverPayload payload) =>
        config is { DeviceTokenProtected.Length: > 0 } && payload.Kind == "adopt" && config.DeviceId == payload.DeviceId;

    internal static bool Replaces(AgentConfig? config, HandoverPayload payload) =>
        config is { DeviceTokenProtected.Length: > 0 } && !AlreadySaved(config, payload)
        && (payload.Kind == "adopt" || !SameServer(config.ServerUrl, payload.ServerUrl));

    private static bool SameServer(string first, string second) =>
        Uri.TryCreate(first, UriKind.Absolute, out var a) && Uri.TryCreate(second, UriKind.Absolute, out var b)
        && a.AbsoluteUri.TrimEnd('/') == b.AbsoluteUri.TrimEnd('/');

    internal static AgentConfig Merge(AgentConfig existing, HandoverPayload incoming, Func<string, string> protect, bool replace = false)
    {
        var payload = incoming.Validate();
        if (AlreadySaved(existing, payload)) return existing;
        if (!replace && Replaces(existing, payload)) throw new HandoverException(InstallerExit.OtherDevice);
        bool keep = payload.Kind == "setup" && SameServer(existing.ServerUrl, payload.ServerUrl);
        var merged = new AgentConfig
        {
            ServerUrl = payload.ServerUrl,
            AccessClientId = payload.AccessClientId,
            AccessClientSecretProtected = protect(payload.AccessClientSecret),
            DeviceId = keep ? existing.DeviceId : payload.DeviceId,
            DeviceTokenProtected = keep ? existing.DeviceTokenProtected : protect(payload.DeviceToken ?? ""),
            OwnerSid = payload.Kind == "setup" ? existing.OwnerSid ?? payload.OwnerSid : payload.OwnerSid,
        };
        using var serialized = new MemoryStream();
        merged.Save(serialized);
        if (serialized.Length > 64 * 1024) throw new HandoverException();
        return merged;
    }
}
