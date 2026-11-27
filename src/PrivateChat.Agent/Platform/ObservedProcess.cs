using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PrivateChat.Agent.Platform;

// 只观察另一个账户的进程。句柄绑住这一次启动，进程号复用也不会认错。
internal sealed class ObservedProcess : IDisposable
{
    private readonly SafeProcessHandle _handle;
    internal ObservedProcess(int pid)
    {
        _handle = OpenProcess(0x100000 | 0x1000, false, pid); // SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION
        if (_handle.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    internal bool HasExited => WaitForSingleObject(_handle, 0) switch
    {
        0 => true, 258 => false, _ => throw new Win32Exception(Marshal.GetLastWin32Error()),
    };

    internal long Created => GetProcessTimes(_handle, out var created, out _, out _, out _) ? created
        : throw new Win32Exception(Marshal.GetLastWin32Error());

    public void Dispose() => _handle.Dispose();
    [DllImport("kernel32.dll", SetLastError = true)] private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetProcessTimes(SafeProcessHandle process, out long created, out long exited, out long kernel, out long user);
}
