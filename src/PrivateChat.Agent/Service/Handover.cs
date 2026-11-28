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
    Guid? DeviceId, string? DeviceToken, [property: System.Text.Json.Serialization.JsonPropertyName("ownerSid")] string? RequesterSid, string? DeviceName = null, Guid? RetiringSession = null, Guid[]? PendingEnds = null)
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
        if (!Field(DeviceName ?? "", 256) || V != 1 || !Field(ServerUrl, 2048) || !Uri.TryCreate(ServerUrl, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https")
            || string.IsNullOrEmpty(url.Host) || url.UserInfo.Length != 0 || url.Query.Length != 0 || url.Fragment.Length != 0
            || !Field(AccessClientId, 512) || !Field(AccessClientSecret, 1024) || !ValidOwner(RequesterSid))
            throw new HandoverException();
        if (PendingEnds is { } ends && (ends.Length > AgentConfig.MaxPendingEnds || ends.Contains(Guid.Empty))) throw new HandoverException();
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

    internal static bool MatchesDevice(string? token, Guid device)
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
    internal bool RolledBack { get; init; }
    internal int? ReceiptCode { get; init; }
    internal int? TransactionOutcome { get; init; }
    internal bool PayloadRequested { get; init; }
    internal static HandoverResult FromCode(int code, Guid? id = null, bool removed = false) =>
        new(code, code == InstallerExit.Ok, removed, id, code == 0 ? "设置已保存" : InstallerExit.Message(code));
}

internal static class SwitchRules
{
    // 只认本次回执和持久结果；已经退出时再看安装进程的退出码。
    internal static int FinalCode(int? receipt, int? outcome, int? exit)
    {
        if (receipt is > 0) return receipt.Value;
        if (outcome == InstallerExit.Ok) return InstallerExit.Ok;
        if (exit == InstallerExit.RollbackIncomplete) return InstallerExit.RollbackIncomplete;
        if (outcome is > 0) return outcome.Value;
        if (exit is > 0 and <= InstallerExit.UnreadablePairing) return exit.Value;
        if (receipt == 0) return 0;
        return exit is >= 0 and <= InstallerExit.RollbackIncomplete ? exit.Value : InstallerExit.HandoverFailed;
    }

    internal static bool TestActions(string? flag, Func<bool> system) => flag == "1" && !system();

    internal static bool Terminal(int? code, TransferProof? proof, bool pending) => code switch
    {
        null => false,
        InstallerExit.Ok => proof?.PermitsCleanup == true,
        InstallerExit.RollbackIncomplete => true,
        _ => !pending,
    };

}

internal sealed record HandoverPreview(string Kind, string ServerUrl, Guid? DeviceId, string DeviceName)
{
    internal static HandoverPreview From(HandoverPayload p) => new(p.Kind, p.ServerUrl.TrimEnd('/'), p.DeviceId, p.DeviceName ?? "");

    internal HandoverPreview Validate()
    {
        if (DeviceName is null || DeviceName.Length > 256 || DeviceName.Any(char.IsControl)
            || Kind is not ("setup" or "adopt") || (Kind == "adopt") != DeviceId.HasValue || DeviceId == Guid.Empty)
            throw new HandoverException();
        var valid = new HandoverPayload(1, "setup", ServerUrl, "", "", null, null, null, DeviceName).Validate();
        return this with { ServerUrl = valid.ServerUrl };
    }
}

internal sealed record ConsoleLogin(string? Sid, DateTime? Logon)
{
    internal bool Authorizes(ConsoleLogin? current) =>
        Sid is { Length: > 0 } && Logon.HasValue && this == current;
}

internal sealed record TransferProof(Guid Transaction, Guid? DeviceId, string Kind, string ServerUrl, string Requester, bool AlreadyPresent = false, bool Accepted = false, bool Rejected = false)
{
    internal bool PermitsCleanup => Kind == "setup" || (Kind == "adopt" && Accepted);
    internal bool PermitsResume(bool stopped, bool rolledBack) => Kind == "adopt" && !Accepted && (Rejected || stopped || rolledBack);

    internal bool Covers(Guid id, Guid? device, string kind, string? server, string sid) =>
        Transaction == id && DeviceId == device && Kind == kind && Requester == sid
        && server is not null && ImportRules.SameServer(ServerUrl, server);
}

