namespace PrivateChat.Contracts.Remote;

/// <summary>
/// 锁屏、管理员确认（UAC）时这台电脑允许远程到哪一步（docs/DESIGN.md"远程协助：UAC、锁屏"）。一级比一级多：
/// None 只有平常的桌面；UacWhenAsked 电脑前的人同意时勾了"也允许处理管理员确认"才行；UacAlways PIN、免同意名单里的家人不用问也能处理；
/// LockScreen 再加上锁屏（只限 PIN、免同意）。经 SignalR 时按整数传（老的一方不认识新值也不会丢掉整条消息）。
/// </summary>
public enum SecureDesktopLevel { None = 0, UacWhenAsked = 1, UacAlways = 2, LockScreen = 3 }

/// <summary>这次远程在某种界面上能不能看、能不能操作。</summary>
public readonly record struct DesktopAccess(bool See, bool Operate)
{
    public static readonly DesktopAccess None = new(false, false);
}

/// <summary>
/// 被控端和服务器共用的规则（纯函数，单元测试覆盖）。原则：拿不准就不给。
/// - 平常的桌面：能看；控制模式能操作。
/// - UAC / Ctrl+Alt+Del：电脑前的人点"同意"的那种（Prompt）要是控制模式、勾了"也允许处理管理员确认"、而且级别 ≥ UacWhenAsked；
///   PIN、免同意名单（Unattended / Trusted）要级别 ≥ UacAlways（只看模式能看，控制模式还能操作）。
/// - 锁屏：只给 PIN、免同意名单，级别 ≥ LockScreen。
/// - 没人登录的登录界面、认不出来的：都不给。
/// 用的级别是三样里最低的（<see cref="Effective"/>）：服务器给这次远程的上限、本机的上限、这个版本做到了哪一步。
/// </summary>
public static class SecureDesktopRules
{
    /// <summary>只认有效的 DWORD。缺失、类型不对或越界都按关闭处理。</summary>
    public static SecureDesktopLevel FromRegistry(object? value) =>
        value is int level and >= 0 and <= 3 ? (SecureDesktopLevel)level : SecureDesktopLevel.None;

    public static bool NeedsInstallDefault(bool recorded, bool valueExists) => !recorded && !valueExists;

    /// <summary>服务器给的整数 → 级别（夹到 0..3；没给的、负数都是 None）。</summary>
    public static SecureDesktopLevel FromServer(int? level) => level switch
    {
        null or <= 0 => SecureDesktopLevel.None,
        >= (int)SecureDesktopLevel.LockScreen => SecureDesktopLevel.LockScreen,
        var l => (SecureDesktopLevel)l,
    };

    /// <summary>实际用的级别：服务器的设置、本机的上限、这个版本做到的那一步，取最低的（服务器没给 = None）。</summary>
    public static SecureDesktopLevel Effective(int? serverLevel, SecureDesktopLevel localCeiling, SecureDesktopLevel cap)
        => (SecureDesktopLevel)Math.Min((int)FromServer(serverLevel), Math.Min((int)localCeiling, (int)cap));

    private static bool Unattended(RemoteConsentType consent) => consent is RemoteConsentType.Unattended or RemoteConsentType.Trusted;
    /// <summary>认得的同意方式：老服务器、坏服务器发来没定义的数字一律当作什么都不给（不当成"点同意"那一种）。</summary>
    private static bool Known(RemoteConsentType consent) => consent is RemoteConsentType.Prompt || Unattended(consent);

    /// <summary>这种界面、这种远程至少要到哪一级才能看（平常的桌面是 None；登录界面、认不出来的是 null：哪一级都不行）。</summary>
    public static SecureDesktopLevel? Required(RemoteDesktopKind kind, RemoteConsentType consent) => !Known(consent) ? null : kind switch
    {
        RemoteDesktopKind.Normal => SecureDesktopLevel.None,
        RemoteDesktopKind.SecurePrompt => Unattended(consent) ? SecureDesktopLevel.UacAlways : SecureDesktopLevel.UacWhenAsked,
        RemoteDesktopKind.LockScreen => SecureDesktopLevel.LockScreen,
        _ => null,
    };

