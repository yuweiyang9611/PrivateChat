using PrivateChat.Agent.Service;

namespace PrivateChat.Agent.Ui;

internal enum FirstRunOffer
{
    Offer, Disabled, AlreadyConfigured, Reset, NotSingleFile, BadSignature, ServicePresent,
    NotConsole, NetworkDrive, RemovableDrive, SubstitutedDrive, OtherDrive, Busy, SourceChanged, CheckFailed, NotPaired,
}

internal enum ElevationKind { Full, Limited, Standard }
internal enum FirstRunOutcome { Committed, Resume, Stuck }

internal static class FirstRunRules
{
    internal const int MaxSetupChars = 32 * 1024;

    internal static FirstRunOffer Availability(bool enabled, bool hasToken, bool isReset, bool singleFile, bool signed,
        bool servicePresent, bool atConsole, DriveType drive, bool substituted, bool busy) => true switch
    {
        _ when !enabled => FirstRunOffer.Disabled,
        _ when hasToken => FirstRunOffer.AlreadyConfigured,
        _ when isReset => FirstRunOffer.Reset,
        _ when busy => FirstRunOffer.Busy,
        _ when !singleFile => FirstRunOffer.NotSingleFile,
        _ when !signed => FirstRunOffer.BadSignature,
        _ when servicePresent => FirstRunOffer.ServicePresent,
        _ when !atConsole => FirstRunOffer.NotConsole,
        _ => DriveAvailability(drive, substituted),
    };

    internal static FirstRunOffer DriveAvailability(DriveType drive, bool substituted) => drive switch
    {
        DriveType.Network => FirstRunOffer.NetworkDrive,
        DriveType.Removable => FirstRunOffer.RemovableDrive,
        DriveType.Fixed => substituted ? FirstRunOffer.SubstitutedDrive : FirstRunOffer.Offer,
        _ => FirstRunOffer.OtherDrive,
    };

    internal const string ServiceButton = "装成系统服务（推荐）";
    internal const string UserButton = "只在这个账户里运行（不用管理员）";
    // 这句和 FirstRunInstall.EntryPointsEnabled 一起上线，等远程协助支持管理员确认才显示。
    internal const string ServiceBenefit = "装好后，弹出「管理员确认」（UAC）的窗口时，家人也能远程帮你点。";
    internal const string ConfirmInstall = "在安装窗口核对服务器和发起安装的账户，再点「安装」。";

    internal static (string Primary, string Secondary, string Instructions) Choice(ElevationKind elevation) =>
        (ServiceButton, UserButton, elevation switch
        {
            ElevationKind.Full => ConfirmInstall,
            ElevationKind.Limited => "如果 Windows 弹出确认窗口，请点「是」。" + ConfirmInstall,
            _ => "需要家里管电脑的人输入管理员密码。" + ConfirmInstall,
        });

    /// <summary>
    /// 没装成时给人看的一小句原因：交回来的话（"没能把设置交给系统服务：读写文件或注册表时出错（0x80070522）。\n详细记录在……"）只取第一行冒号后面那段，
    /// 去掉句号；没有冒号就整行；什么都没有就用退出码的说法。
    /// </summary>
    internal static string ShortReason(string? message, int code)
    {
        var line = (message ?? "").Split('\n')[0].Trim().TrimEnd('\r').Trim();
        var colon = line.IndexOf('：');
        if (colon >= 0 && colon + 1 < line.Length) line = line[(colon + 1)..].Trim();
        line = line.TrimEnd('。', '.');
        return line.Length > 0 ? line : InstallerExit.Message(code);
    }

    /// <summary>
    /// 首次运行时没装成的原因：Windows 的管理员确认没点「是」（没打开安装窗口，所以没有回执）、
    /// 安装窗口点了「取消」或放着没点（回执是"已取消"，两种分不开），其余用安装窗口自己说的原因。
    /// </summary>
    internal static string FailureReason(int code, int? receipt, string? message) => code switch
    {
        InstallerExit.Cancelled when receipt is null => "Windows 弹出的管理员确认没有点「是」",
        InstallerExit.Cancelled => "安装窗口点了「取消」，或者放着没点、过两分钟自己关了",
        _ => ShortReason(message, code),
    };

