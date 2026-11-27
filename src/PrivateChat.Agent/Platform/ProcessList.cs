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

    /// <summary>一个进程的详情。进程已经退出：null。打不开（权限不够）：抛 Win32Exception。</summary>
    internal static (string? Image, string? CommandLine, string? OwnerSid)? Inspect(int pid)
    {
        using var process = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (process.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            if (error == ERROR_INVALID_PARAMETER) return null; // 已经没了
            throw new Win32Exception(error);
        }
        return (ImagePath(process), CommandLine(process), Owner(process));
    }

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

    /// <summary>
    /// 提权后的管理员进程把 SeDebugPrivilege 打开（管理员本来就有，只是没打开），好看 SYSTEM 进程的令牌。没有这项特权就算了。
    /// </summary>
    internal static void EnableDebugPrivilege()
    {
        try
        {
            if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out var token)) return;
            try
            {
                if (!LookupPrivilegeValueW(null, "SeDebugPrivilege", out var luid)) return;
                var privileges = new TOKEN_PRIVILEGES { PrivilegeCount = 1, Luid = luid, Attributes = SE_PRIVILEGE_ENABLED };
                AdjustTokenPrivileges(token, false, ref privileges, 0, IntPtr.Zero, IntPtr.Zero);
            }
            finally { CloseHandle(token); }
        }
        catch (Exception ex) { AgentLog.Warn($"没能打开 SeDebugPrivilege：{ex.Message}"); }
    }

    private const uint TH32CS_SNAPPROCESS = 0x2, PROCESS_QUERY_LIMITED_INFORMATION = 0x1000, TOKEN_QUERY = 0x8, TOKEN_ADJUST_PRIVILEGES = 0x20,
        SE_PRIVILEGE_ENABLED = 0x2;
    private const int ERROR_INVALID_PARAMETER = 87, ProcessCommandLineInformation = 60, TokenUser = 1;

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
    [DllImport("ntdll.dll")] private static extern int NtQueryInformationProcess(SafeProcessHandle process, int infoClass, IntPtr info, int length, ref int returned);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out nint token);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool OpenProcessToken(nint process, uint access, out nint token);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool GetTokenInformation(nint token, int infoClass, IntPtr info, int length, out int returned);
    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool LookupPrivilegeValueW(string? system, string name, out long luid);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(nint token, bool disableAll, ref TOKEN_PRIVILEGES state, int length, IntPtr previous, IntPtr returned);
    [DllImport("kernel32.dll")] private static extern nint GetCurrentProcess();
}
