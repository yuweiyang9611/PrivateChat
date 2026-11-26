using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;

namespace PrivateChat.Agent.Input;

/// <summary>
/// 真电脑上（服务模式的工作进程）：键鼠会落到哪个窗口、那个窗口的进程是什么完整性级别、是不是 consent.exe。
/// - 鼠标：光标现在的位置和最后一次注入的位置都看（电脑前的人刚好动了鼠标时两处不一样），哪一处要挡就挡；
/// - 键盘、文字、特殊键：前台窗口；
/// - 进程按（进程号、启动时间）记 2 秒（一次几十微秒以内）；打不开的进程、找不到的窗口当作管理员权限的（拿不准就不放）。
/// - 另外看这个会话里有没有 consent.exe 在跑（<see cref="TargetInfo.ConsentRunning"/>）：列一遍进程要几毫秒，记 50 ms，只在要判断的输入来时才列。
///   consent.exe 从起来到窗口弹到前台远不止 50 ms，赶不上。只认名字（别的叫 consent.exe 的程序也算，多挡不少挡）。
/// 工作进程按每个显示器的 DPI 算（Per-Monitor V2），坐标都是物理像素。
/// </summary>
internal sealed class WindowsTargetProbe : IInputTargetProbe
{
    private const long CacheMs = 2000;
    private const long ConsentCacheMs = 50;
    private static readonly string ConsentPath = Path.Combine(Environment.SystemDirectory, "consent.exe");

    private readonly Lock _gate = new();
    private readonly Dictionary<(uint Pid, long Created), (TargetIntegrity Integrity, string? Image, long At)> _cache = [];
    private readonly int _session = OwnSession();
    private long _consentAt = long.MinValue;
    private bool _consentRunning;
    private int _consentFailedLogged;

    public TargetInfo Pointer(Point? lastInjected)
    {
        TargetInfo? found = null;
        var hasCursor = Native.GetCursorPos(out var cursor);
        if (hasCursor) found = Of(Native.WindowFromPoint(cursor));
        if (lastInjected is { } p && (!hasCursor || p.X != cursor.X || p.Y != cursor.Y))
        {
            var other = Of(Native.WindowFromPoint(new Native.POINT { X = p.X, Y = p.Y }));
            found = found is { } first ? Stricter(first, other) : other;
        }
        return WithConsent(found ?? TargetInfo.Unknown);
    }

    public TargetInfo Keyboard(Point? lastInjected) => WithConsent(Of(Native.GetForegroundWindow()));

    /// <summary>窗口看完再看 consent.exe（看得晚一点，离 SendInput 近一点）。</summary>
    private TargetInfo WithConsent(TargetInfo target) => ConsentRunning() ? target with { ConsentRunning = true } : target;

    /// <summary>这个会话里有没有 consent.exe 在跑（记 50 ms）。列不出来时当作有（拿不准就不放），第一次记一笔。</summary>
    private bool ConsentRunning()
    {
        var now = Environment.TickCount64;
        lock (_gate)
        {
            if (_consentAt != long.MinValue && now - _consentAt < ConsentCacheMs) return _consentRunning;
        }
        bool running;
        try
        {
            running = false;
            foreach (var process in Process.GetProcessesByName("consent"))
            {
                using (process) running |= process.SessionId == _session;
            }
        }
        catch (Exception ex)
        {
            running = true;
            if (Interlocked.Exchange(ref _consentFailedLogged, 1) == 0) AgentLog.Warn($"列不出进程，看不出有没有 UAC 提示，按下、按键先都挡掉：{ex.Message}");
        }
        lock (_gate)
        {
            _consentRunning = running;
            _consentAt = now;
        }
        return running;
    }

    private static int OwnSession()
    {
        using var self = Process.GetCurrentProcess();
        return self.SessionId;
    }

    /// <summary>两处里要挡的那一处（都不挡、都挡时取第一处）。</summary>
    private static TargetInfo Stricter(TargetInfo first, TargetInfo second)
        => InputTargetPolicy.Allows(InputEventKind.ButtonDown, first, false) && !InputTargetPolicy.Allows(InputEventKind.ButtonDown, second, false) ? second : first;