    /// <summary>
    /// 首次运行时装成系统服务没成、接着只在这个账户里运行：说清楚为什么、现在怎样、以后怎么再装。
    /// 这时还没配对，托盘菜单里要等配好对才有「装成系统服务…」（FirstRunInstall 的 existing 那条：要按用户的配对交给服务），
    /// 所以先说用设备码添加（虚拟机第七轮：以前直接叫人去点托盘里还没有的那一项）。
    /// </summary>
    internal static string FellBackToUser(string reason) =>
        $"没能装成系统服务：{reason}。\n\n现在先只在这个账户里运行，远程协助照样能用。" +
        "以后想再装：先用设备码在网页上把这台电脑添加好，之后在屏幕右下角的托盘图标上点右键，菜单里就有「装成系统服务…」。";

    /// <summary>
    /// 托盘里「装成系统服务…」点了"是"却没装成时弹的那句（这一份照旧运行；交出去了的另有新起的那一份或协调那边说）。
    /// 没点「是」、点了「取消」或放着没点：什么都没改，可以再试（虚拟机第七轮：UAC 点"否"以后什么都不说）；别的用安装窗口说的原因。
    /// </summary>
    internal static string TraySwitchFailed(int code, int? receipt, string? message) => code == InstallerExit.Cancelled
        ? $"没有装成系统服务：{FailureReason(code, receipt, message)}。\n\n什么都没改，这台电脑照旧只在这个账户里运行，远程协助照样能用。想装的时候，可以再在托盘菜单里选「装成系统服务…」。"
        : $"没能装成系统服务（{ShortReason(message, code)}）。这台电脑照旧只在这个账户里运行。";

    internal static string SetupAddress(string text)
    {
        if (text.Length > MaxSetupChars || !AgentConfig.TryParseSetup(text, out var url, out _, out _)) return "";
        var path = new Uri(url).AbsolutePath;
        return AgentConfig.DisplayServer(url) + (path is "" or "/" ? "" : path);
    }

    internal static FirstRunOutcome Outcome(HandoverResult result, bool noService, bool payloadRequested,
        int? receipt, int? transactionOutcome, bool noTransaction)
    {
        if (result.Committed) return FirstRunOutcome.Committed;
        if (!noService || result.Code == InstallerExit.RollbackIncomplete) return FirstRunOutcome.Stuck;
        if (result.RolledBack || !payloadRequested || receipt == InstallerExit.Cancelled) return FirstRunOutcome.Resume;
        // 失败记录可能先于恢复写下，安装程序返回结果后才算恢复结束。
        bool confirmed = receipt is > InstallerExit.Ok and < InstallerExit.RollbackIncomplete
            && (transactionOutcome is > InstallerExit.Ok and < InstallerExit.RollbackIncomplete
                || (transactionOutcome is null && noTransaction));
        return confirmed ? FirstRunOutcome.Resume : FirstRunOutcome.Stuck;
    }

    internal static string Refusal(FirstRunOffer offer) => offer switch
    {
        FirstRunOffer.AlreadyConfigured or FirstRunOffer.Reset => "这台电脑已经设置过了，请按原来的方式继续。",
        FirstRunOffer.ServicePresent => "这台电脑已经装成系统服务了。",
        FirstRunOffer.NotPaired => "请先在网页上添加这台电脑。",
        FirstRunOffer.NotConsole => "装系统服务需要你坐在这台电脑前操作。",
        FirstRunOffer.NetworkDrive or FirstRunOffer.RemovableDrive or FirstRunOffer.SubstitutedDrive or FirstRunOffer.OtherDrive
            => "装系统服务要从这台电脑的硬盘打开程序。",
        FirstRunOffer.NotSingleFile or FirstRunOffer.BadSignature or FirstRunOffer.SourceChanged
            => "没能核对程序文件，请从家里的网页重新下载。",
        FirstRunOffer.Busy => "正在安装，请稍等。",
        FirstRunOffer.Disabled => "现在还不能装成系统服务。",
        _ => "没能核对安装条件，请稍后再试。",
    };
}
