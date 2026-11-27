using System.Text.Json;
using System.Text.Json.Nodes;
using PrivateChat.Agent.Session;

namespace PrivateChat.Agent.Platform;

// 这个文件不碰 Windows（测试项目把它直接编进去）。真电脑上看的那个是 SystemDesktopProbe.cs。

/// <summary>看一眼这台电脑现在的样子（desktop-watch 线程上调，一次一个线程）。</summary>
public interface IDesktopProbe
{
    DesktopSnapshot Snapshot();

    /// <summary>
    /// 调用这个线程现在挂着的桌面上，接收键鼠的那个窗口（前台窗口）和它是不是系统的 consent.exe 的。
    /// 真电脑上（SystemDesktopProbe）要在挂到那个桌面上的线程里调；假的按看到的那一份（最上面的窗口、ConsentRunning）。
    /// </summary>
    (nint Window, bool Consent) InputTarget(DesktopSnapshot seen) => (seen.TopWindow, seen.ConsentRunning);
}

/// <summary>
/// 真电脑上看到的几样拼成一份 <see cref="DesktopSnapshot"/>（SystemDesktopProbe 用；假的输入桌面文件也走这里，测试钩子和真电脑是一个规矩）。
/// infoState：WTSSessionInfoEx 里自己会话的连接状态（问不到是 -1，这时锁屏标志也问不到）。认界面只看它：问不到就认不出来（先暂停）。
/// "控制台换了会话"那条规则（<see cref="ConsoleOwnership"/>）另外要一个连接状态：WTSSessionInfoEx 问不到时单独再问一次
/// （connectState，WTSConnectState）。不然这一种查询出错，就会被当成"换了用户"结束这次远程。两样都问不到（-1）还是按那条规则算断开了，
/// 连着两次照样结束（那条规则是第 1 小步加的，0.8.13 没有）。
/// </summary>
public static class SystemSnapshot
{
    public static DesktopSnapshot Build(string? name, bool? locked, int infoState, Func<int> connectState,
        uint activeConsole, uint ownSession, bool loggedOn, bool consentForeground)
        => new(name, locked, activeConsole == ownSession, infoState switch { < 0 => null, 0 => true, _ => false }, loggedOn, consentForeground)
        {
            ActiveConsole = activeConsole,
            ConnectState = infoState >= 0 ? infoState : connectState(),
        };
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
/// info false（不写是 true）：WTSSessionInfoEx 问不到，锁屏标志、连接状态都按问不到算；active 还是单独问到的连接状态（"控制台换了会话"那条规则用）。
/// consentRunning：Winlogon 上最上面的窗口是系统的 consent.exe 的（不写是 false：走长的确认时间）。
/// physical：一个数，变了就算电脑前的人刚动了真的键鼠（见 Session/Presence.cs 的 FilePresence）。开发模式的服务也按这个文件看锁没锁（Service/ConsoleState.cs）。
/// 读不到、写到一半读到坏的：还用上一次读到的（一开始是平常的桌面）。
/// </summary>
public sealed class FileDesktopProbe(string path, uint ownSession) : IDesktopProbe
{
    private const int Active = 0, Connected = 1, Disconnected = 4;
    private readonly Lock _gate = new();
    private DesktopSnapshot _last = DesktopSnapshot.Normal(ownSession);

    private int _physical;

    /// <summary>假的输入桌面现在叫什么（键鼠线程的假 attacher 用：它也要知道现在不在 Default 上）。</summary>
    public string? InputDesktopName() => Snapshot().Name;

    /// <summary>文件里的 physical 计数（测试脚本加一 = 电脑前的人动了真的键鼠，见 Session/Presence.cs 的 FilePresence）；上一次读到的。</summary>
    public int PhysicalCount
    {
        get
        {
            Snapshot();
            lock (_gate) return _physical;
        }
    }

    public DesktopSnapshot Snapshot()
    {
        DesktopSnapshot next;
        int physical;
        try
        {
            var json = File.ReadAllText(path);
            next = Parse(json, ownSession);
            physical = JsonNode.Parse(json) is JsonObject o && o.TryGetPropertyValue("physical", out var p) && p is not null ? p.GetValue<int>() : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or FormatException)
        {
            lock (_gate) return _last;
        }
        lock (_gate)
        {
            _physical = physical;
            return _last = next;
        }
    }

    /// <summary>解析文件内容（格式不对抛 JsonException / InvalidOperationException）。</summary>
    public static DesktopSnapshot Parse(string json, uint ownSession)
    {
        var o = JsonNode.Parse(json) as JsonObject ?? throw new JsonException("不是 JSON 对象");
        var console = Flag(o, "console") ?? false;
        var active = Flag(o, "active", whenMissing: true);
        var loggedOn = Flag(o, "loggedOn") ?? false;
        var info = Flag(o, "info") ?? false;
        var name = o.TryGetPropertyValue("name", out var n) ? n?.GetValue<string>() : DesktopPolicy.DefaultDesktop;
        var locked = Flag(o, "locked", whenMissing: false);
        var state = active switch { true => Active, null => -1, false => loggedOn ? Disconnected : Connected };
        return SystemSnapshot.Build(name, info ? locked : null, info ? state : -1, () => state,
            console ? ownSession : ownSession + 1, ownSession, loggedOn, Flag(o, "consent", whenMissing: false) ?? false)
            with { ConsentRunning = Flag(o, "consentRunning", false) == true };
    }

    /// <summary>没写这一项：whenMissing（不给时当 true：console、active、loggedOn）；写成 null：null。</summary>
    private static bool? Flag(JsonObject o, string key, bool? whenMissing = true)
        => o.TryGetPropertyValue(key, out var v) ? v?.GetValue<bool>() : whenMissing;
}
