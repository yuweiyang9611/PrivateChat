namespace PrivateChat.Agent.Service;

internal enum SwitchAction { Retry, Clean, Resume, Stuck }

/// <summary>双击程序时，这个账户认领不了记录里那笔安装（见 <see cref="SwitchDecision.Unclaimed"/>）以后做哪件事。</summary>
internal enum UnclaimedStart { PerUser, Recover, InProgress, Installed, InstalledStopped }

internal static class SwitchDecision
{
    /// <summary>
    /// 双击程序（不是开机自启）、这个账户认领不了记录里那笔安装的时候：不是这个账户发起的，或者这个账户里已经设置过服务器
    /// （托盘「装成系统服务…」交出去以后留下的那一份只剩服务器地址；首次运行的那笔只认还没设置过的账户）。
    /// 以前这种一律说"已经装成系统服务了"：2026-11-28 虚拟机第八轮，先在托盘里换成系统服务、再把安装程序结束在停服务以后，
    /// 服务停着、记录还在，双击三次都这么说，不问恢复（第七轮这个账户里没有 config.json，认领得了，问了）。
    /// 没有服务：照旧按用户运行。还有没做完的那笔：安装程序（或者接手它的服务）还在，说正在安装；都不在了，问要不要恢复
    /// （提权的 --recover-install 自己按记录核对退不退，<see cref="RecoveryRules.RecoverOnRequest"/>）。
    /// 没有没做完的：服务停着就照实说停着，在跑才叫人看托盘图标。查不到有没有登记服务（null）的，和以前一样说装成了系统服务。
    /// </summary>
    internal static UnclaimedStart Unclaimed(bool? registered, bool pending, bool installerActive, bool stopped) =>
        registered == false ? UnclaimedStart.PerUser
        : pending && installerActive ? UnclaimedStart.InProgress
        : pending && registered == true ? UnclaimedStart.Recover
        : registered == true && stopped ? UnclaimedStart.InstalledStopped
        : UnclaimedStart.Installed;

    /// <summary>双击时说"装成了系统服务"的那句：服务停着时没有托盘图标，不能叫人去看（第八轮）。</summary>
    internal static string InstalledText(bool stopped) => stopped
        ? "这台电脑的远程协助装成了系统服务，但现在没有在运行，屏幕右下角也没有它的托盘图标。请重启一次电脑；还不行的话，重新运行一次安装程序。"
        : "这台电脑的远程协助已经装成系统服务了，看看屏幕右下角的托盘图标。";

    internal const string InstallInProgress = "现在正在安装远程协助。如果开着安装窗口，请先在那个窗口里做完或者把它关掉；过一会儿再双击一次这个程序。";

    /// <summary>该问恢复、却弹不了问话的时候（无界面运行、开发测试目录）记的那句。</summary>
    internal const string UnfinishedInstall = "上次安装没有完成。请双击这个程序恢复，或者重新运行一次安装程序。";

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
