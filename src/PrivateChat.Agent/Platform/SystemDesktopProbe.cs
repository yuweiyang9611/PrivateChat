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
        var (owner, isConsent) = winlogon ? TopOwner(InputDesktop.Winlogon) : (0u, false);
        return SystemSnapshot.Build(name, locked, info.ConnectState, _connectState, active, ownSession, _user is not null, consent) with
        {
            ConsentRunning = isConsent,
            // 记下的是那个窗口所属的进程（进程号），不是窗口句柄：真 Windows 上 UAC、Ctrl+Alt+Del 界面都有好几个窗口，
            // "最上面的那一个"一会儿换一个，按句柄比的话每一帧画面、每一下键鼠都被当成换了界面丢掉（2026-11-27 虚拟机：Ctrl+Alt+Del 界面黑屏、
            // 点不了，点同意并勾了 UAC 的远程看不到 UAC）。换了一个 UAC 提示、换成锁屏都是另一个进程，照样认得出来
            TopWindow = (nint)owner,
        };
    }

    private readonly List<(IntPtr Window, uint Pid)> _windows = [];
    private EnumWindowsProc? _enum;
    private uint _loggedOwner = uint.MaxValue;
    private long _loggedAt = long.MinValue;

    /// <summary>
    /// 这个桌面上从上往下数，第一个看得见、有大小、属于本会话里以 SYSTEM 跑的进程的顶层窗口，是哪个进程的、是不是系统的 consent.exe。
    /// 别的账户的窗口（输入法、DWM 之类）跳过。打不开桌面、一个都没有：(0, false)。
    /// </summary>
    private (uint Pid, bool Consent) TopOwner(string desktopName)
    {
        var desktop = Native.OpenDesktopW(desktopName, 0, false, Native.DESKTOP_READOBJECTS | Native.DESKTOP_ENUMERATE);
        if (desktop == IntPtr.Zero) return (0, false);
        try
        {
            _windows.Clear();
            _enum ??= (window, _) =>
            {
                if (Native.IsWindowVisible(window) && Native.GetWindowRect(window, out var rect) && rect.Right > rect.Left && rect.Bottom > rect.Top)
                {
                    Native.GetWindowThreadProcessId(window, out var pid);
                    _windows.Add((window, pid));
                }
                return _windows.Count < 32;
            };
            Native.EnumDesktopWindows(desktop, _enum, IntPtr.Zero);
        }
        finally
        {
            Native.CloseDesktop(desktop);
        }
        foreach (var (window, pid) in _windows)
        {
            if (pid == 0 || !Native.ProcessIdToSessionId(pid, out var session) || session != ownSession) continue;
            var (system, consent) = Describe(pid);
            if (!system) continue;
            LogTop(pid, window, consent);
            return (pid, consent);
        }
        LogTop(0, IntPtr.Zero, false);
        return (0, false);
    }

    private readonly Dictionary<uint, (bool System, bool Consent)> _owners = [];

    /// <summary>这个进程是不是以 SYSTEM 跑的、是不是系统的 consent.exe（按进程号记着，进程号不会在它活着时被别人用）。</summary>
    private (bool System, bool Consent) Describe(uint pid)
    {
        if (_owners.TryGetValue(pid, out var known)) return known;
        if (_owners.Count > 64) _owners.Clear();
        var result = (false, false);
        var process = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (process != IntPtr.Zero)
        {
            try
            {
                var buffer = new char[1024];
                var length = buffer.Length;
                var image = Native.QueryFullProcessImageNameW(process, 0, buffer, ref length) ? new string(buffer, 0, length) : null;
                var system = RunsAsSystem(process);
                result = (system, system && string.Equals(image, ConsentPath, StringComparison.OrdinalIgnoreCase));
            }
            finally
            {
                Native.CloseHandle(process);
            }
        }
        _owners[pid] = result;
        return result;
    }

    /// <summary>Winlogon 上最上面的是谁换了就记一行（同一个最多 10 秒一行）：虚拟机、真电脑上看认得准不准。</summary>
    private void LogTop(uint pid, IntPtr window, bool consent)
    {
        var now = Environment.TickCount64;
        if (pid == _loggedOwner && now - _loggedAt < 10_000) return;
        _loggedOwner = pid;
        _loggedAt = now;
        var others = string.Join("，", _windows.Take(6).Select(w => $"{w.Pid}/{ClassName(w.Window)}"));
        AgentLog.Info(pid == 0 ? $"Winlogon 上没找到本会话 SYSTEM 进程的窗口（从上往下：{others}）"
            : $"Winlogon 上最上面的是进程 {pid} 的窗口（{ClassName(window)}{(consent ? "，系统的 consent.exe：UAC 提示" : "")}；从上往下：{others}）");
    }

    private static string ClassName(IntPtr window)
    {
        var buffer = new char[128];
        var length = Native.GetClassNameW(window, buffer, buffer.Length);
        return length > 0 ? new string(buffer, 0, length) : "?";
    }

    /// <summary>
    /// 这个线程挂着的桌面上的前台窗口（键鼠落到的那个）所属的进程、是不是本会话里系统的 consent.exe。没有前台窗口：(0, false)。
    /// 和 TopWindow 一样按进程比（同一个界面里前台换了一个窗口不算换了界面）。
    /// </summary>
    public (nint Window, bool Consent) InputTarget(DesktopSnapshot seen)
    {
        var window = Native.GetForegroundWindow();
        if (window == IntPtr.Zero) return (0, false);
        Native.GetWindowThreadProcessId(window, out var pid);
        if (pid == 0) return (0, false);
        var consent = Native.ProcessIdToSessionId(pid, out var session) && session == ownSession && Describe(pid).Consent;
        return ((nint)pid, consent);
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

    /// <summary>
    /// 托盘进程可能打不开 SYSTEM 的 consent.exe。按进程号再查一次，仍认不出前台时暂停。
    /// </summary>
    internal static ForegroundConsentState ProbeForegroundConsent(uint ownSession)
    {
        var window = Native.GetForegroundWindow();
        if (window == IntPtr.Zero) return ForegroundConsentState.NotConsent;
        Native.GetWindowThreadProcessId(window, out var pid);
        if (pid == 0) return ForegroundConsentState.Unknown;
        var process = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (process != IntPtr.Zero)
        {
            try
            {
                var buffer = new char[1024];
                var length = buffer.Length;
                if (Native.QueryFullProcessImageNameW(process, 0, buffer, ref length) && length > 0)
                    return ConsentPath.AsSpan().Equals(buffer.AsSpan(0, length), StringComparison.OrdinalIgnoreCase)
                        ? ForegroundConsentState.Consent : ForegroundConsentState.NotConsent;
            }
            finally { Native.CloseHandle(process); }
        }

        var image = ImageByPid(pid);
        if (image is null)
        {
            // Toolhelp 的快照里只有文件名；按 PID 找，避免把后台另一个同名进程当作前台。
            try { image = ProcessList.Named(string.Empty).FirstOrDefault(p => (uint)p.Pid == pid)?.Name; }
            catch (System.ComponentModel.Win32Exception) { }
        }
        if (string.IsNullOrWhiteSpace(image)) return ForegroundConsentState.Unknown;
        if (!image.EndsWith(@"\System32\consent.exe", StringComparison.OrdinalIgnoreCase) &&
            !image.Equals("consent.exe", StringComparison.OrdinalIgnoreCase))
            return ForegroundConsentState.NotConsent;
        return Native.ProcessIdToSessionId(pid, out var session) && session == ownSession
            ? ForegroundConsentState.Consent : ForegroundConsentState.Unknown;
    }

    private static unsafe string? ImageByPid(uint pid)
    {
        const int capacity = 1024;
        char* buffer = stackalloc char[capacity];
        var info = new Native.ProcessIdInfo { ProcessId = pid, MaximumLength = capacity * sizeof(char), Buffer = (nint)buffer };
        var status = Native.NtQuerySystemInformation(Native.SystemProcessIdInformation, ref info, sizeof(Native.ProcessIdInfo), out _);
        return status >= 0 && info.Length is > 0 and <= capacity * sizeof(char) && info.Length % sizeof(char) == 0
            ? new string(buffer, 0, info.Length / sizeof(char)) : null;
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
        public const int SystemProcessIdInformation = 88;
        // HANDLE ProcessId，随后是 UNICODE_STRING（字节长度、容量、调用方提供的缓冲区）。
        [StructLayout(LayoutKind.Sequential)]
        public struct ProcessIdInfo
        {
            public nuint ProcessId;
            public ushort Length, MaximumLength;
            public nint Buffer;
        }

        [DllImport("ntdll.dll")]
        public static extern int NtQuerySystemInformation(int infoClass, ref ProcessIdInfo info, int size, out int returned);

        public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        public const uint TOKEN_QUERY = 0x0008;
        public const uint DESKTOP_READOBJECTS = 0x0001;
        public const uint DESKTOP_ENUMERATE = 0x0040;

        [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
        [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr window, out RECT rect);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassNameW(IntPtr window, char[] name, int length);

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
