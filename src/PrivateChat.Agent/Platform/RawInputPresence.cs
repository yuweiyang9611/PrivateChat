using System.Runtime.InteropServices;
using PrivateChat.Agent.Session;

namespace PrivateChat.Agent.Platform;

/// <summary>
/// 真电脑上看电脑前的人有没有动真的键盘鼠标（服务模式的工作进程里）：单独一个线程 remote-presence，建一个只收消息的窗口，
/// 用原始输入（RegisterRawInputDevices，键盘、鼠标，RIDEV_INPUTSINK：不在前台也收）。真的键鼠在 RAWINPUTHEADER 里有设备号（hDevice 不是 0），
/// SendInput 注入的是 0——远程自己打的字不会被当成"有人在"。GetLastInputInfo 分不出来，所以不用它。
/// 这个线程有窗口，不跟着切桌面（SetThreadDesktop 切不了有窗口的线程）：一直在工作进程起来时的 Default 上。锁屏的幕布（Windows 11 的 LockApp，
/// 也在 Default 上）上的键鼠收得到；LogonUI（Winlogon 上的密码框）上的收不收得到要在虚拟机里看，这里先当作看不到（CoversLogonUi = false）。
/// 建不起来（注册失败）时 Available = false：之后按"不知道有没有人"算。
/// </summary>
internal sealed class RawInputPresence : IPresenceSource
{
    public const string ThreadName = "remote-presence";

    private readonly Thread _thread;
    private readonly ManualResetEventSlim _ready = new();
    private long _last = -1;
    private volatile bool _available;
    private IntPtr _window;
    private Native.WndProc? _proc;

    public RawInputPresence()
    {
        _thread = new Thread(Run) { IsBackground = true, Name = ThreadName };
        _thread.Start();
        _ready.Wait(TimeSpan.FromSeconds(2));
    }

    public long? LastPhysicalAt
    {
        get
        {
            var at = Interlocked.Read(ref _last);
            return at >= 0 ? at : null;
        }
    }
    public bool Available => _available;
    public bool CoversLogonUi => false;

