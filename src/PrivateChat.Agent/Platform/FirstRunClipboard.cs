using System.Runtime.InteropServices;
using PrivateChat.Agent.Ui;

namespace PrivateChat.Agent.Platform;

internal static class FirstRunClipboard
{
    internal static string? ReadSetup()
    {
        const uint unicodeText = 13;
        if (!OpenClipboard(0)) return null;
        try
        {
            var data = GetClipboardData(unicodeText);
            var bytes = data == 0 ? 0 : GlobalSize(data);
            if (bytes < sizeof(char) || bytes > (FirstRunRules.MaxSetupChars + 1) * sizeof(char)) return null;
            var pointer = GlobalLock(data);
            if (pointer == 0) return null;
            try
            {
                for (int offset = 0; offset + sizeof(char) <= (int)bytes; offset += sizeof(char))
                {
                    if (Marshal.ReadInt16(pointer, offset) != 0) continue;
                    return Marshal.PtrToStringUni(pointer, offset / sizeof(char)).Trim();
                }
                return null;
            }
            finally { GlobalUnlock(data); }
        }
        finally { CloseClipboard(); }
    }

    [DllImport("user32.dll")] private static extern bool OpenClipboard(nint owner);
    [DllImport("user32.dll")] private static extern nint GetClipboardData(uint format);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("kernel32.dll")] private static extern nuint GlobalSize(nint data);
    [DllImport("kernel32.dll")] private static extern nint GlobalLock(nint data);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(nint data);
}
