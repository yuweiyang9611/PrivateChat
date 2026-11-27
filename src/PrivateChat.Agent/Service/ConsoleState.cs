using PrivateChat.Agent.Platform;
using PrivateChat.Agent.Session;

namespace PrivateChat.Agent.Service;

/// <summary>
/// 服务自己看控制台：现在的控制台是哪个会话、某个会话锁没锁、连接状态、登录时间。真服务问 Windows（<see cref="ConsoleSession"/>）。
/// 开发模式（--service-dev，测试钩子开着）和工作进程看同一份假的东西：给了 --test-desktop 时按那个文件；只用测试画面、没给文件时一律当作没锁的
/// 平常桌面（工作进程那边也是这样，见 ConstantProbe）。这样重新锁屏、锁屏上按 Ctrl+Alt+Del 能测，开发用的电脑自己锁着屏也不影响测试。
/// </summary>
internal interface IConsoleState
{
    uint ActiveId();
    ConsoleSession.SessionInfo Info(uint session);
    ConsoleSession.LockState LockState(uint session) => Info(session).Lock;
    /// <summary>服务请界面进程锁屏、它说锁了之后（只有开发模式的假控制台用：装作锁上了，下一次改文件就作废）。</summary>
    void SimulateLock() { }
}

internal sealed class WindowsConsoleState : IConsoleState
{
    public static readonly WindowsConsoleState Instance = new();
    public uint ActiveId() => ConsoleSession.ActiveId();
    public ConsoleSession.SessionInfo Info(uint session) => ConsoleSession.Info(session);
}

/// <summary>开发模式、只用测试画面：控制台就是现在的会话，一律没锁、Active。登录时间还是问 Windows。</summary>
internal sealed class UnlockedConsoleState : IConsoleState
{
    public uint ActiveId() => ConsoleSession.ActiveId();
    public ConsoleSession.SessionInfo Info(uint session)
        => new(ConsoleSession.LockState.Unlocked, ConsoleOwnership.Active, ConsoleSession.Info(session).LogonTime);
}

/// <summary>
/// 开发模式：按假的输入桌面文件（FileDesktopProbe 的格式；文件还没有时按平常的桌面，和工作进程一样）。登录时间还是问 Windows（文件里没有）。
/// </summary>
internal sealed class FileConsoleState(string path) : IConsoleState
{
    private DateTime? _lockedAtWrite;
    /// <summary>上一次读到的（写到一半读到坏的时候还用它，和工作进程的 FileDesktopProbe 一样）。</summary>
    private string? _lastJson;

    public uint ActiveId()
    {
        var real = ConsoleSession.ActiveId();
        return Read(real) is { OwnSessionIsConsole: false } ? real + 1 : real;
    }

    public ConsoleSession.SessionInfo Info(uint session)
    {
        var logon = ConsoleSession.Info(session).LogonTime;
        var s = Read(session) ?? DesktopSnapshot.Normal(session);
        if (_lockedAtWrite is { } at)
        {
            if (WriteTime() == at) return new ConsoleSession.SessionInfo(ConsoleSession.LockState.Locked, s.ConnectState, logon);
            _lockedAtWrite = null;
        }
        var lockState = s.Locked switch { true => ConsoleSession.LockState.Locked, false => ConsoleSession.LockState.Unlocked, _ => ConsoleSession.LockState.Unknown };
        return new ConsoleSession.SessionInfo(lockState, s.ConnectState, logon);
    }

    public void SimulateLock() => _lockedAtWrite = WriteTime();

    private DateTime? WriteTime()
    {
        try { return File.Exists(path) ? File.GetLastWriteTimeUtc(path) : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private DesktopSnapshot? Read(uint session)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var json = File.ReadAllText(path);
            var parsed = FileDesktopProbe.Parse(json, session);
            _lastJson = json;
            return parsed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException or FormatException)
        {
            try { return _lastJson is { } last ? FileDesktopProbe.Parse(last, session) : null; }
            catch (Exception) { return null; }
        }
    }
}

internal static class ConsoleState
{
    /// <summary>真服务一律问 Windows；只有开发模式、测试钩子开着时才按文件（给了的话）或者一律没锁（只用测试画面时）。</summary>
    public static IConsoleState For(string? testDesktop, bool pattern)
    {
        if (!SessionLauncher.CurrentUserOnly || !SessionWorker.TestSeamsAllowed()) return WindowsConsoleState.Instance;
        if (testDesktop is { Length: > 0 }) return new FileConsoleState(testDesktop);
        return pattern ? new UnlockedConsoleState() : WindowsConsoleState.Instance;
    }

    /// <summary>
    /// 服务自己看"电脑前的人有没有动真的键鼠"：真服务问那个会话里的界面进程（它的原始输入，登录用户的身份）；开发模式给了文件时按文件里的 physical 计数。
    /// 返回 (看得到没有, 最近一次的时刻：SleepClock 上的毫秒)。
    /// </summary>
    public static Func<uint, Task<(bool Known, long? At)>> Presence(HelperBridgeUi bridge, string? testDesktop)
    {
        if (SessionLauncher.CurrentUserOnly && SessionWorker.TestSeamsAllowed() && testDesktop is { Length: > 0 })
        {
            var files = new Dictionary<uint, FilePresence>();
            return session =>
            {
                FilePresence presence;
                lock (files)
                    if (!files.TryGetValue(session, out presence!))
                        files[session] = presence = new FilePresence(new FileDesktopProbe(testDesktop, session), () => SleepClock.Now);
                return Task.FromResult((true, presence.LastPhysicalAt));
            };
        }
        return async session =>
        {
            var (available, agoMs) = await bridge.PresenceAsync(session);
            return (available, agoMs is { } ago ? SleepClock.Now - ago : null);
        };
    }
}