    private void Run()
    {
        try
        {
            _proc = WndProc;
            var instance = Native.GetModuleHandleW(null);
            var className = $"PrivateChat.Presence.{Environment.ProcessId}";
            var cls = new Native.WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<Native.WNDCLASSEXW>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_proc),
                hInstance = instance,
                lpszClassName = className,
            };
            if (Native.RegisterClassExW(ref cls) == 0)
            {
                AgentLog.Warn($"看不到电脑前的人有没有动键鼠：RegisterClassEx 失败（{Marshal.GetLastWin32Error()}）");
                return;
            }
            _window = Native.CreateWindowExW(0, className, "", 0, 0, 0, 0, 0, Native.HWND_MESSAGE, IntPtr.Zero, instance, IntPtr.Zero);
            if (_window == IntPtr.Zero)
            {
                AgentLog.Warn($"看不到电脑前的人有没有动键鼠：CreateWindowEx 失败（{Marshal.GetLastWin32Error()}）");
                return;
            }
            Native.RAWINPUTDEVICE[] devices =
            [
                new() { usUsagePage = 1, usUsage = 6, dwFlags = Native.RIDEV_INPUTSINK, hwndTarget = _window }, // 键盘
                new() { usUsagePage = 1, usUsage = 2, dwFlags = Native.RIDEV_INPUTSINK, hwndTarget = _window }, // 鼠标（触摸板模拟的也是）
            ];
            if (!Native.RegisterRawInputDevices(devices, (uint)devices.Length, (uint)Marshal.SizeOf<Native.RAWINPUTDEVICE>()))
            {
                AgentLog.Warn($"看不到电脑前的人有没有动键鼠：RegisterRawInputDevices 失败（{Marshal.GetLastWin32Error()}）");
                return;
            }
            _available = true;
            AgentLog.Info($"看电脑前的人有没有动真的键鼠（原始输入，{ThreadName} 线程，锁屏密码框上的先当作看不到）");
        }
        catch (Exception ex)
        {
            AgentLog.Warn($"看不到电脑前的人有没有动键鼠：{ex.Message}");
            return;
        }
        finally
        {
            _ready.Set();
        }
        while (Native.GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            Native.TranslateMessage(ref msg);
            Native.DispatchMessageW(ref msg);
        }
        // 消息循环停了：之后就看不到了，别再说看得到
        _available = false;
    }

    private IntPtr WndProc(IntPtr window, uint message, IntPtr wParam, IntPtr lParam)
    {
        switch (message)
        {
            case Native.WM_INPUT:
            {
                var size = (uint)Marshal.SizeOf<Native.RAWINPUTHEADER>();
                if (Native.GetRawInputData(lParam, Native.RID_HEADER, out var header, ref size, (uint)Marshal.SizeOf<Native.RAWINPUTHEADER>()) != uint.MaxValue
                    && header.hDevice != IntPtr.Zero)
                    Interlocked.Exchange(ref _last, Environment.TickCount64);
                break;
            }
            case Native.WM_CLOSE:
                Native.DestroyWindow(window);
                return IntPtr.Zero;
            case Native.WM_DESTROY:
                Native.PostQuitMessage(0);
                return IntPtr.Zero;
        }
        return Native.DefWindowProcW(window, message, wParam, lParam);
    }

    public void Dispose()
    {
        if (_window != IntPtr.Zero) Native.PostMessageW(_window, Native.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
        if (_thread.IsAlive) _thread.Join(TimeSpan.FromSeconds(1));
        _ready.Dispose();
    }

    private static class Native
    {
        public const uint WM_INPUT = 0x00FF, WM_CLOSE = 0x0010, WM_DESTROY = 0x0002;
        public const uint RIDEV_INPUTSINK = 0x00000100;
        public const uint RID_HEADER = 0x10000005;
        public static readonly IntPtr HWND_MESSAGE = new(-3);

        public delegate IntPtr WndProc(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct WNDCLASSEXW
        {
            public uint cbSize, style;
            public IntPtr lpfnWndProc;
            public int cbClsExtra, cbWndExtra;
            public IntPtr hInstance, hIcon, hCursor, hbrBackground;
            public string? lpszMenuName, lpszClassName;
            public IntPtr hIconSm;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct RAWINPUTDEVICE
        {
            public ushort usUsagePage, usUsage;
            public uint dwFlags;
            public IntPtr hwndTarget;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct RAWINPUTHEADER
        {
            public uint dwType, dwSize;
            public IntPtr hDevice, wParam;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct MSG
        {
            public IntPtr hwnd;
            public uint message;
            public IntPtr wParam, lParam;
            public uint time;
            public int x, y;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr GetModuleHandleW(string? name);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] public static extern ushort RegisterClassExW(ref WNDCLASSEXW cls);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr CreateWindowExW(uint exStyle, string className, string windowName, uint style, int x, int y, int width, int height,
            IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
        [DllImport("user32.dll", SetLastError = true)] public static extern bool RegisterRawInputDevices(RAWINPUTDEVICE[] devices, uint count, uint size);
        [DllImport("user32.dll")] public static extern uint GetRawInputData(IntPtr rawInput, uint command, out RAWINPUTHEADER data, ref uint size, uint headerSize);
        [DllImport("user32.dll")] public static extern int GetMessageW(out MSG msg, IntPtr window, uint min, uint max);
        [DllImport("user32.dll")] public static extern bool TranslateMessage(ref MSG msg);
        [DllImport("user32.dll")] public static extern IntPtr DispatchMessageW(ref MSG msg);
        [DllImport("user32.dll")] public static extern IntPtr DefWindowProcW(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] public static extern bool DestroyWindow(IntPtr window);
        [DllImport("user32.dll")] public static extern void PostQuitMessage(int code);
        [DllImport("user32.dll")] public static extern bool PostMessageW(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
    }
}
