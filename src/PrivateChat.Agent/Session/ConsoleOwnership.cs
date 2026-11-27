namespace PrivateChat.Agent.Session;

// 这个文件不碰 Windows（测试项目把它直接编进去）。

/// <summary>
/// 服务模式：工作进程是在控制台会话（电脑前那个人的会话）里起的。快速切换用户、有人用远程桌面接管了这个会话之后，
/// 控制台换成了别的会话，工作进程还留在旧会话里：再远程下去就不知道在操作谁的东西了（剪贴板也会转给现在控制台上的人），所以结束这次远程。
/// 每秒看一次（<see cref="Lost"/>）：控制台不是自己的会话、或者自己的会话既不是 Active 也不是 Connected（断开了、问不到），连着两次才算（切换时会闪一下）；
/// 控制台会话号是 0xFFFFFFFF（正在切换）的那一次不算，也不清零。
/// Connected 是控制台上没人登录（登录界面）：和 0.8.13 一样不结束，停在"安全桌面"的遮罩上，有人在这个会话里登录后接着远程（登录界面放第二期）。
/// </summary>
internal sealed class ConsoleOwnership(uint ownSession)
{
    /// <summary>WTSGetActiveConsoleSessionId 在切换的一瞬间给的值。</summary>
    public const uint NoSession = 0xFFFFFFFF;
    /// <summary>WTS_CONNECTSTATE_CLASS 的 WTSActive。</summary>
    public const int Active = 0;
    /// <summary>WTS_CONNECTSTATE_CLASS 的 WTSConnected：控制台上没人登录时就是这个。</summary>
    public const int Connected = 1;

    private int _strikes;

    public uint Session => ownSession;

    /// <summary>activeConsole：现在的控制台会话号；connectState：自己会话的连接状态（问不到时 -1，算断开了）。连着两次不对时返回 true。</summary>
    public bool Lost(uint activeConsole, int connectState)
    {
        if (activeConsole == NoSession) return _strikes >= 2;
        _strikes = activeConsole != ownSession || connectState is not (Active or Connected) ? _strikes + 1 : 0;
        return _strikes >= 2;
    }

    /// <summary>
    /// 服务转剪贴板之前看的：界面进程（读写剪贴板的那个）、工作进程都在现在的控制台会话里才转。
    /// 换了用户之后，新用户的剪贴板不能交给上一个人的这次远程，这次远程也不能往新用户的剪贴板里写。
    /// </summary>
    public static bool OwnsClipboard(uint helperSession, uint workerSession, uint activeConsole)
        => workerSession != NoSession && helperSession == workerSession && workerSession == activeConsole;
}

// 会话号和对端一起读取。每次连接或断开都唤醒等待者，再核对是不是当时选中的会话。
internal sealed class ConsoleHelper<T> where T : class
{
    private readonly Lock _gate = new();
    private uint _session = ConsoleOwnership.NoSession;
    private T? _peer;
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal (uint Session, T? Peer, Task Changed) Current
    {
        get { lock (_gate) return (_session, _peer, _changed.Task); }
    }

    internal void Attach(uint session, T? peer)
    {
        lock (_gate)
        {
            _session = peer is null ? ConsoleOwnership.NoSession : session;
            _peer = peer;
            _changed.TrySetResult();
            _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    internal async Task<(T Peer, Task Changed)> WaitAsync(uint session, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var current = Current;
            if (current.Session == session && current.Peer is { } peer) return (peer, current.Changed);
            await current.Changed.WaitAsync(ct);
        }
    }
}