/// <summary>装完以后原来的配对怎么样（给安装确认窗口里的话用，和 <see cref="ImportRules.Merge"/> 实际做的一致）。</summary>
internal enum PairingEffect
{
    /// <summary>原来没有配对：没什么可说的。</summary>
    None,
    /// <summary>原来的配对留着（同一台设备、同一个服务器的配置串），网页上还是这台电脑。</summary>
    Keeps,
    /// <summary>原来的配对换掉（换了服务器、换成另一台设备）。</summary>
    Replaces,
    /// <summary>装着服务，但读不出（或不敢用）原来的设置：装好后要重新配对。</summary>
    Unknown,
}

/// <summary>
/// Replace 是给服务的许可（能不能动原来的配对，<see cref="ImportRules.Merge"/> 的 replace），Effect 是装完实际的结果，窗口里的话只看 Effect：
/// 同一个服务器的配置串也要许可（Merge 会换掉 Access 凭据），但配对是留着的（2026-11-27 虚拟机第六轮：窗口以前按许可说"会替换配对"，其实没换）。
/// </summary>
internal sealed record HandoverApproval(string Address, bool Replace, PairingEffect Effect = PairingEffect.None)
{
    internal static HandoverApproval Describe(AgentConfig? previous, HandoverPayload request, bool registered) =>
        Describe(previous, HandoverPreview.From(request), registered);

    internal static HandoverApproval Describe(AgentConfig? previous, HandoverPreview preview, bool registered)
    {
        var request = new HandoverPayload(1, preview.Kind, preview.ServerUrl, "", "", preview.DeviceId, null, null);
        var address = ImportRules.AlreadySaved(previous, request) ? previous!.ServerUrl : request.ServerUrl;
        var replace = ImportRules.Replaces(previous, request) || (registered && previous is null);
        var effect = ImportRules.KeepsPairing(previous, request) ? PairingEffect.Keeps
            : ImportRules.Replaces(previous, request) ? PairingEffect.Replaces
            : registered && previous is null ? PairingEffect.Unknown : PairingEffect.None;
        return new(ServerText(address), replace, effect);
    }

    /// <summary>窗口里显示的服务器：只有协议、主机、端口和路径。</summary>
    internal static string ServerText(string url) =>
        AgentConfig.DisplayServer(url) + (Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.AbsolutePath.TrimEnd('/') : "");

    /// <summary>
    /// 点「安装」之前看到的话装的时候还得是真的：许可只能比当时的大，结果要和当时说的一样。
    /// 当时说"读不出来、可能替换"的什么都盖得住；说"会替换"、现在没有可替换的也行；说"配对保留"的，现在必须还是保留。
    /// </summary>
    internal bool Covers(HandoverApproval current) => Address == current.Address && (Replace || !current.Replace)
        && (Effect == current.Effect || Effect == PairingEffect.Unknown || Effect == PairingEffect.Replaces && current.Effect == PairingEffect.None);

    /// <summary>确认窗口里"设备编号"那一行：配对留着的写原来的编号，带着配对交过来的写交来的，别的装好后才配对。</summary>
    internal string DeviceText(AgentConfig? previous, HandoverPreview preview) =>
        (Effect == PairingEffect.Keeps ? previous?.DeviceId : null)?.ToString() ?? preview.DeviceId?.ToString() ?? "尚未配对";

    /// <summary>确认窗口里说原来的配对会怎样的那句（没有可说的就是空的）。</summary>
    internal string PairingText(AgentConfig? previous) => Effect switch
    {
        PairingEffect.Keeps => $"这台电脑已经设置过（服务器：{ServerText(previous!.ServerUrl)}）。继续安装会更新程序，原来的配对保留，网页上还是这台电脑，不用重新输设备码。"
            + (previous.AccessClientId.Length > 0 ? "连接凭据会换成这次配置串里的。" : ""),
        PairingEffect.Replaces => "继续安装会替换这台电脑原有的配对或连接凭据。",
        PairingEffect.Unknown => "如果这台电脑已经配对，继续安装会替换原有配对。",
        _ => "",
    };

    /// <summary>已经提权、不填配置串升级（只换程序）时的那句：原来配好了对的，配对留着。</summary>
    internal static string UpgradeText(AgentConfig? previous, bool registered) =>
        KeptAfterInstall(previous, registered, null)
            ? $"这台电脑已经设置过（服务器：{ServerText(previous!.ServerUrl)}）。这次只更新程序，原来的配对保留，网页上还是这台电脑，不用重新输设备码。"
            : "";

    /// <summary>
    /// 装完原来的配对还在不在：不填配置串（setup 为 null）的升级是装着服务、带过去的设置里有配对；
    /// 填了配置串的和窗口里说"配对保留"的是同一个条件（<see cref="ImportRules.KeepsPairing"/>）。
    /// </summary>
    internal static bool KeptAfterInstall(AgentConfig? carried, bool registered, HandoverPayload? setup) =>
        setup is null ? registered && carried is { DeviceTokenProtected.Length: > 0 } : ImportRules.KeepsPairing(carried, setup);

