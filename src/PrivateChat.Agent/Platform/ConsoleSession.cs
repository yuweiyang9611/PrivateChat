using System.Runtime.InteropServices;

namespace PrivateChat.Agent.Platform;

/// <summary>
/// 物理控制台会话（坐在电脑前的人用的那个 Windows 会话；不是远程桌面会话）。服务在会话 0 里，要靠这里找到人在哪个会话、锁没锁屏。
/// WTSGetActiveConsoleSessionId 在快速切换用户、注销的一瞬间会是 0xFFFFFFFF（<see cref="None"/>）：当"暂时不知道"，别当成没人。
/// </summary>
internal static class ConsoleSession
{
    public const uint None = 0xFFFFFFFF;

    public enum LockState { Unknown, Locked, Unlocked }

    /// <summary>
    /// 一个会话的锁屏标志、连接状态（WTS_CONNECTSTATE_CLASS：0 Active、1 Connected……；问不到 -1）、登录时间（问不到 null）。
    /// </summary>
    public readonly record struct SessionInfo(LockState Lock, int ConnectState, DateTime? LogonTime)
    {
        public static readonly SessionInfo Unknown = new(LockState.Unknown, -1, null);
    }

    public static uint ActiveId() => Native.WTSGetActiveConsoleSessionId();

    /// <summary>
    /// 这个会话里登录的那个人的 SID：没人登录 ""；一时查不到 null。
    /// 服务（完整的 SYSTEM）用 WTSQueryUserToken 拿那个人的令牌；没有 SeTcbPrivilege 的进程（去特权的工作进程、开发模式）拿不到令牌（1314），
    /// 改按会话里登录的用户名查 SID（只要读权限）。以前工作进程在这里一律得到 ""，装服务时记下了归属账户的电脑上，
    /// 工作进程每次都会把电脑前的人当成"别的账户"去问、问不出来就结束远程。
    /// </summary>
    internal static string? UserSid(uint session)
    {
        if (session == None) return "";
        try
        {
            using var identity = SessionLauncher.UserIdentity(session);
            return identity.User?.Value ?? "";
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1008) { return null; } // ERROR_NO_TOKEN：没人登录
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode is 1314 or 5) { return SidByName(session); }
        catch (System.ComponentModel.Win32Exception) { return ""; }
    }

    private static string? SidByName(uint session)
    {
        if (UserName(session) is not { } name) return "";
        try { return ((System.Security.Principal.SecurityIdentifier)new System.Security.Principal.NTAccount(name).Translate(typeof(System.Security.Principal.SecurityIdentifier))).Value; }
        catch (Exception ex) when (ex is System.Security.Principal.IdentityNotMappedException or System.ComponentModel.Win32Exception or SystemException) { return null; }
    }

    public static uint CurrentProcessSession() => Native.ProcessIdToSessionId((uint)Environment.ProcessId, out var session) ? session : None;

    /// <summary>
    /// 这个会话锁没锁屏（WTSSessionInfoEx 的 SessionFlags；Windows 10 起 0 = 锁着、1 = 没锁）。
    /// Windows 11 锁屏时输入桌面的名字有时还是 "Default"，要靠这个才看得出来。问不到时 Unknown。
    /// </summary>
    public static LockState Lock(uint sessionId) => Info(sessionId).Lock;

    /// <summary>
    /// 一次 WTSQuerySessionInformation(WTSSessionInfoEx) 问到锁屏标志、连接状态、登录时间（desktop-watch 每 50 ms 问一次，所以只问一次）。
    /// </summary>
    public static SessionInfo Info(uint sessionId)
    {
        if (!Native.WTSQuerySessionInformationW(IntPtr.Zero, sessionId, Native.WTSSessionInfoEx, out var buffer, out var bytes) || buffer == 0) return SessionInfo.Unknown;
        try
        {
            // WTSINFOEXW：Level（DWORD），8 字节处起 WTSINFOEX_LEVEL1_W：SessionId、SessionState（12）、SessionFlags（16）、
            // 三个名字（WCHAR[33]、[21]、[18]），对齐到 8 字节后是 LogonTime（168，FILETIME）
            if (Marshal.ReadInt32(buffer) != 1) return SessionInfo.Unknown;
            var state = Marshal.ReadInt32(buffer, 12);
            var flags = Marshal.ReadInt32(buffer, 16) switch
            {
                Native.WTS_SESSIONSTATE_LOCK => LockState.Locked,
                Native.WTS_SESSIONSTATE_UNLOCK => LockState.Unlocked,
                _ => LockState.Unknown,
            };
            DateTime? logon = null;
            if (bytes >= Native.LogonTimeOffset + 8 && Marshal.ReadInt64(buffer, Native.LogonTimeOffset) is > 0 and var fileTime)
            {
                try { logon = DateTime.FromFileTimeUtc(fileTime); }
                catch (ArgumentOutOfRangeException) { }
            }
            return new SessionInfo(flags, state, logon);
        }
        finally
        {
            Native.WTSFreeMemory(buffer);
        }
    }

    /// <summary>这个会话里登录的用户（"DOMAIN\user"）；没人登录（登录界面）时 null。</summary>
    public static string? UserName(uint sessionId)
    {
        var user = QueryString(sessionId, Native.WTSUserName);
        if (string.IsNullOrEmpty(user)) return null;
        var domain = QueryString(sessionId, Native.WTSDomainName);
        return string.IsNullOrEmpty(domain) ? user : $@"{domain}\{user}";
    }

    /// <summary>会话的连接状态（WTS_CONNECTSTATE_CLASS：0 Active、1 Connected、4 Disconnected……）；问不到时 -1。</summary>
    public static int ConnectState(uint sessionId)
    {
        if (!Native.WTSQuerySessionInformationW(IntPtr.Zero, sessionId, Native.WTSConnectState, out var buffer, out _) || buffer == 0) return -1;
        try
        {
            return Marshal.ReadInt32(buffer);
        }
        finally
        {
            Native.WTSFreeMemory(buffer);
        }
    }

    private static string? QueryString(uint sessionId, int infoClass)
    {
        if (!Native.WTSQuerySessionInformationW(IntPtr.Zero, sessionId, infoClass, out var buffer, out _) || buffer == 0) return null;
        try
        {
            return Marshal.PtrToStringUni(buffer);
        }
        finally
        {
            Native.WTSFreeMemory(buffer);
        }
    }

    private static class Native
    {
        public const int WTSUserName = 5;
        public const int WTSDomainName = 7;
        public const int WTSConnectState = 8;
        public const int WTSSessionInfoEx = 25;
        public const int WTS_SESSIONSTATE_LOCK = 0;
        public const int WTS_SESSIONSTATE_UNLOCK = 1;
        public const int LogonTimeOffset = 168;

        [DllImport("kernel32.dll")] public static extern uint WTSGetActiveConsoleSessionId();
        [DllImport("kernel32.dll")] public static extern bool ProcessIdToSessionId(uint processId, out uint sessionId);
        [DllImport("wtsapi32.dll", SetLastError = true)] public static extern bool WTSQuerySessionInformationW(IntPtr server, uint sessionId, int infoClass, out IntPtr buffer, out int bytes);
        [DllImport("wtsapi32.dll")] public static extern void WTSFreeMemory(IntPtr memory);
    }
}
