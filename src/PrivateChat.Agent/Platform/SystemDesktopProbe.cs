using System.Runtime.InteropServices;
using System.Diagnostics;
using PrivateChat.Agent.Session;

namespace PrivateChat.Agent.Platform;

/// <summary>
/// 真电脑上（服务模式的工作进程，真屏幕）看一眼现在的样子：输入桌面的名字、自己会话的锁屏标志和连接状态（一次 WTS 查询；
/// 问不到时连接状态再单独问一次，只给"控制台换了会话"那条规则用，见 <see cref="SystemSnapshot"/>）、
/// 控制台是不是自己的会话、有没有人登录（用户名记 1 秒）、平常桌面上前台的是不是 %SystemRoot%\System32\consent.exe。
/// 只在 desktop-watch 线程上调（不切桌面、没有窗口）。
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
        return SystemSnapshot.Build(name, locked, info.ConnectState, _connectState, active, ownSession, _user is not null, consent) with
        {
            ConsentRunning = string.Equals(name, DesktopPolicy.WinlogonDesktop, StringComparison.OrdinalIgnoreCase) && HasSystemConsent(),
        };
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

    private bool HasSystemConsent()
    {
        var found = false;
        foreach (var candidate in Process.GetProcessesByName("consent"))
        {
            using (candidate)
            {
                try { found |= candidate.SessionId == ownSession && IsSystemConsent((uint)candidate.Id); }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            }
        }
        return found;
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
                    && string.Equals(new string(buffer, 0, length), ConsentPath, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                Native.CloseHandle(process);
            }
        }
        return consent;
    }

    private static class Native
    {
        public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
        [DllImport("kernel32.dll", SetLastError = true)] public static extern IntPtr OpenProcess(uint access, bool inherit, uint processId);
        [DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool QueryFullProcessImageNameW(IntPtr process, uint flags, [Out] char[] name, ref int size);
    }
}
