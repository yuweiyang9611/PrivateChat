using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace PrivateChat.Agent.Platform;

/// <summary>连上管道的那个进程是谁：账户 SID、令牌里管理员组是不是生效的（提权的管理员、SYSTEM）。</summary>
internal readonly record struct PipeClient(string Sid, bool Administrator)
{
    public bool System => Sid == "S-1-5-18";
}

/// <summary>
/// 看管道那头是谁。模拟对方的那一小段只做三件事：ImpersonateNamedPipeClient、OpenThreadToken（按自己的身份开）、RevertToSelf，
/// 都是 P/Invoke（参数只有句柄和整数），不碰托管的东西：模拟着别人（尤其是中完整性的普通账户，Identification 级别）的时候，
/// 单文件程序第一次装一个程序集会因为读不了而失败（2026-11-27 虚拟机第四轮：提权的安装程序在 RunAsClient 里用 WindowsIdentity，
/// 第一次要用 System.Security.Claims，FileNotFoundException，没提权交设置的三条路都卡在这里）。
/// 换回自己以后，再从拿到的令牌句柄上读 SID、查管理员组。第一次用之前先把这几个 P/Invoke 都调一遍、把方法 JIT 好（<see cref="WarmUp"/>）。
/// </summary>
internal static class PipeClientIdentity
{
    private static int _warm;

    /// <summary>pipe：服务端的管道句柄（已经有人连上）。</summary>
    internal static PipeClient Read(SafeHandle pipe)
    {
        WarmUp();
        var added = false;
        pipe.DangerousAddRef(ref added);
        try
        {
            var token = Capture(pipe.DangerousGetHandle(), out var error);
            if (token == 0) throw new Win32Exception(error, "看不到连上来的进程是谁");
            try { return Describe(token); }
            finally { CloseHandle(token); }
        }
        finally { if (added) pipe.DangerousRelease(); }
    }

    /// <summary>
    /// 模拟着对方的只有这一段。失败时只记错误码（本地变量），换回自己以后再由调用的一方抛。换不回来（几乎不会）：进程不能带着别人的身份接着跑，直接结束。
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static nint Capture(nint pipe, out int error)
    {
        error = 0;
        if (ImpersonateNamedPipeClient(pipe) == 0)
        {
            error = Marshal.GetLastPInvokeError();
            return 0;
        }
        var opened = OpenThreadToken(GetCurrentThread(), TOKEN_QUERY, 1, out var token);
        var openError = opened == 0 ? Marshal.GetLastPInvokeError() : 0;
        if (RevertToSelf() == 0) Environment.FailFast("RevertToSelf failed");
        if (opened == 0)
        {
            error = openError;
            return 0;
        }
        return token;
    }

    /// <summary>已经换回自己了：从令牌上读账户、查管理员组（CheckTokenMembership 认模拟令牌，Identification 级别也行）。</summary>
    private static PipeClient Describe(nint token)
    {
        GetTokenInformation(token, TokenUser, 0, 0, out var size);
        if (size <= 0) throw new Win32Exception(Marshal.GetLastPInvokeError(), "读不到连上来的进程的账户");
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (GetTokenInformation(token, TokenUser, buffer, size, out _) == 0) throw new Win32Exception(Marshal.GetLastPInvokeError(), "读不到连上来的进程的账户");
            var sid = new SecurityIdentifier(Marshal.ReadIntPtr(buffer)).Value;
            var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            var bytes = new byte[admins.BinaryLength];
            admins.GetBinaryForm(bytes, 0);
            var administrator = CheckTokenMembership(token, bytes, out var member) != 0 && member != 0;
            return new PipeClient(sid, administrator);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    /// <summary>
    /// 第一次用之前（没在模拟任何人的时候）把上面用到的东西都备好：每个 P/Invoke 用不会出事的参数调一次（绑定 DLL、生成封送的代码），
    /// Capture、Describe 先 JIT 好，Describe 里用到的类型也先在自己的令牌上走一遍。
    /// </summary>
    internal static void WarmUp()
    {
        if (Volatile.Read(ref _warm) != 0) return;
        _ = ImpersonateNamedPipeClient(0);
        _ = Marshal.GetLastPInvokeError();
        if (OpenThreadToken(GetCurrentThread(), TOKEN_QUERY, 1, out var none) != 0) CloseHandle(none); // 没在模拟：多半是 ERROR_NO_TOKEN
        _ = RevertToSelf(); // 没在模拟时什么都不做
        RuntimeHelpers.PrepareMethod(typeof(PipeClientIdentity).GetMethod(nameof(Capture), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.MethodHandle);
        if (OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, out var own) != 0)
        {
            try { _ = Describe(own); }
            catch (Exception) { }
            finally { CloseHandle(own); }
        }
        Volatile.Write(ref _warm, 1);
    }

    private const uint TOKEN_QUERY = 0x8;
    private const int TokenUser = 1;

    // 全是可以直接传的类型（句柄、整数），不用另外封送；返回 BOOL 按 int 接
    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)] private static extern int ImpersonateNamedPipeClient(nint pipe);
    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)] private static extern int OpenThreadToken(nint thread, uint access, int openAsSelf, out nint token);
    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)] private static extern int RevertToSelf();
    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)] private static extern int OpenProcessToken(nint process, uint access, out nint token);
    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)] private static extern int GetTokenInformation(nint token, int infoClass, nint info, int length, out int returned);
    [DllImport("advapi32.dll", ExactSpelling = true, SetLastError = true)] private static extern int CheckTokenMembership(nint token, byte[] sid, out int isMember);
    [DllImport("kernel32.dll", ExactSpelling = true)] private static extern nint GetCurrentThread();
    [DllImport("kernel32.dll", ExactSpelling = true)] private static extern nint GetCurrentProcess();
    [DllImport("kernel32.dll", ExactSpelling = true)] private static extern int CloseHandle(nint handle);
}
