using System.Text.Json;
using System.Text.Json.Nodes;
using PrivateChat.Agent.Session;

namespace PrivateChat.Agent.Platform;

// 这个文件不碰 Windows（测试项目把它直接编进去）。真电脑上看的那个是 SystemDesktopProbe.cs。

/// <summary>看一眼这台电脑现在的样子（desktop-watch 线程上调，一次一个线程）。</summary>
public interface IDesktopProbe
{
    DesktopSnapshot Snapshot();
}

/// <summary>一直是平常的桌面：测试画面、没给假的输入桌面文件时用（和以前一样，测试画面不查锁屏）。</summary>
public sealed class ConstantProbe(uint ownSession) : IDesktopProbe
{
    private readonly DesktopSnapshot _normal = DesktopSnapshot.Normal(ownSession);

    public DesktopSnapshot Snapshot() => _normal;
}

/// <summary>
/// 测试钩子（--service-dev --test-desktop 文件，只在工作进程认测试钩子时用）：每次都重新读这个 JSON 文件，
/// {"name":"Winlogon","locked":false,"console":true,"active":true,"loggedOn":true,"consent":false}。
/// 没写的按平常的桌面算（name Default、locked false、console / active / loggedOn true、consent false）；写成 null 的就是"问不到"
/// （name null = 打不开输入桌面，locked null = 问不到锁屏标志，active null = 问不到连接状态）。
/// console false 时控制台换成了别的会话；active false 时自己的会话断开了（loggedOn 也是 false 时算 Connected，没人登录的登录界面）。
/// 读不到、写到一半读到坏的：还用上一次读到的（一开始是平常的桌面）。
/// </summary>
public sealed class FileDesktopProbe(string path, uint ownSession) : IDesktopProbe
{
    private const int Active = 0, Connected = 1, Disconnected = 4;
    private readonly Lock _gate = new();
    private DesktopSnapshot _last = DesktopSnapshot.Normal(ownSession);

    /// <summary>假的输入桌面现在叫什么（键鼠线程的假 attacher 用：它也要知道现在不在 Default 上）。</summary>
    public string? InputDesktopName() => Snapshot().Name;

    public DesktopSnapshot Snapshot()
    {
        DesktopSnapshot next;
        try
        {
            next = Parse(File.ReadAllText(path), ownSession);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or FormatException)
        {
            lock (_gate) return _last;
        }
        lock (_gate) return _last = next;
    }

    /// <summary>解析文件内容（格式不对抛 JsonException / InvalidOperationException）。</summary>
    public static DesktopSnapshot Parse(string json, uint ownSession)
    {
        var o = JsonNode.Parse(json) as JsonObject ?? throw new JsonException("不是 JSON 对象");
        var console = Flag(o, "console") ?? false;
        var active = Flag(o, "active", whenMissing: true);
        var loggedOn = Flag(o, "loggedOn") ?? false;
        var name = o.TryGetPropertyValue("name", out var n) ? n?.GetValue<string>() : DesktopPolicy.DefaultDesktop;
        return new DesktopSnapshot(name, Flag(o, "locked", whenMissing: false), console, active, loggedOn, Flag(o, "consent", whenMissing: false) ?? false)
        {
            ActiveConsole = console ? ownSession : ownSession + 1,
            ConnectState = active switch { true => Active, null => -1, false => loggedOn ? Disconnected : Connected },
        };
    }

    /// <summary>没写这一项：whenMissing（不给时当 true：console、active、loggedOn）；写成 null：null。</summary>
    private static bool? Flag(JsonObject o, string key, bool? whenMissing = true)
        => o.TryGetPropertyValue(key, out var v) ? v?.GetValue<bool>() : whenMissing;
}
