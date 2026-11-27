using System.Runtime.InteropServices;

namespace PrivateChat.Agent.Platform;

/// <summary>
/// 写 Windows 应用程序事件日志（来源 PrivateChatAgent，服务启动时登记，见 ServiceFixups）。来源还没登记（新装、升级后第一次启动之前）时
/// RegisterEventSource 照样成功，事件记在应用程序日志里，事件查看器说"找不到来源的描述"，下面附着这段文字，所以照样看得到。
/// 事件编号一律 0：登记的消息文件是 .NET 的 EventLogMessages.dll，每个编号都是"%1"。
/// </summary>
internal static class EventLogWriter
{
    public const ushort Error = 1, Warning = 2, Information = 4;

    public static void Write(string message, ushort type = Information)
    {
        if (message.Length > 30_000) message = message[..30_000]; // ReportEvent 每段文字最长 31839 个字符
        var source = RegisterEventSourceW(null, "PrivateChatAgent");
        try
        {
            if (source == 0 || !ReportEventW(source, type, 0, 0, 0, 1, 0, [message], 0))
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
