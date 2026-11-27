namespace PrivateChat.Agent.Service;

internal enum SwitchAction { Retry, Clean, Resume, Stuck }

internal static class SwitchDecision
{
    internal static bool CanOffer(bool elevated, bool session) => !elevated || !session;

    internal static bool AskBeforeActive(string? owner, string? consoleUser) =>
        !string.IsNullOrEmpty(owner) && consoleUser is not null && !string.Equals(owner, consoleUser, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 远程进行中，电脑前现在这一次登录能不能接着看：没人登录、没有记下归属账户、就是归属账户、就是答应过的那一次登录（账户和登录时间都对上）才能；
    /// 有人登录却查不到是谁、别的账户，都要先问（工作进程的 LoginProbe 和服务的 WorkerSessionHost 用的是这同一条）。
    /// </summary>
    internal static bool ConsoleLoginAllowed(string? owner, ConsoleLogin login, ConsoleLogin? approved, bool loggedOn) =>
        !loggedOn || string.IsNullOrEmpty(owner)
        || string.Equals(login.Sid, owner, StringComparison.OrdinalIgnoreCase) || approved?.Authorizes(login) == true;

    internal static string InstallPrompt(string server, IReadOnlyList<string> accounts, string? controller, string instructions)
    {
        var lines = new List<string> { $"服务器：{server}", "装好后，家人可以按这台电脑的设置，在弹出管理员确认或锁屏时帮忙。", instructions };
        if (accounts.Count > 0) lines.Add($"这台电脑还有这些 Windows 账户：{string.Join("、", accounts)}。他们登录时，家人远程要先经他们同意。");
        if (controller is not null) lines.Add($"现在是 {controller} 在远程帮忙。点「是」后这次远程会断开，装好后可以重新连接。");
        else lines.Add("如果安装时有人正在远程，这次远程会断开。");
        lines.Add("要装成系统服务吗？");
        return string.Join("\r\n\r\n", lines);
    }

    internal const string UpdateBusy = "正在检查或安装更新，请稍后再试。";
    internal static string? Refusal(bool gateTaken, bool leaving) => !gateTaken || leaving ? UpdateBusy : null;

    internal static string PayloadKind(Guid? device, bool token) => device.HasValue && token ? "adopt" : "setup";

    internal static HandoverPayload Snapshot(AgentConfig config)
    {
        if (config.DeviceId is null && config.DeviceTokenProtected.Length > 0)
            throw new InvalidDataException("无法读取这台电脑的配对。");
        var token = config.DeviceToken;
        if (config.DeviceTokenProtected.Length > 0 && token.Length == 0)
            throw new InvalidDataException("无法读取这台电脑的配对。");
        var secret = config.AccessClientSecret;
        if (config.AccessClientSecretProtected.Length > 0 && secret.Length == 0) throw new InvalidDataException("无法读取连接凭据。");
        var kind = PayloadKind(config.DeviceId, token.Length > 0);
        var adopt = kind == "adopt";
        return new HandoverPayload(1, kind, config.ServerUrl, config.AccessClientId,
            secret, adopt ? config.DeviceId : null, adopt ? token : null, null,
            RetiringSession: adopt ? config.RetiredSession : null, PendingEnds: adopt ? config.PendingEnds?.ToArray() : null).Validate();
    }

    internal static bool CredentialMatches(AgentConfig saved, HandoverPayload request) =>
        request.DeviceId is { } id && saved.DeviceId == id && ImportRules.SameServer(saved.ServerUrl, request.ServerUrl)
        && HandoverPayload.MatchesDevice(saved.DeviceToken, id);

    internal static SwitchAction Decide(int? outcome, bool absent) =>
        outcome == InstallerExit.RollbackIncomplete ? SwitchAction.Stuck :
        outcome == 0 ? SwitchAction.Clean : absent ? SwitchAction.Resume : SwitchAction.Stuck;

    internal static SwitchAction Start(bool? installed, bool pending, int? outcome,
        bool setup, Guid? mine, Guid? expected, Guid? service, bool token)
    {
        if (outcome == 0 && installed == true && !pending
            && (setup || (expected.HasValue && expected == service && (expected == mine || !token))))
            return SwitchAction.Clean;
        if (installed is null) return SwitchAction.Stuck;
        if (setup && installed == false) return SwitchAction.Resume;
        if (pending) return token ? SwitchAction.Retry : SwitchAction.Stuck;
        if (installed == false) return SwitchAction.Resume;
        if (token && service is null) return SwitchAction.Retry;
        return SwitchAction.Stuck;
    }

    internal static void ClearPairing(AgentConfig config, Guid? transferred)
    {
        if (transferred is null || config.DeviceId != transferred) return;
        config.DeviceId = null;
        config.DeviceTokenProtected = "";
    }
}
