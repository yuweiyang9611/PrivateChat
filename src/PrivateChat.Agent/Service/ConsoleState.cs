using PrivateChat.Agent.Platform;

namespace PrivateChat.Agent.Service;

/// <summary>
/// 服务自己看控制台：现在的控制台是哪个会话、某个会话锁没锁、连接状态、登录时间。真服务问 Windows（<see cref="ConsoleSession"/>）；
/// 开发模式（--service-dev，测试钩子开着）给了 --test-desktop 时，控制台在不在、锁没锁按那个文件来（和工作进程看到的是同一份），
/// 这样重新锁屏、锁屏上按 Ctrl+Alt+Del 这些路径能测，又不会真的去锁开发用的电脑。
/// </summary>
internal interface IConsoleState
{
    uint ActiveId();
    ConsoleSession.SessionInfo Info(uint session);
}

internal sealed class WindowsConsoleState : IConsoleState
{
    public static readonly WindowsConsoleState Instance = new();
    public uint ActiveId() => ConsoleSession.ActiveId();
    public ConsoleSession.SessionInfo Info(uint session) => ConsoleSession.Info(session);
}

/// <summary>开发模式：按假的输入桌面文件（FileDesktopProbe 的格式）。登录时间还是问 Windows（文件里没有）。</summary>
internal sealed class FileConsoleState(string path) : IConsoleState
{
    public uint ActiveId()
    {
        var real = ConsoleSession.ActiveId();
        return Read(real) is { OwnSessionIsConsole: false } ? real + 1 : real;
    }

    public ConsoleSession.SessionInfo Info(uint session)
    {
        var real = ConsoleSession.Info(session);
        if (Read(session) is not { } s) return real;
        var lockState = s.Locked switch { true => ConsoleSession.LockState.Locked, false => ConsoleSession.LockState.Unlocked, _ => ConsoleSession.LockState.Unknown };
        return new ConsoleSession.SessionInfo(lockState, s.ConnectState, real.LogonTime);
    }

    private Session.DesktopSnapshot? Read(uint session)
    {
        try { return FileDesktopProbe.Parse(File.ReadAllText(path), session); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }
}

internal static class ConsoleState
{
    /// <summary>真服务一律问 Windows；只有开发模式、测试钩子开着、给了文件时才按文件。</summary>
    public static IConsoleState For(string? testDesktop)
        => SessionLauncher.CurrentUserOnly && testDesktop is { Length: > 0 } && SessionWorker.TestSeamsAllowed()
            ? new FileConsoleState(testDesktop) : WindowsConsoleState.Instance;
}
