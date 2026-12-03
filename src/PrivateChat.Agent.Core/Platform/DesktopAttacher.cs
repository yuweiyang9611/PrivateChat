namespace PrivateChat.Agent.Platform;

// 这个文件不碰 Windows（测试项目把它直接编进去）。真切桌面的那个是 InputDesktop.cs 里的 DesktopFollower。

/// <summary>
/// 一个线程挂在哪个桌面上、要不要跟着输入桌面切过去。只能在建它的那个线程上用（SetThreadDesktop 管的是调用的线程）。
/// 服务模式的键鼠线程（remote-input）现在只用它看"输入桌面是不是自己挂着的那个"（只允许 Default，不切过去）；以后跟随安全桌面时才真切。
/// </summary>
public interface IDesktopAttacher : IDisposable
{
    /// <summary>这个线程现在挂着的桌面的名字。</summary>
    string? Current { get; }

    /// <summary>上一次没跟上的原因；跟上了就清掉。</summary>
    string? Problem { get; }

    /// <summary>
    /// 跟上现在的输入桌面。true = 线程已经在输入桌面上（<see cref="Current"/> 是它的名字）；
    /// false = 没跟上（打不开、不允许、切不过去），线程还在原来的桌面上，原因在 <see cref="Problem"/>。
    /// allow：只切到允许的桌面；输入桌面就是现在挂着的那个时不问。
    /// </summary>
    bool EnsureAttached(Func<string, bool>? allow = null);

    /// <summary>回到线程原来的桌面。</summary>
    void ReturnToOriginal();
}

/// <summary>
/// 键鼠只写日志（DryRunInputSink）、测试画面时用：不碰 SetThreadDesktop，只记下"切到过"哪些桌面。
/// 输入桌面叫什么由 inputDesktop 说（不给就一直是 Default）。
/// </summary>
public sealed class FakeDesktopAttacher(Func<string?>? inputDesktop = null) : IDesktopAttacher
{
    private const string Original = "Default";
    private readonly List<string> _attached = [];

    public string? Current { get; private set; } = Original;
    public string? Problem { get; private set; }

    /// <summary>切到过的桌面（按顺序；回到原来的桌面不算）。</summary>
    public IReadOnlyList<string> Attached
    {
        get
        {
            lock (_attached) return [.. _attached];
        }
    }

    public bool EnsureAttached(Func<string, bool>? allow = null)
    {
        var name = inputDesktop is null ? Original : inputDesktop();
        if (name is null)
        {
            Problem = "测试：输入桌面打不开";
            return false;
        }
        if (string.Equals(name, Current, StringComparison.OrdinalIgnoreCase))
        {
            Problem = null;
            return true;
        }
        if (allow is not null && !allow(name))
        {
            Problem = $"不允许切到桌面 {name}";
            return false;
        }
        lock (_attached) _attached.Add(name);
        Current = name;
        Problem = null;
        return true;
    }

    public void ReturnToOriginal() => Current = Original;

    public void Dispose() => Current = Original;
}
