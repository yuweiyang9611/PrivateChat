using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent.Session;

// 这个文件不碰 Windows（测试项目把它直接编进去）。

/// <summary>
/// 看一眼这台电脑现在的样子（desktop-watch 线程每 50 ms 一次，见 <see cref="DesktopWatch"/>）。
/// Name：输入桌面的名字（打不开时 null）；Locked：自己会话的锁屏标志（问不到 null）；OwnSessionIsConsole：控制台就是工作进程所在的会话；
/// ConnectActive：自己会话的连接状态是 Active（问不到 null）；LoggedOn：自己会话里有人登录；ConsentForeground：平常桌面上前台的是 consent.exe
/// （PromptOnSecureDesktop=0 时 UAC 提示在平常桌面上）。
/// ActiveConsole、ConnectState 是原始值，"控制台换了会话"那条规则用（<see cref="ConsoleOwnership"/>）。
/// </summary>
public sealed record DesktopSnapshot(string? Name, bool? Locked, bool OwnSessionIsConsole, bool? ConnectActive, bool LoggedOn, bool ConsentForeground)
{
    /// <summary>
    /// 输入桌面是 Winlogon 时，最上面那个看得见的窗口是本会话里系统的 consent.exe 的（以 SYSTEM 跑、在 System32 下）：
    /// 屏幕上显示的确实是 UAC 提示（只有进程在跑不算）。只有这样才走短的确认时间。
    /// </summary>
    public bool ConsentRunning { get; init; }

    /// <summary>输入桌面是 Winlogon 时最上面那个看得见的窗口（0 = 不知道）：换了就算换了一个界面，重新确认。</summary>
    public nint TopWindow { get; init; }

    /// <summary>现在的控制台会话号（0xFFFFFFFF = 正在切换）。</summary>
    public uint ActiveConsole { get; init; }

    /// <summary>自己会话的连接状态（WTS_CONNECTSTATE_CLASS：0 Active、1 Connected……；问不到 -1）。</summary>
    public int ConnectState { get; init; }

    /// <summary>平常的桌面、没锁屏、有人登录、控制台就是自己的会话。</summary>
    public static DesktopSnapshot Normal(uint ownSession)
        => new(DesktopPolicy.DefaultDesktop, false, true, true, true, false) { ActiveConsole = ownSession, ConnectState = 0 };
}

/// <summary>
/// 服务开始一次远程时定下的：这次远程在锁屏、UAC 上最多能到哪一步（经管道交给工作进程，<see cref="DesktopPolicy.Decide"/> 用）。
/// ServerLevel：服务器上这台电脑的设置（会话开始时的快照，整数；老服务器不给 = null）；LocalCeiling：本机的上限；
/// AllowUac：电脑前的人同意时勾了"也允许处理管理员确认"；CanSendSas：服务能替远程按 Ctrl+Alt+Del；
/// Cap：这个版本做到了哪一步；CapOperate：这个版本在安全桌面上能不能操作（不能的话只能看）。
/// </summary>
public sealed record SecureDesktopGrant(int? ServerLevel, SecureDesktopLevel LocalCeiling, bool AllowUac, bool CanSendSas, SecureDesktopLevel Cap, bool CapOperate)
{
    /// <summary>什么都不给：只有平常的桌面（和 0.8.13 一样）。</summary>
    public static readonly SecureDesktopGrant None = new((int)SecureDesktopLevel.None, SecureDesktopLevel.None, false, false, SecureDesktopLevel.None, false);

    /// <summary>这个版本做到了哪一步：UAC、Ctrl+Alt+Del 界面上能看能操作，锁屏（只限 PIN、免同意）也能。</summary>
    public const SecureDesktopLevel VersionCap = SecureDesktopLevel.LockScreen;

    public static SecureDesktopGrant ForSession(AgentSessionRequest request, SecureDesktopLevel ceiling)
        => new(request.SecureDesktopLevel, ceiling, request.AllowUac, false, VersionCap, true);

    // 旧服务器没有发上限。与别的应答合并时保留这个原因，权限仍按最低档算。
    public static int? LowerServerLevel(int? current, int? incoming) =>
        current.HasValue && incoming.HasValue ? (int)SecureDesktopRules.FromServer(Math.Min(current.Value, incoming.Value)) : null;

    public SecureDesktopGrant Restrict(SecureDesktopGrant limit) => this with
    {
        ServerLevel = LowerServerLevel(ServerLevel, limit.ServerLevel),
        LocalCeiling = (SecureDesktopLevel)Math.Min((int)LocalCeiling, (int)limit.LocalCeiling),
        AllowUac = AllowUac && limit.AllowUac,
    };

    public bool EndsWhenChangedTo(SecureDesktopGrant next, AgentSessionRequest request)
        => SecureDesktopRules.EndsOnLowering(SecureDesktopRules.Reachable(request.Mode, request.Consent, AllowUac, Effective),
            SecureDesktopRules.Reachable(request.Mode, request.Consent, next.AllowUac, next.Effective));

    /// <summary>实际用的级别（三样里最低的）。不经管道传。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public SecureDesktopLevel Effective => SecureDesktopRules.Effective(ServerLevel, LocalCeiling, Cap);
}