    private TargetInfo Of(IntPtr window)
    {
        if (window == IntPtr.Zero) return TargetInfo.Unknown;
        var root = Native.GetAncestor(window, Native.GA_ROOT);
        if (root == IntPtr.Zero) root = window;
        // 收键鼠的是点到的那个窗口（子窗口也可能是别的进程的），提醒按顶层窗口算
        Native.GetWindowThreadProcessId(window, out var pid);
        if (pid == 0) return TargetInfo.Unknown with { Window = root };
        var (integrity, image) = ProcessOf(pid);
        return new TargetInfo(root, integrity, image is not null && string.Equals(image, ConsentPath, StringComparison.OrdinalIgnoreCase),
            image is null ? null : Path.GetFileName(image));
    }

    private (TargetIntegrity Integrity, string? Image) ProcessOf(uint pid)
    {
        var handle = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (handle == IntPtr.Zero) return (TargetIntegrity.Unknown, null);
        try
        {
            var now = Environment.TickCount64;
            // 启动时间一起当键：进程号会被重新用
            (uint, long)? key = Native.GetProcessTimes(handle, out var created, out _, out _, out _) ? (pid, created) : null;
            if (key is { } k)
            {
                lock (_gate)
                {
                    if (_cache.TryGetValue(k, out var hit) && now - hit.At < CacheMs) return (hit.Integrity, hit.Image);
                }
            }
            var integrity = Integrity(handle);
            var image = ImagePath(handle);
            if (key is { } store)
            {
                lock (_gate)
                {
                    if (_cache.Count >= 64)
                        foreach (var old in _cache.Where(e => now - e.Value.At >= CacheMs).Select(e => e.Key).ToList()) _cache.Remove(old);
                    _cache[store] = (integrity, image, now);
                }
            }
            return (integrity, image);
        }
        finally
        {
            Native.CloseHandle(handle);
        }
    }

    private static TargetIntegrity Integrity(IntPtr process)
    {
        if (!Native.OpenProcessToken(process, Native.TOKEN_QUERY, out var token)) return TargetIntegrity.Unknown;
        try
        {
            Native.GetTokenInformation(token, Native.TokenIntegrityLevel, IntPtr.Zero, 0, out var size);
            if (size <= 0) return TargetIntegrity.Unknown;
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                if (!Native.GetTokenInformation(token, Native.TokenIntegrityLevel, buffer, size, out _)) return TargetIntegrity.Unknown;
                // TOKEN_MANDATORY_LABEL：开头是 SID_AND_ATTRIBUTES，第一个字段是 SID 的指针
                var sid = Marshal.ReadIntPtr(buffer);
                var count = Marshal.ReadByte(Native.GetSidSubAuthorityCount(sid));
                if (count == 0) return TargetIntegrity.Unknown;
                return InputTargetPolicy.FromRid((uint)Marshal.ReadInt32(Native.GetSidSubAuthority(sid, (uint)(count - 1))));
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        finally
        {
            Native.CloseHandle(token);
        }
    }

    private static string? ImagePath(IntPtr process)
    {
        var buffer = new char[1024];
        var length = buffer.Length;
        return Native.QueryFullProcessImageNameW(process, 0, buffer, ref length) ? new string(buffer, 0, length) : null;
    }

    private static class Native
    {
        public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        public const uint TOKEN_QUERY = 0x0008;
        public const int TokenIntegrityLevel = 25;
        public const uint GA_ROOT = 2;

        [StructLayout(LayoutKind.Sequential)]
        public struct POINT { public int X; public int Y; }

        [DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(POINT point);
        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr window, uint flags);
        [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] public static extern bool GetCursorPos(out POINT point);
        [DllImport("kernel32.dll", SetLastError = true)] public static extern IntPtr OpenProcess(uint access, bool inherit, uint processId);
        [DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32.dll")] public static extern bool GetProcessTimes(IntPtr process, out long creation, out long exit, out long kernel, out long user);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool QueryFullProcessImageNameW(IntPtr process, uint flags, [Out] char[] name, ref int size);
        [DllImport("advapi32.dll", SetLastError = true)] public static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);
        [DllImport("advapi32.dll", SetLastError = true)] public static extern bool GetTokenInformation(IntPtr token, int infoClass, IntPtr info, int length, out int returned);
        [DllImport("advapi32.dll")] public static extern IntPtr GetSidSubAuthorityCount(IntPtr sid);
        [DllImport("advapi32.dll")] public static extern IntPtr GetSidSubAuthority(IntPtr sid, uint index);
    }
}