    /// <summary>这次远程在这种界面上能不能看、能不能操作。level：实际用的级别（<see cref="Effective"/>）；allowUac：同意窗口里勾了"也允许处理管理员确认"。</summary>
    public static DesktopAccess Decide(RemoteDesktopKind kind, RemoteSessionMode mode, RemoteConsentType consent, SecureDesktopLevel level, bool allowUac)
    {
        var control = mode == RemoteSessionMode.Control;
        var allowed = kind switch
        {
            RemoteDesktopKind.Normal => true,
            RemoteDesktopKind.SecurePrompt => consent switch
            {
                RemoteConsentType.Unattended or RemoteConsentType.Trusted => level >= SecureDesktopLevel.UacAlways,
                RemoteConsentType.Prompt => control && allowUac && level >= SecureDesktopLevel.UacWhenAsked,
                _ => false,
            },
            RemoteDesktopKind.LockScreen => Unattended(consent) && level >= SecureDesktopLevel.LockScreen,
            _ => false,
        };
        return allowed ? new DesktopAccess(true, control) : DesktopAccess.None;
    }

    /// <summary>
    /// 看不了的时候为什么（能看时是 None）。先看界面本身（登录界面、认不出来），再看版本上限（不够就是 NotYet，不管本机、服务器怎么设），
    /// 再看这种远程本来就到不了的（锁屏不给点同意的那种；只看模式点同意的不给 UAC），然后本机上限、服务器设置，最后是有没有勾选。
    /// </summary>
    public static RemoteDesktopReason Reason(RemoteDesktopKind kind, RemoteSessionMode mode, RemoteConsentType consent,
        int? serverLevel, SecureDesktopLevel localCeiling, SecureDesktopLevel cap, bool allowUac)
    {
        if (Decide(kind, mode, consent, Effective(serverLevel, localCeiling, cap), allowUac).See) return RemoteDesktopReason.None;
        if (kind == RemoteDesktopKind.SignIn) return RemoteDesktopReason.SignIn;
        if (Required(kind, consent) is not { } need) return RemoteDesktopReason.Unknown;
        if (cap < need || serverLevel is null) return RemoteDesktopReason.NotYet;
        var unattended = Unattended(consent);
        if (kind == RemoteDesktopKind.LockScreen && !unattended) return RemoteDesktopReason.LockNeedsPin;
        // 只看模式、电脑前的人点同意的：哪一级都不给 UAC（没有可勾的），用默认的提示
        if (kind == RemoteDesktopKind.SecurePrompt && !unattended && mode != RemoteSessionMode.Control) return RemoteDesktopReason.None;
        if (localCeiling < need)
            return kind == RemoteDesktopKind.SecurePrompt && unattended && localCeiling >= SecureDesktopLevel.UacWhenAsked
                ? RemoteDesktopReason.UnattendedUacOff : RemoteDesktopReason.LocalOff;
        if (FromServer(serverLevel) < need) return RemoteDesktopReason.ServerOff;
        if (kind == RemoteDesktopKind.SecurePrompt && !unattended && !allowUac) return RemoteDesktopReason.NeedsUacConsent;
        return RemoteDesktopReason.Unknown;
    }

    private static readonly RemoteDesktopKind[] Followable = [RemoteDesktopKind.Normal, RemoteDesktopKind.SecurePrompt, RemoteDesktopKind.LockScreen];

    /// <summary>这次远程在这一级上能到哪些界面（能看就算）。</summary>
    public static IReadOnlySet<RemoteDesktopKind> Reachable(RemoteSessionMode mode, RemoteConsentType consent, bool allowUac, SecureDesktopLevel level)
        => Followable.Where(kind => Decide(kind, mode, consent, level, allowUac).See).ToHashSet();

    /// <summary>级别改了以后，这次远程能到的界面少了：要结束它（只是没变、变多了不结束）。</summary>
    public static bool EndsOnLowering(IReadOnlySet<RemoteDesktopKind> before, IReadOnlySet<RemoteDesktopKind> after) => !after.IsSupersetOf(before);

    public static bool EndsOnLowering(RemoteSessionMode mode, RemoteConsentType consent, bool allowUac, SecureDesktopLevel before, SecureDesktopLevel after)
        => EndsOnLowering(Reachable(mode, consent, allowUac, before), Reachable(mode, consent, allowUac, after));
}