/// <summary>
/// 远程时截屏、注入线程能不能跟着输入桌面切过去（docs/DESIGN.md"远程协助：UAC、锁屏"）。纯函数，单元测试覆盖。
/// 原则：拿不准就不跟——线程留在平常桌面上，Windows 自己就不让它截、不让它点安全桌面，这里的规则写错了也漏不出去（"关着失效"）。
/// 能不能看、能不能操作的规矩在 <see cref="SecureDesktopRules"/>（服务器也用）；这里多认出现在是哪种界面，再加上这个版本的限制。
/// </summary>
public static class DesktopPolicy
{
    public const string DefaultDesktop = "Default";
    public const string WinlogonDesktop = "Winlogon";
    public const string ScreenSaverDesktop = "Screen-saver";

    /// <summary>
    /// 认出现在是哪一种界面，拿不准的一律 Unknown：
    /// - 没人登录：SignIn；控制台不是自己的会话、自己的会话不是 Active（断开了、问不到）：Unknown。
    /// - 锁屏标志说锁着：LockScreen（Windows 11 锁屏时输入桌面有时还叫 Default）。
    /// - Default：问不到锁屏标志时 Unknown（可能是锁屏的幕布）；前台是 consent.exe 时 SecurePrompt；否则 Normal。
    /// - Winlogon：确定没锁时 SecurePrompt，否则 Unknown（可能是锁屏的密码框）。Screen-saver：确定没锁时 LockScreen，否则 Unknown。
    /// - 打不开输入桌面、名字没见过：Unknown。
    /// </summary>
    public static RemoteDesktopKind Classify(DesktopSnapshot s)
    {
        if (!s.LoggedOn) return RemoteDesktopKind.SignIn;
        if (!s.OwnSessionIsConsole || s.ConnectActive != true) return RemoteDesktopKind.Unknown;
        // 先认桌面名字：只有这三个见过的（锁屏标志说锁着、桌面却是别的名字的，不当锁屏）
        var name = s.Name;
        if (name is null || !(Is(name, DefaultDesktop) || Is(name, WinlogonDesktop) || Is(name, ScreenSaverDesktop))) return RemoteDesktopKind.Unknown;
        if (s.Locked == true) return RemoteDesktopKind.LockScreen;
        if (Is(name, DefaultDesktop))
            return s.Locked is null ? RemoteDesktopKind.Unknown : s.ConsentForeground ? RemoteDesktopKind.SecurePrompt : RemoteDesktopKind.Normal;
        if (Is(name, WinlogonDesktop)) return s.Locked == false ? RemoteDesktopKind.SecurePrompt : RemoteDesktopKind.Unknown;
        if (Is(name, ScreenSaverDesktop)) return s.Locked == false ? RemoteDesktopKind.LockScreen : RemoteDesktopKind.Unknown;
        return RemoteDesktopKind.Unknown;
    }

    /// <summary>认不出来（<see cref="Classify"/> 给 Unknown）是因为什么（写日志用，同一个原因只写一次）；不是 Unknown 时 null。</summary>
    public static string? UnknownCause(DesktopSnapshot s)
    {
        if (Classify(s) != RemoteDesktopKind.Unknown) return null;
        if (!s.OwnSessionIsConsole) return "控制台不是工作进程所在的会话";
        // 单独问到了连接状态（ConnectState）：是 WTSSessionInfoEx 这一种查询出的错（见 SystemSnapshot）
        if (s.ConnectActive is null)
            return s.ConnectState >= 0 ? $"问不到会话的锁屏标志和连接状态（WTSSessionInfoEx），单独问到的连接状态是 {s.ConnectState}" : "问不到会话的连接状态";
        if (s.ConnectActive == false) return "会话不是 Active（断开了）";
        if (s.Name is null) return "打不开输入桌面";
        if (s.Locked is null) return $"问不到锁屏标志（输入桌面 {s.Name}）";
        return $"没见过的输入桌面 {s.Name}";
    }

    /// <summary>这次远程在这种界面上能不能看、能不能操作：按 <see cref="SecureDesktopRules.Decide"/>，再加上这个版本在安全桌面上能不能操作。</summary>
    public static DesktopAccess Decide(RemoteDesktopKind kind, RemoteSessionMode mode, RemoteConsentType consent, SecureDesktopGrant grant)
    {
        var access = SecureDesktopRules.Decide(kind, mode, consent, grant.Effective, grant.AllowUac);
        return kind != RemoteDesktopKind.Normal && !grant.CapOperate ? access with { Operate = false } : access;
    }

    /// <summary>看不了的时候为什么（见 <see cref="SecureDesktopRules.Reason"/>）。</summary>
    public static RemoteDesktopReason Reason(RemoteDesktopKind kind, RemoteSessionMode mode, RemoteConsentType consent, SecureDesktopGrant grant)
        => SecureDesktopRules.Reason(kind, mode, consent, grant.ServerLevel, grant.LocalCeiling, grant.Cap, grant.AllowUac);

    private static bool Is(string name, string desktop) => string.Equals(name, desktop, StringComparison.OrdinalIgnoreCase);
}
