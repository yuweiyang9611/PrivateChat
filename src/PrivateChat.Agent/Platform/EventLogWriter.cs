using System.Runtime.InteropServices;

namespace PrivateChat.Agent.Platform;

internal static class EventLogWriter
{
    public static void Write(string message)
    {
        var source = RegisterEventSourceW(null, "PrivateChatAgent");
        try
        {
            if (source == 0 || !ReportEventW(source, 4, 0, 0, 0, 1, 0, [message], 0))
                AgentLog.Warn($"写事件日志失败（{Marshal.GetLastWin32Error()}）：{message}");
        }
        finally { if (source != 0) DeregisterEventSource(source); }
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern nint RegisterEventSourceW(string? server, string source);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool ReportEventW(nint source, ushort type, ushort category, uint id, nint sid, ushort count,
        uint size, [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPWStr)] string[] strings, nint data);
    [DllImport("advapi32.dll")] private static extern bool DeregisterEventSource(nint source);
}
