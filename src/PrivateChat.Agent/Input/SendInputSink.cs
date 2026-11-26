using System.Runtime.InteropServices;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent.Input;

/// <summary>
/// Win32 SendInput。普通模式以当前用户运行：管理员权限的窗口（UAC 提权的程序）收不到注入（Windows 挡的，是 v1 的已知限制）。
/// 服务模式的工作进程以 SYSTEM 运行，Windows 不再挡：由 <see cref="InputTargetFilter"/> 按同样的规矩挡。
/// </summary>
public sealed class SendInputSink : IInputSink
{
    private const int INPUT_MOUSE = 0, INPUT_KEYBOARD = 1;
    private const uint MOUSEEVENTF_MOVE = 0x0001, MOUSEEVENTF_LEFTDOWN = 0x0002, MOUSEEVENTF_LEFTUP = 0x0004,
        MOUSEEVENTF_RIGHTDOWN = 0x0008, MOUSEEVENTF_RIGHTUP = 0x0010, MOUSEEVENTF_MIDDLEDOWN = 0x0020, MOUSEEVENTF_MIDDLEUP = 0x0040,
        MOUSEEVENTF_XDOWN = 0x0080, MOUSEEVENTF_XUP = 0x0100, MOUSEEVENTF_WHEEL = 0x0800, MOUSEEVENTF_HWHEEL = 0x1000,
        MOUSEEVENTF_VIRTUALDESK = 0x4000, MOUSEEVENTF_ABSOLUTE = 0x8000;
    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001, KEYEVENTF_KEYUP = 0x0002, KEYEVENTF_UNICODE = 0x0004, KEYEVENTF_SCANCODE = 0x0008;
    private const ushort VK_RETURN = 0x0D, VK_TAB = 0x09;

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT { public int dx; public int dy; public uint mouseData; public uint dwFlags; public uint time; public IntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT { public ushort wVk; public ushort wScan; public uint dwFlags; public uint time; public IntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Explicit)]
    private struct INPUT
    {
        [FieldOffset(0)] public int type;
        [FieldOffset(8)] public MOUSEINPUT mi;
        [FieldOffset(8)] public KEYBDINPUT ki;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, INPUT[] inputs, int size);

    /// <summary>true = 系统把这几个事件都收下了（个数不够多半是这个线程不在输入桌面上）。管理员权限的窗口挡掉的（UIPI）照样返回 true。</summary>
    private static bool Send(params INPUT[] inputs) => SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>()) == inputs.Length;

    private static INPUT Mouse(uint flags, int dx = 0, int dy = 0, uint data = 0)
        => new() { type = INPUT_MOUSE, mi = new MOUSEINPUT { dx = dx, dy = dy, mouseData = data, dwFlags = flags } };

    private static INPUT Keyboard(ushort vk, ushort scan, uint flags)
        => new() { type = INPUT_KEYBOARD, ki = new KEYBDINPUT { wVk = vk, wScan = scan, dwFlags = flags } };

    public bool MouseMove(int x, int y)
    {
        // 绝对坐标按虚拟桌面 0..65535 归一化（多显示器、负坐标都覆盖）
        var v = SystemInformation.VirtualScreen;
        var nx = (int)Math.Round((x - v.X) * 65535.0 / Math.Max(1, v.Width - 1));
        var ny = (int)Math.Round((y - v.Y) * 65535.0 / Math.Max(1, v.Height - 1));
        return Send(Mouse(MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK, nx, ny));
    }

    public bool MouseButton(RemoteMouseButton button, bool down)
    {
        var input = button switch
        {
            RemoteMouseButton.Left => Mouse(down ? MOUSEEVENTF_LEFTDOWN : MOUSEEVENTF_LEFTUP),
            RemoteMouseButton.Right => Mouse(down ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_RIGHTUP),
            RemoteMouseButton.Middle => Mouse(down ? MOUSEEVENTF_MIDDLEDOWN : MOUSEEVENTF_MIDDLEUP),
            RemoteMouseButton.Back => Mouse(down ? MOUSEEVENTF_XDOWN : MOUSEEVENTF_XUP, data: 1),
            _ => Mouse(down ? MOUSEEVENTF_XDOWN : MOUSEEVENTF_XUP, data: 2),
        };
        return Send(input);
    }

    public bool Wheel(int dx, int dy)
    {
        var ok = dy == 0 || Send(Mouse(MOUSEEVENTF_WHEEL, data: unchecked((uint)dy)));
        return (dx == 0 || Send(Mouse(MOUSEEVENTF_HWHEEL, data: unchecked((uint)dx)))) && ok;
    }

    public bool Key(ushort scanCode, bool down)
    {
        var flags = KEYEVENTF_SCANCODE | (down ? 0 : KEYEVENTF_KEYUP);
        if ((scanCode & 0xFF00) == 0xE000) flags |= KEYEVENTF_EXTENDEDKEY;
        return Send(Keyboard(0, (ushort)(scanCode & 0xFF), flags));
    }

    /// <summary>文字（输入法打好的中文、手机键盘）：按 UTF-16 码元逐个发 Unicode 键；换行、制表用真实按键。</summary>
    public bool Text(string text)
    {
        var inputs = new List<INPUT>(text.Length * 2);
        foreach (var c in text)
        {
            if (c == '\r') continue;
            if (c is '\n' or '\t')
            {
                var vk = c == '\n' ? VK_RETURN : VK_TAB;
                inputs.Add(Keyboard(vk, 0, 0));
                inputs.Add(Keyboard(vk, 0, KEYEVENTF_KEYUP));
                continue;
            }
            inputs.Add(Keyboard(0, c, KEYEVENTF_UNICODE));
            inputs.Add(Keyboard(0, c, KEYEVENTF_UNICODE | KEYEVENTF_KEYUP));
        }
        return inputs.Count == 0 || Send([.. inputs]);
    }
}
