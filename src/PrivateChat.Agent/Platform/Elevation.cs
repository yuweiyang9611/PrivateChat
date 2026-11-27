using System.Runtime.InteropServices;
using System.Security.Principal;
using PrivateChat.Agent.Ui;

namespace PrivateChat.Agent.Platform;

/// <summary>
/// 这个进程是以什么身份跑的（普通用户 / 没提权的管理员 / 提权后的管理员、SYSTEM）。只用 Win32，从不抛：
/// 以前是 WindowsIdentity.GetCurrent(TokenAccessLevels.Query) + WindowsPrincipal.IsInRole，IsInRole 要复制令牌（TOKEN_DUPLICATE），
/// 只要了查询权限的令牌复制不了，普通账户、没提权的管理员上一律"拒绝访问"（2026-11-27 虚拟机：按用户运行的托盘起不来、首次运行窗口不出）。
/// CheckTokenMembership 传 NULL 时 Windows 自己用这个线程（进程）的令牌，不用我们开令牌。
/// </summary>
internal static class Elevation
{
    private const string Administrators = "S-1-5-32-544";
    private static int _failureLogged;

    /// <summary>
    /// 现在的身份。查不出来时按"提权的管理员"算并记一次日志：这样正在被远程时不提供装成服务（CanOffer），首次运行窗口只少一句提示，
    /// 不会因为查不出来让谁多拿到什么，也不会让被控端起不来。
    /// </summary>
    internal static ElevationKind Current()
    {
        try
        {
            if (IsAdministrator() is not { } admin) return Unknown("查不到是不是管理员");
            if (admin) return ElevationKind.Full;
            return ElevationType() == TokenElevationTypeLimited ? ElevationKind.Limited : ElevationKind.Standard;
        }
        catch (Exception ex) { return Unknown(ex.Message); }
    }

    /// <summary>这个进程的令牌里 Administrators 组是生效的（提权后的管理员、关了 UAC 的管理员、SYSTEM）。查不出来是 null。</summary>
    internal static bool? IsAdministrator()
    {
        var sid = new SecurityIdentifier(Administrators);
        var bytes = new byte[sid.BinaryLength];
        sid.GetBinaryForm(bytes, 0);
        return CheckTokenMembership(IntPtr.Zero, bytes, out var member) ? member : null;
    }

    /// <summary>提权后的管理员或 SYSTEM（查不出来算不是）。</summary>
    internal static bool IsElevatedAdministratorOrSystem()
    {
        try
        {
            if (IsAdministrator() == true) return true;
            using var self = WindowsIdentity.GetCurrent();
            return self.IsSystem;
        }
        catch (Exception ex)
        {
            AgentLog.Warn($"查不到这个进程是不是管理员：{ex.Message}");
            return false;
        }
    }

    private const int TokenElevationTypeInfo = 18, TokenElevationTypeLimited = 3;

    private static int ElevationType()
    {
        if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, out var token)) return 0;
        try { return GetTokenInformation(token, TokenElevationTypeInfo, out int type, sizeof(int), out _) ? type : 0; }
        finally { CloseHandle(token); }
    }

    private static ElevationKind Unknown(string reason)
    {
        if (Interlocked.Exchange(ref _failureLogged, 1) == 0) AgentLog.Warn($"查不到这个进程有没有提权（{reason}），按提权的管理员处理：正在被远程时不提供装成系统服务");
        return ElevationKind.Full;
    }

    private const uint TOKEN_QUERY = 0x8;
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool CheckTokenMembership(IntPtr token, byte[] sid, out bool isMember);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool OpenProcessToken(nint process, uint access, out nint token);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(nint token, int informationClass, out int information, int length, out int returnedLength);
    [DllImport("kernel32.dll")] private static extern nint GetCurrentProcess();
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(nint handle);
}