    /// <summary>安装窗口装好后的最后一句：配对留着的不会有设备码，别叫人去等（虚拟机第七轮：升级完也说"如果托盘显示设备码"）。</summary>
    internal static string DoneText(bool keptPairing) => keptPairing
        ? "这台电脑还是原来配好的那台，网页上不用重新输设备码。这个窗口可以关了。"
        : "如果托盘显示设备码，请到网页上输入。这个窗口可以关了。";

    /// <summary>
    /// 从按用户运行的那一份交过来的（托盘的「装成系统服务…」，Kind 是 adopt）：确认窗口里说它的配对会怎样、它自己会怎样。
    /// 服务这边原来没有配对（None）时，装完就是交过来的这一台（<see cref="ImportRules.Merge"/>），和装在原来的服务上一样说"配对保留"；
    /// 服务原来有别的配对、读不出来的，前面那句已经说了会替换，这里不再说保留。装好了交过来的那一份都会退出（SwitchCoordinator 的 Clean）。
    /// </summary>
    internal string HandoverText(HandoverPreview preview) => preview.Kind != "adopt" ? ""
        : (Effect == PairingEffect.None ? "这个账户里原来的配对会带过去：装好后配对保留，网页上还是这台电脑，不用重新输设备码。" : "")
          + "发起安装的账户里正在运行的远程协助会被关掉，换成系统服务接着运行。";
}

internal static class ImportRules
{
    internal static bool AlreadySaved(AgentConfig? config, HandoverPayload payload) =>
        config is { DeviceTokenProtected.Length: > 0 } && payload.Kind == "adopt" && config.DeviceId == payload.DeviceId;

    internal static bool Replaces(AgentConfig? config, HandoverPayload payload) =>
        config is { DeviceTokenProtected.Length: > 0 } && !AlreadySaved(config, payload);

    /// <summary>配置串指向原来的服务器：<see cref="Merge"/> 留着原来的设备编号、令牌和归属，只换 Access 凭据。</summary>
    internal static bool KeepsDevice(AgentConfig config, HandoverPayload payload) =>
        payload.Kind == "setup" && SameServer(config.ServerUrl, payload.ServerUrl);

    /// <summary>原来有配对，装完还是那一个（<see cref="Merge"/> 的结果）。</summary>
    internal static bool KeepsPairing(AgentConfig? config, HandoverPayload payload) =>
        config is { DeviceTokenProtected.Length: > 0 } && (AlreadySaved(config, payload) || KeepsDevice(config, payload));

    internal static bool SameServer(string first, string second) =>
        Uri.TryCreate(first, UriKind.Absolute, out var a) && Uri.TryCreate(second, UriKind.Absolute, out var b)
        && a.AbsoluteUri.TrimEnd('/') == b.AbsoluteUri.TrimEnd('/');

    internal static AgentConfig RecordAdoption(AgentConfig previous, AgentConfig config, HandoverPayload payload, Guid id, string? priorOwner)
    {
        if (ReferenceEquals(config, previous))
        {
            config = previous.Copy();
            config.OwnerSid = priorOwner;
        }
        config.Adoption = id;
        foreach (var ended in payload.PendingEnds ?? []) config.RememberEnd(ended);
        if (payload.RetiringSession is { } retired) config.RememberEnd(retired);
        return config;
    }

    internal static AgentConfig Merge(AgentConfig existing, HandoverPayload incoming, Func<string, string> protect, bool replace = false)
    {
        var payload = incoming.Validate();
        if (AlreadySaved(existing, payload)) return existing;
        if (!replace && Replaces(existing, payload)) throw new HandoverException(InstallerExit.OtherDevice);
        bool keep = KeepsDevice(existing, payload);
        var merged = new AgentConfig
        {
            ServerUrl = payload.ServerUrl,
            AccessClientId = payload.AccessClientId,
            AccessClientSecretProtected = protect(payload.AccessClientSecret),
            DeviceId = keep ? existing.DeviceId : payload.DeviceId,
            DeviceTokenProtected = keep ? existing.DeviceTokenProtected : protect(payload.DeviceToken ?? ""),
            PendingEnds = keep ? existing.PendingEnds : null,
            RetiredSession = keep ? existing.RetiredSession : null,
            OwnerSid = keep ? existing.OwnerSid : payload.RequesterSid,
        };
        using var serialized = new MemoryStream();
        merged.Save(serialized);
        if (serialized.Length > 64 * 1024) throw new HandoverException();
        return merged;
    }
}
