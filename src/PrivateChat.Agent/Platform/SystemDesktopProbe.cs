using System.Runtime.InteropServices;
using PrivateChat.Agent.Session;

namespace PrivateChat.Agent.Platform;

/// <summary>
/// 真电脑上（服务模式的工作进程，真屏幕）看一眼现在的样子：输入桌面的名字、自己会话的锁屏标志和连接状态（一次 WTS 查询；
/// 问不到时连接状态再单独问一次，只给"控制台换了会话"那条规则用，见 <see cref="SystemSnapshot"/>）、
/// 控制台是不是自己的会话、有没有人登录（用户名记 1 秒）、平常桌面上前台的是不是 %SystemRoot%\System32\consent.exe。
/// 输入桌面是 Winlogon 时再看一眼那上面最上面的、看得见的窗口（EnumDesktopWindows 按 Z 序，第一个看得见的）：是本会话里以 SYSTEM 跑的
/// System32\consent.exe 的，才算屏幕上显示的是 UAC 提示（ConsentRunning；只是进程在跑不算），这个窗口也记下来（TopWindow，换了就重新确认）。
/// 打不开 Winlogon、列不出窗口时当作不是（走长的确认时间）。
/// 每个线程各用各的一份（desktop-watch、采集、声音线程各建一个），不切桌面、没有窗口。
/// </summary>
internal sealed class SystemDesktopProbe(uint ownSession) : IDesktopProbe
{
    private const long UserCacheMs = 1000;
    private static readonly string ConsentPath = Path.Combine(Environment.SystemDirectory, "consent.exe");

    private string? _user;
    private long _userAt = long.MinValue;
    /// <summary>上次看的前台窗口、它的进程、是不是 consent.exe（窗口和进程都没变就不再问）。</summary>
    private (IntPtr Window, uint Pid, bool Consent) _foreground;
    /// <summary>WTSSessionInfoEx 问不到时单独问连接状态（只给"控制台换了会话"那条规则用）。</summary>
    private readonly Func<int> _connectState = () => ConsoleSession.ConnectState(ownSession);

    public DesktopSnapshot Snapshot()
    {
        var name = InputDesktop.Name();
        var info = ConsoleSession.Info(ownSession);
        var active = ConsoleSession.ActiveId();
        var now = Environment.TickCount64;
        if (_userAt == long.MinValue || now - _userAt >= UserCacheMs)
        {
            _user = ConsoleSession.UserName(ownSession);
            _userAt = now;
        }
        var locked = info.Lock switch
        {
            ConsoleSession.LockState.Locked => true,
            ConsoleSession.LockState.Unlocked => (bool?)false,
            _ => null,
        };
        var consent = string.Equals(name, InputDesktop.Default, StringComparison.OrdinalIgnoreCase) && ConsentInForeground();
        // WTSSessionInfoEx 问不到（ConnectState -1）：认不出来、先暂停；"控制台换了会话"那条规则改用单独问的连接状态（WTSConnectState），
        // 不因为这一种查询出错就当成换了用户
        var winlogon = string.Equals(name, DesktopPolicy.WinlogonDesktop, StringComparison.OrdinalIgnoreCase);
        var top = winlogon ? TopWindow(InputDesktop.Winlogon) : IntPtr.Zero;
        return SystemSnapshot.Build(name, locked, info.ConnectState, _connectState, active, ownSession, _user is not null, consent) with
        {
            ConsentRunning = top != IntPtr.Zero && OwnedBySystemConsent(top),
            TopWindow = top,
        };
    }

    private IntPtr _found;
    private EnumWindowsProc? _enum;

    /// <summary>这个桌面上最上面的、看得见的顶层窗口（打不开、没有：0）。</summary>
    private IntPtr TopWindow(string desktopName)
    {
        var desktop = Native.OpenDesktopW(desktopName, 0, false, Native.DESKTOP_READOBJECTS | Native.DESKTOP_ENUMERATE);
        if (desktop == IntPtr.Zero) return IntPtr.Zero;
        try
        {
            _found = IntPtr.Zero;
            _enum ??= (window, _) =>
            {
                if (!Native.IsWindowVisible(window)) return true;
                _found = window;
                return false;
            };
            Native.EnumDesktopWindows(desktop, _enum, IntPtr.Zero);
            return _found;
        }
        finally
        {
            Native.CloseDesktop(desktop);
        }
    }

