using PrivateChat.Agent.Platform;

namespace PrivateChat.Agent.Session;

// 这个文件不碰 Windows（测试项目把它直接编进去）。真电脑上的是 Platform/RawInputPresence.cs。

/// <summary>
/// 电脑前的人有没有动真的键盘鼠标（远程注入的不算）。desktop-watch 每次看之前问一声 <see cref="LastPhysicalAt"/>。
/// Available：看得到（建起来了）；CoversLogonUi：锁屏的密码框（Winlogon 上的 LogonUI）上的也看得到。
/// </summary>
public interface IPresenceSource : IDisposable
{
    /// <summary>最近一次真的键鼠是什么时候（Environment.TickCount64 上的毫秒；还没有过是 null）。</summary>
    long? LastPhysicalAt { get; }
    bool Available { get; }
    bool CoversLogonUi { get; }
}

/// <summary>看不到（测试画面、键鼠只写日志的时候）。</summary>
public sealed class NoPresence : IPresenceSource
{
    public long? LastPhysicalAt => null;
    public bool Available => false;
    public bool CoversLogonUi => false;
    public void Dispose() { }
}

/// <summary>测试钩子：假的输入桌面文件里的 physical 计数变了，就算电脑前的人刚动了键鼠（锁屏的密码框上的也算看得到）。</summary>
public sealed class FilePresence(FileDesktopProbe probe, Func<long>? clock = null) : IPresenceSource
{
    private readonly Func<long> _clock = clock ?? (() => Environment.TickCount64);
    private readonly Lock _gate = new();
    private int? _seen;
    private long? _at;

    public long? LastPhysicalAt
    {
        get
        {
            var count = probe.PhysicalCount;
            lock (_gate)
            {
                if (_seen is { } seen && count != seen) _at = _clock();
                _seen = count;
                return _at;
            }
        }
    }

    public bool Available => true;
    public bool CoversLogonUi => true;
    public void Dispose() { }
}
