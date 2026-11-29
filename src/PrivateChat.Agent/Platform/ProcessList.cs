using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace PrivateChat.Agent.Platform;

/// <summary>
/// 列这台电脑上的进程（Toolhelp 快照），看每个进程的程序路径、启动参数和账户。只用普通的 Win32：
/// 以前用 WMI（经 dynamic 调 COM），在发布出去的单文件程序里枚举结果时报"未指定的错误"（E_FAIL，2026-11-27 虚拟机上安装、卸载都因此失败）。
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("windows")] // 测试项目也编进来（net11.0，跑在 Linux 上的那部分不调它）
internal static class ProcessList
{
    internal sealed record Entry(int Pid, string Name);

    /// <summary>名字（不分大小写）以 prefix 开头的进程。</summary>
    internal static List<Entry> Named(string prefix)
    {
        var snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snapshot == -1) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            var entry = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            var list = new List<Entry>();
            for (var more = Process32FirstW(snapshot, ref entry); more; more = Process32NextW(snapshot, ref entry))
                if (entry.szExeFile.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) list.Add(new((int)entry.th32ProcessID, entry.szExeFile));
            return list;
        }
        finally { CloseHandle(snapshot); }
    }

    /// <summary>进程号、父进程号、会话、启动时间（FILETIME）和程序名。</summary>
    internal sealed record Info(int Pid, int Parent, int Session, long Created, string Name);

    /// <summary>
    /// 这台电脑上所有进程的进程号、父进程号、会话和启动时间（NtQuerySystemInformation 的 SystemProcessInformation）。
    /// 不用打开进程，所以普通用户也看得到 SYSTEM 服务进程的启动时间（OpenProcess 打不开它）。
    /// </summary>
    internal static List<Info> Snapshot()
    {
        const int SystemProcessInformation = 5;
        const int InfoLengthMismatch = unchecked((int)0xC0000004);
        var size = 1 << 20;
        while (true)
        {
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                var status = NtQuerySystemInformation(SystemProcessInformation, buffer, size, out var needed);
                if (status == InfoLengthMismatch)
                {
                    size = Math.Max(size * 2, needed + (1 << 16));
                    if (size > 64 << 20) throw new InvalidDataException("进程列表太大");
                    continue;
                }
                if (status < 0) throw new Win32Exception(RtlNtStatusToDosError(status));
                return ParseSnapshot(buffer);
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
    }

    // SYSTEM_PROCESS_INFORMATION：CreateTime 在 32；ImageName（UNICODE_STRING）在 56；之后 BasePriority、UniqueProcessId、
    // InheritedFromUniqueProcessId、HandleCount、SessionId，按指针宽度对齐。
    private static List<Info> ParseSnapshot(IntPtr buffer)
    {
        var pointer = IntPtr.Size;
        const int created = 32, image = 56;
        var priority = image + 2 * pointer;
        var pid = (priority + 4 + pointer - 1) / pointer * pointer;
        var parent = pid + pointer;
        var session = parent + pointer + 4;
        var list = new List<Info>();
        for (var entry = buffer; ; )
        {
            var length = (ushort)Marshal.ReadInt16(entry, image);
            var text = Marshal.ReadIntPtr(entry, image + pointer);
            var name = text == IntPtr.Zero ? "" : Marshal.PtrToStringUni(text, length / 2);
            list.Add(new((int)Marshal.ReadIntPtr(entry, pid), (int)Marshal.ReadIntPtr(entry, parent), Marshal.ReadInt32(entry, session),
                Marshal.ReadInt64(entry, created), name));
            var next = Marshal.ReadInt32(entry);
            if (next == 0) return list;
            entry += next;
        }
    }

    /// <summary>
    /// 一个进程的详情。进程已经退出：null。打不开（权限不够）：抛 Win32Exception。
    /// 刚退出、还有别人拿着它句柄的（停服务时服务进程和它开的进程就是这样）也打得开、账户也读得出，程序路径却读不出来（错误 31），
    /// 以前就成了"有远程协助进程的状态查不到"，卸载在停完服务等它们退出的那一下失败（2026-11-28 虚拟机第七轮）。
    /// 读完再看一次退出了没有：退出了就是 null（先看后读的话，中间退出的还会漏掉）。
    /// </summary>
    internal static (string? Image, string? CommandLine, string? OwnerSid)? Inspect(int pid)
    {
        using var process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (process.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            if (error == ERROR_INVALID_PARAMETER) return null; // 已经没了
            throw new Win32Exception(error);
        }
        var details = (ImagePath(process), CommandLine(process), Owner(process));
        return Exited(process) ? null : details;
    }

    /// <summary>已经退出（退出码不是 STILL_ACTIVE）。只要 PROCESS_QUERY_LIMITED_INFORMATION。查不出来的按还在跑算。</summary>
    private static bool Exited(SafeProcessHandle process) => GetExitCodeProcess(process, out var code) && code != STILL_ACTIVE;

    private static string? ImagePath(SafeProcessHandle process)
    {
        var buffer = new StringBuilder(1024);
        var size = buffer.Capacity;
        return QueryFullProcessImageNameW(process, 0, buffer, ref size) ? buffer.ToString(0, size) : null;
    }

    /// <summary>ProcessCommandLineInformation（Windows 8.1 起，只要 PROCESS_QUERY_LIMITED_INFORMATION）。</summary>
    private static string? CommandLine(SafeProcessHandle process)
    {
        var length = 0;
        NtQueryInformationProcess(process, ProcessCommandLineInformation, IntPtr.Zero, 0, ref length);
        if (length <= 0 || length > 1 << 20) return null;
        var buffer = Marshal.AllocHGlobal(length);
        try
        {
            if (NtQueryInformationProcess(process, ProcessCommandLineInformation, buffer, length, ref length) != 0) return null;
            var text = Marshal.PtrToStructure<UNICODE_STRING>(buffer);
            return text.Buffer == IntPtr.Zero ? "" : Marshal.PtrToStringUni(text.Buffer, text.Length / 2);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static string? Owner(SafeProcessHandle process)
    {
        if (!OpenProcessToken(process, TOKEN_QUERY, out var token)) return null;
        try
        {
            GetTokenInformation(token, TokenUser, IntPtr.Zero, 0, out var size);
            if (size <= 0) return null;
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                if (!GetTokenInformation(token, TokenUser, buffer, size, out _)) return null;
                return new SecurityIdentifier(Marshal.ReadIntPtr(buffer)).Value;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
        finally { CloseHandle(token); }
    }

    private static int _debugPrivilegeTried;

    /// <summary>
    /// 按需读取进程详情：仅在遇到拒绝访问（错误 5）或打得开句柄却读不出令牌时，才启用 SeDebugPrivilege 并重试一次。
    /// 首次安装等没有 SYSTEM 进程需要检查的场景下不会触碰 SeDebugPrivilege。
    /// </summary>
    internal static (string? Image, string? CommandLine, string? OwnerSid)? InspectWithPrivilege(int pid) =>
        InspectWithPrivilege(pid, Inspect, EnableDebugPrivilege);

    internal static (string? Image, string? CommandLine, string? OwnerSid)? InspectWithPrivilege(
        int pid,
        Func<int, (string? Image, string? CommandLine, string? OwnerSid)?> inspect,
        Func<bool> enablePrivilege)
    {
        try
        {
            var details = inspect(pid);
            if (details is { OwnerSid: null } && enablePrivilege())
                return inspect(pid);
            return details;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 5 && enablePrivilege())
        {
            return inspect(pid);
        }
    }

    /// <summary>
    /// 提权后的管理员进程按需把 SeDebugPrivilege 打开（管理员本来就有，只是没打开），好看 SYSTEM 进程的令牌。
    /// 整个进程生命周期最多尝试一次；本次确实新打开成功才返回 true。
    /// </summary>
    internal static bool EnableDebugPrivilege()
    {
        if (Interlocked.Exchange(ref _debugPrivilegeTried, 1) != 0) return false;
        try
        {
            if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out var token)) return false;
            try
            {
                if (!LookupPrivilegeValueW(null, "SeDebugPrivilege", out var luid)) return false;
                var privileges = new TOKEN_PRIVILEGES { PrivilegeCount = 1, Luid = luid, Attributes = SE_PRIVILEGE_ENABLED };
                if (!AdjustTokenPrivileges(token, false, ref privileges, 0, IntPtr.Zero, IntPtr.Zero)) return false;
                return Marshal.GetLastWin32Error() == 0;
            }
            finally { CloseHandle(token); }
        }
        catch (Exception ex)
        {
            AgentLog.Warn($"没能打开 SeDebugPrivilege：{ex.Message}");
            return false;
        }
    }

    private const uint TH32CS_SNAPPROCESS = 0x2, PROCESS_QUERY_LIMITED_INFORMATION = 0x1000, TOKEN_QUERY = 0x8, TOKEN_ADJUST_PRIVILEGES = 0x20,
        SE_PRIVILEGE_ENABLED = 0x2;
    private const int ERROR_INVALID_PARAMETER = 87, ProcessCommandLineInformation = 60, TokenUser = 1, STILL_ACTIVE = 259;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32W
    {
        public uint dwSize, cntUsage, th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID, cntThreads, th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UNICODE_STRING
    {
        public ushort Length, MaximumLength;
        public IntPtr Buffer;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct TOKEN_PRIVILEGES
    {
        public uint PrivilegeCount;
        public long Luid;
        public uint Attributes;
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern nint CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool Process32FirstW(nint snapshot, ref PROCESSENTRY32W entry);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool Process32NextW(nint snapshot, ref PROCESSENTRY32W entry);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(nint handle);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags, StringBuilder name, ref int size);
    [DllImport("ntdll.dll")] private static extern int NtQuerySystemInformation(int infoClass, IntPtr info, int length, out int returned);
    [DllImport("ntdll.dll")] private static extern int RtlNtStatusToDosError(int status);
    [DllImport("ntdll.dll")] private static extern int NtQueryInformationProcess(SafeProcessHandle process, int infoClass, IntPtr info, int length, ref int returned);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out nint token);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool OpenProcessToken(nint process, uint access, out nint token);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool GetTokenInformation(nint token, int infoClass, IntPtr info, int length, out int returned);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool LookupPrivilegeValueW(string? system, string name, out long luid);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(nint token, bool disableAll, ref TOKEN_PRIVILEGES state, int length, IntPtr previous, IntPtr returned);
    [DllImport("kernel32.dll")] private static extern nint GetCurrentProcess();
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetExitCodeProcess(SafeProcessHandle process, out int code);
}
