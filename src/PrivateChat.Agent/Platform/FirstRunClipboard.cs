using System.Runtime.InteropServices;
using System.Text;
using PrivateChat.Agent.Ui;

namespace PrivateChat.Agent.Platform;

/// <summary>
/// 设置窗口打开时看一眼剪贴板（有界：只读最多 <see cref="FirstRunRules.MaxSetupChars"/> 个字符）。
/// 剪贴板正被别的程序开着（刚复制完的那一下、clip.exe）时 OpenClipboard 会失败：隔 25 ms 再试，最多试 20 次。
/// 先拿 CF_UNICODETEXT（clip.exe 放的是 CF_TEXT / CF_OEMTEXT，Windows 会替它合成 Unicode）；拿不到再拿 CF_TEXT（配置串只有 ASCII 字符，按单字节解）。
/// </summary>
internal static class FirstRunClipboard
{
    private const uint CF_TEXT = 1, CF_UNICODETEXT = 13;

    internal static string? ReadSetup()
    {
        var opened = false;
        for (var attempt = 0; attempt < 20 && !(opened = OpenClipboard(0)); attempt++) Thread.Sleep(25);
        if (!opened)
        {
            AgentLog.Info("剪贴板一直被别的程序占着，不预先填配置串");
            return null;
        }
        try { return Read(CF_UNICODETEXT, unicode: true) ?? Read(CF_TEXT, unicode: false); }
        finally { CloseClipboard(); }
    }

    private static string? Read(uint format, bool unicode)
    {
        var data = GetClipboardData(format);
        if (data == 0) return null;
        var unit = unicode ? sizeof(char) : 1;
        var bytes = GlobalSize(data);
        if (bytes < (nuint)unit || bytes > (nuint)((FirstRunRules.MaxSetupChars + 1) * unit)) return null;
        var pointer = GlobalLock(data);
        if (pointer == 0) return null;
        try
        {
            for (int offset = 0; offset + unit <= (int)bytes; offset += unit)
            {
                if ((unicode ? Marshal.ReadInt16(pointer, offset) : Marshal.ReadByte(pointer, offset)) != 0) continue;
                if (unicode) return Marshal.PtrToStringUni(pointer, offset / sizeof(char)).Trim();
                var raw = new byte[offset];
                Marshal.Copy(pointer, raw, 0, offset);
                return Encoding.Latin1.GetString(raw).Trim();
            }
            return null;
        }
        finally { GlobalUnlock(data); }
    }

    [DllImport("user32.dll")] private static extern bool OpenClipboard(nint owner);
    [DllImport("user32.dll")] private static extern nint GetClipboardData(uint format);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("kernel32.dll")] private static extern nuint GlobalSize(nint data);
    [DllImport("kernel32.dll")] private static extern nint GlobalLock(nint data);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(nint data);
}