    /// <summary>这个窗口是本会话里系统的 consent.exe 的。窗口和进程没变就不再问。</summary>
    private bool OwnedBySystemConsent(IntPtr window)
    {
        Native.GetWindowThreadProcessId(window, out var pid);
        if (pid == 0) return false;
        if (_top.Window == window && _top.Pid == pid) return _top.Consent;
        var consent = Native.ProcessIdToSessionId(pid, out var session) && session == ownSession && IsSystemConsent(pid);
        _top = (window, pid, consent);
        return consent;
    }

    private (IntPtr Window, uint Pid, bool Consent) _top;

    /// <summary>这个线程挂着的桌面上的前台窗口（键鼠落到的那个）、是不是本会话里系统的 consent.exe 的。没有前台窗口：(0, false)。</summary>
    public (nint Window, bool Consent) InputTarget(DesktopSnapshot seen)
    {
        var window = Native.GetForegroundWindow();
        return window == IntPtr.Zero ? (0, false) : (window, OwnedBySystemConsent(window));
    }

    /// <summary>
    /// 平常桌面上前台的是不是 consent.exe（PromptOnSecureDesktop=0 时 UAC 提示就在这里）。打不开那个进程时当作不是：
    /// 管理员权限的窗口本来就收不到远程的键鼠（InputTargetFilter），这里只是让画面也停下来、说明原因。
    /// </summary>
    private bool ConsentInForeground()
    {
        var window = Native.GetForegroundWindow();
        if (window == IntPtr.Zero) return false;
        Native.GetWindowThreadProcessId(window, out var pid);
        if (pid == 0) return false;
        if (_foreground.Window == window && _foreground.Pid == pid) return _foreground.Consent;
        var consent = IsSystemConsent(pid);
        _foreground = (window, pid, consent);
        return consent;
    }

    private static bool IsSystemConsent(uint pid)
    {
        var consent = false;
        var process = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (process != IntPtr.Zero)
        {
            try
            {
                var buffer = new char[1024];
                var length = buffer.Length;
                consent = Native.QueryFullProcessImageNameW(process, 0, buffer, ref length)
                    && string.Equals(new string(buffer, 0, length), ConsentPath, StringComparison.OrdinalIgnoreCase)
                    && RunsAsSystem(process);
            }
            finally
            {
                Native.CloseHandle(process);
            }
        }
        return consent;
    }

    /// <summary>进程的令牌是 LocalSystem 的（真的 UAC 提示是这样；用户自己拷一份 consent.exe 到别处跑不是，路径也对不上）。</summary>
    private static bool RunsAsSystem(IntPtr process)
    {
        if (!Native.OpenProcessToken(process, Native.TOKEN_QUERY, out var token)) return false;
        try
        {
            using var identity = new System.Security.Principal.WindowsIdentity(token);
            return identity.IsSystem;
        }
        catch (Exception ex) when (ex is ArgumentException or System.Security.SecurityException or UnauthorizedAccessException) { return false; }
        finally
        {
            Native.CloseHandle(token);
        }
    }

    private delegate bool EnumWindowsProc(IntPtr window, IntPtr param);

    private static class Native
    {
        public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        public const uint TOKEN_QUERY = 0x0008;
        public const uint DESKTOP_READOBJECTS = 0x0001;
        public const uint DESKTOP_ENUMERATE = 0x0040;

        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] public static extern IntPtr OpenDesktopW(string name, uint flags, bool inherit, uint access);
        [DllImport("user32.dll")] public static extern bool CloseDesktop(IntPtr desktop);
        [DllImport("user32.dll")] public static extern bool EnumDesktopWindows(IntPtr desktop, EnumWindowsProc callback, IntPtr param);
        [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr window);
        [DllImport("kernel32.dll")] public static extern bool ProcessIdToSessionId(uint processId, out uint sessionId);
        [DllImport("advapi32.dll", SetLastError = true)] public static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
        [DllImport("kernel32.dll", SetLastError = true)] public static extern IntPtr OpenProcess(uint access, bool inherit, uint processId);
        [DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool QueryFullProcessImageNameW(IntPtr process, uint flags, [Out] char[] name, ref int size);
    }
}
