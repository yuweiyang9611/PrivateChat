using System.Collections.Concurrent;
using PrivateChat.Agent.Platform;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent.Input;

// 这个文件不碰 Windows（测试项目把它直接编进去）。

/// <summary>
/// 交给键鼠线程的一个输入。Generation：收到时桌面状态的代数（之后换了控制端、进了锁屏就对不上了，丢掉）。
/// Epoch、FenceOpen：收到时是第几段、围栏开没开（服务模式跟着安全桌面走时用；普通模式固定是 (0, true)）。
/// </summary>
public sealed record InputItem(ControlFrame Frame, int Generation, int Epoch = 0, bool FenceOpen = true);

/// <summary>键鼠线程发一个输入的结果。</summary>
public enum InputApplied
{
    /// <summary>发出去了，系统也全收下了（不用发的也算）。</summary>
    Sent,
    /// <summary>SendInput 没全收下（多半是这个线程不在输入桌面上）。</summary>
    Failed,
    /// <summary>落在不让远程操作的窗口上（管理员权限的窗口），挡掉了没发。文字的话剩下的段也不发了。</summary>
    Blocked,
}

/// <summary>
/// 服务模式：键鼠在一个单独的线程（remote-input）上注入，不再在收数据的线程池线程上注入。
/// 这个线程跟着输入桌面切（SetThreadDesktop 只管调用它的线程，线程池的线程不能切）：给了 <see cref="Target"/> 时，每个输入之前先挂到
/// 现在允许操作的那个桌面上（UAC、Ctrl+Alt+Del、锁屏），挂不上、不允许就丢掉这个输入，回到原来的桌面；没给时只认平常的桌面，和 0.8.13 一样。
/// - 收数据的线程只管 <see cref="Post"/>，从不等。这个线程注入时要拿桌面状态那把锁（gateLock），拿着那把锁的人也只调
///   <see cref="Post"/>、<see cref="RequestReleaseAll"/>，不会等这个线程，所以不会互相等死。
/// - 每个输入：先在锁里问一声 <see cref="Target"/>，锁外挂到那个桌面上（挂不上就丢掉、请桌面那边再看一次）；
///   再 lock(gateLock){ canApply 说不行就丢掉（它还要对一次这个线程现在挂着的桌面）；行就 apply }。apply 只是 SendInput，不等任何东西；结果见 <see cref="InputApplied"/>。
/// - 文字按最多 32 个 UTF-16 码元一段发（一次 SendInput 最多 64 个事件），回车、Tab 单独一段；段与段之间放开锁、再看一次还能不能发。
///   先看窗口、再 SendInput 的空子（管理员权限的窗口正好这时弹到前台）一次最多漏过去一段：不带回车、Tab 的一截字，或者一个回车 / Tab，
///   打进去的一行字自己不会被提交。有一段被挡掉了，这段文字剩下的都不发。
/// - 队列最多 4096 个。满了：移动换掉队尾那个移动（队尾不是移动就丢掉）；松开、全部松开变成"排着的处理完以后全部松开"；
///   按下、滚轮、特殊键丢掉；文字丢掉并触发 <see cref="Overflowed"/>（告诉控制端没打完）；一直满着 2 秒触发 <see cref="Stuck"/>（结束这次远程）。
/// - 排着的文字另外有个上限（<see cref="TextBudget"/> 个 UTF-16 码元，正在打的那段不算）：控制端发得比这边打得快时，后来的文字丢掉、
///   触发 <see cref="Overflowed"/>，不会越排越多（以前在收数据的线程上打字，TCP 自己会让对方慢下来）。
/// - <see cref="RequestReleaseAll"/>：设个标志、叫醒线程，下一个输入之前先全部松开。不看控制模式、控制端在不在、会话是不是在收尾
///   （和以前的全部松开一样），但只在允许的桌面上发（allowDesktop：Default；再加上 <see cref="Target"/> 说的那个）；没送进去的松开还记着，之后挂上允许的桌面时再发。
/// - 排得深过 32 个时，连着的移动只留最后一个；别的都按收到的顺序来。
/// - 连着发了 <see cref="GiveWayAfterMs"/>（长文字一段接一段、排着的一个接一个，锁外几乎不停）就在锁外停 1 ms：这把锁不排队，
///   刚放开的线程马上又能拿到，等着它的 desktop-watch 会一直拿不到（一次要等一百毫秒上下），gate 就可能因为太久没看误停。
/// - <see cref="Complete"/>：等线程退出（最多给的时间，SendInput 卡住了就不等了），之后 Post 的都丢掉。
/// </summary>
public sealed class InputPump
{
    public const string ThreadName = "remote-input";
    public const int Capacity = 4096;
    public const int TextChunk = 32;
    /// <summary>排着的文字最多这么多个 UTF-16 码元（一段文字最长 1 MB，大约 2 MB 内存）。排着的没有文字时，再长的一段也收下。</summary>
    public const int TextBudget = RemoteFrames.MaxTextBytes;
    public const int CoalesceDepth = 32;
    public const int StuckMs = 2000;
    /// <summary>全部松开没发出去（不在允许的桌面上、SendInput 没全收下）：隔这么久再试。</summary>
    public const int RetryMs = 200;
    /// <summary>连着发了这么久就在锁外停一下，让等这把锁的（desktop-watch）进来。</summary>
    public const int GiveWayAfterMs = 25;

    private static readonly ControlFrame ReleaseFrame = new ControlFrame.ReleaseAll();

    /// <summary>队列里的一格：队列满了时最后那个移动能换成新的（这个线程已经取走了就算丢掉）。</summary>
    private sealed class Slot(InputItem item)
    {
        public InputItem Item = item;
    }

    private readonly Func<IDesktopAttacher> _attacherFactory;
    private readonly object _gateLock;
    private readonly Func<InputItem, string?, bool> _canApply;
    private readonly Func<ControlFrame, InputApplied> _apply;
    private readonly Action _recheck;
    private readonly Func<string, bool> _allowDesktop;

    private readonly ConcurrentQueue<Slot> _queue = new();
    /// <summary>排着的个数：先加再入队、出队后再减，只会比队列里的多，不会少。</summary>
    private int _count;
    /// <summary>排着的文字有多少个 UTF-16 码元：同上，先加再入队、出队后再减。</summary>
    private int _textQueued;
    private readonly AutoResetEvent _wake = new(false);
    private Thread? _thread;
    private volatile bool _completed;

    // Post 那边的状态，只在 _post 锁里改。线程退出时拿同一把锁停止接收。
    private readonly Lock _post = new();
    private Slot? _tail;
    private long _fullSince = -1;
    private bool _stuck;
    private bool _textDropNoticed;

    /// <summary>RequestReleaseAll：下一个输入之前先全部松开。</summary>
    private volatile bool _releaseNow;
    /// <summary>队列满时丢掉过松开：排着的处理完以后全部松开（先松的话，排在前面的按下会在松开之后才按下去，卡住）。</summary>
    private volatile bool _releaseWhenDrained;
    // 下面三个只有这个线程碰：全部松开还欠着（隔 RetryMs 再试）、什么时候再试、"先等一下"说过没有
    private bool _releaseOwed;
    private long _retryAt;
    private bool _releaseDeferred;
    /// <summary>从什么时候起连着在发（-1 = 刚歇过）。只有这个线程碰。</summary>
    private long _busySince = -1;

    /// <summary>毫秒时钟（测试换成假的）。</summary>
    internal Func<long> Now { get; init; } = () => Environment.TickCount64;

    /// <summary>连着发了一阵，在锁外停一下（测试换成记数的）。</summary>
    internal Action GiveWay { get; init; } = static () => Thread.Sleep(1);

    /// <summary>
    /// 拿着 gateLock 调：现在允许在哪个桌面上注入（Default、Winlogon……；null = 哪里都不行）。给了的话每个输入之前这个线程先挂过去，
    /// 不允许时回到原来的桌面（留在 Default 上时 Windows 自己就不让它点安全桌面）。不给（null）= 不切桌面，和 0.8.13 一样。
    /// </summary>
    public Func<string?>? Target { get; init; }

    /// <summary>
    /// 锁外、每个输入（和每次全部松开）之前、挂上桌面以后调（可以等一会儿：看一眼现在的样子、问服务）：返回 false 就丢掉这个输入
    /// （全部松开就先欠着）。不给 = 都行。
    /// </summary>
    public Func<InputItem, bool>? BeforeApply { get; init; }

    private static readonly InputItem ReleaseItem = new(new ControlFrame.ReleaseAll(), int.MinValue);

    /// <summary>
    /// 拿着 gateLock 调：全部松开能不能在这个线程现在挂着的桌面上发（第二个参数：现在允许操作的桌面，<see cref="Target"/> 给的）。
    /// 给了 <see cref="Target"/> 时一定要给：挂上之后再在锁里对一次，不允许的先欠着（松开也可能把撤销之前按下的那一下点完）。
    /// </summary>
    public Func<string?, string?, bool>? ReleaseAllowed { get; init; }

    /// <summary>已经取走的文字格子里换成这个（别让队尾的格子一直留着打过的字，可能是密码）。</summary>
    private static readonly InputItem Consumed = new(new ControlFrame.ReleaseAll(), int.MinValue);

    /// <summary>队列满了、或者排着的文字太多了，丢掉了一段文字（又收下一个输入之前只说一次）。在调 Post 的线程上触发。</summary>
    public event Action? Overflowed;
    /// <summary>队列一直满着 2 秒（这个线程卡住了）：只触发一次。在调 Post 的线程上触发。</summary>
    public event Action? Stuck;
    /// <summary>处理一个输入时出了意外的错（这个输入算了，接着处理下一个）。在这个线程上触发。</summary>
    public event Action<Exception>? Error;
    /// <summary>写日志用的说明（全部松开先等一下、补发出去了）。在这个线程上触发。</summary>
    public event Action<string>? Note;

    /// <param name="attacherFactory">在这个线程上调：这个线程挂在哪个桌面上（只能在建它的线程上用）。</param>
    /// <param name="gateLock">桌面状态那把锁：每个输入拿着它看能不能发、发出去。</param>
    /// <param name="canApply">拿着锁调：这个输入现在还能不能发（第二个参数是这个线程挂着的桌面）。</param>
    /// <param name="apply">拿着锁调：发出去（只是 SendInput，不能等东西）；ReleaseAll 是全部松开。</param>
    /// <param name="recheck">SendInput 没全收下：请桌面那边马上再看一次（多半是输入桌面换了）。</param>
    /// <param name="allowDesktop">全部松开只在这些桌面上发。</param>
    public InputPump(Func<IDesktopAttacher> attacherFactory, object gateLock, Func<InputItem, string?, bool> canApply,
        Func<ControlFrame, InputApplied> apply, Action recheck, Func<string, bool> allowDesktop)
    {
        _attacherFactory = attacherFactory;
        _gateLock = gateLock;
        _canApply = canApply;
        _apply = apply;
        _recheck = recheck;
        _allowDesktop = allowDesktop;
    }

    /// <summary>没有送到的输入，每个只记一次。连续鼠标移动合并到最新位置属于正常投递。</summary>
    public event Action? Dropped;

    /// <summary>排着还没处理的个数。</summary>
    public int Pending => Math.Max(0, Volatile.Read(ref _count));

    /// <summary>这个线程还在不在跑。</summary>
    public bool Running => _thread is { IsAlive: true };

    public void Start()
    {
        if (_thread is not null) throw new InvalidOperationException("键鼠线程已经起来了");
        // MTA，不建窗口、不装钩子：以后要 SetThreadDesktop（有窗口、钩子的线程切不过去）
        var thread = new Thread(Run) { IsBackground = true, Name = ThreadName };
        if (OperatingSystem.IsWindows()) thread.SetApartmentState(ApartmentState.MTA);
        _thread = thread;
        thread.Start();
    }

    /// <summary>
    /// 排一个输入，从不等。返回 false = 丢掉了（队列满了的按下、滚轮、特殊键、文字，排着的文字太多时的文字，或者已经 <see cref="Complete"/> 了）；
    /// 满了时换掉了队尾的移动、松开变成了全部松开都算 true。
    /// </summary>
    public bool Post(InputItem item)
    {
        bool queued, textDropped, stuck;
        lock (_post) queued = TryPostLocked(item, out textDropped, out stuck);
        if (queued) Wake();
        else ReportDrop();
        if (textDropped) Overflowed?.Invoke();
        if (stuck) Stuck?.Invoke();
        return queued;
    }

    private bool TryPostLocked(InputItem item, out bool textDropped, out bool stuck)
    {
        textDropped = stuck = false;
        if (_completed) return false;
        var text = item.Frame is ControlFrame.Text t ? t.Value.Length : 0;
        if (Volatile.Read(ref _count) < Capacity)
        {
            var textQueued = Volatile.Read(ref _textQueued);
            if (text > 0 && textQueued > 0 && textQueued + text > TextBudget)
            {
                if (!_textDropNoticed) _textDropNoticed = textDropped = true;
                return false;
            }
            var slot = new Slot(item);
            Interlocked.Increment(ref _count);
            if (text > 0) Interlocked.Add(ref _textQueued, text);
            _queue.Enqueue(slot);
            _tail = slot;
            _fullSince = -1;
            _textDropNoticed = false;
            return true;
        }

        var now = Now();
        if (_fullSince < 0) _fullSince = now;
        else if (!_stuck && now - _fullSince >= StuckMs) _stuck = stuck = true;
        switch (item.Frame)
        {
            case ControlFrame.MouseMove when _tail is { } tail:
                var previous = Volatile.Read(ref tail.Item);
                return previous.Frame is ControlFrame.MouseMove &&
                    ReferenceEquals(Interlocked.CompareExchange(ref tail.Item, item, previous), previous);
            case ControlFrame.Key { Down: false } or ControlFrame.MouseButton { Down: false } or ControlFrame.ReleaseAll:
                _releaseWhenDrained = true;
                return true;
            case ControlFrame.Text when !_textDropNoticed:
                _textDropNoticed = textDropped = true;
                break;
        }
        return false;
    }

    /// <summary>下一个输入之前先全部松开（换了控制端、进了锁屏、会话收尾）。从不等，拿着 gateLock 也能调。</summary>
    public void RequestReleaseAll()
    {
        _releaseNow = true;
        Wake();
    }

    /// <summary>
    /// 不再收新的输入，等这个线程把要全部松开的松开、退出。返回 false = 给的时间里没退出（SendInput 卡住了），不等它了。
    /// </summary>
    public bool Complete(TimeSpan timeout)
    {
        lock (_post) _completed = true;
        Wake();
        var thread = _thread;
        if (thread is null) DiscardPending();
        return thread is null || thread == Thread.CurrentThread || thread.Join(timeout);
    }

    private void Wake()
    {
        try
        {
            _wake.Set();
        }
        catch (ObjectDisposedException)
        {
            // 线程已经退出了
        }
    }

    private void Run()
    {
        IDesktopAttacher? attacher = null;
        try
        {
            attacher = _attacherFactory();
            while (true)
            {
                if (_releaseNow || (_releaseOwed && Now() >= _retryAt)) Guarded(attacher, null);
                if (_completed) break;
                if (TryTake(out var item))
                {
                    Guarded(attacher, item);
                    continue;
                }
                if (_releaseWhenDrained)
                {
                    _releaseWhenDrained = false;
                    Guarded(attacher, null);
                    continue;
                }
                _busySince = -1;
                _wake.WaitOne(_releaseOwed ? (int)Math.Clamp(_retryAt - Now(), 1, RetryMs) : Timeout.Infinite);
            }
        }
        catch (Exception ex)
        {
            Report(ex);
        }
        finally
        {
            lock (_post) _completed = true;
            DiscardPending();
            try
            {
                attacher?.Dispose();
            }
            catch (Exception ex)
            {
                Report(ex);
            }
            _wake.Dispose();
        }
    }

    /// <summary>处理一个输入（null = 全部松开）；出了意外的错只报出去，接着处理下一个。</summary>
    private void Guarded(IDesktopAttacher attacher, InputItem? item)
    {
        try
        {
            if (item is null) Release(attacher);
            else Process(item, attacher);
        }
        catch (Exception ex)
        {
            if (item is not null) ReportDrop();
            Report(ex);
        }
    }

    private void Report(Exception ex)
    {
        try
        {
            Error?.Invoke(ex);
        }
        catch (Exception)
        {
            // 写日志出错也不能让这个线程停下
        }
    }

    private void ReportDrop()
    {
        try { Dropped?.Invoke(); }
        catch (Exception ex) { Report(ex); }
    }

    private void DiscardPending()
    {
        while (_queue.TryDequeue(out var slot))
        {
            Take(slot);
            ReportDrop();
        }
    }

    private InputItem Take(Slot slot)
    {
        var item = Interlocked.Exchange(ref slot.Item, Consumed);
        if (item.Frame is ControlFrame.Text t) Interlocked.Add(ref _textQueued, -t.Value.Length);
        // 先归还文字预算，再公布空出来的队位。
        Interlocked.Decrement(ref _count);
        return item;
    }

    private bool TryTake(out InputItem item)
    {
        item = null!;
        if (!_queue.TryDequeue(out var slot)) return false;
        item = Take(slot);
        // 排得深了（这边跟不上）：连着的移动只留最后一个
        while (item.Frame is ControlFrame.MouseMove && Volatile.Read(ref _count) > CoalesceDepth
               && _queue.TryPeek(out var next) && Volatile.Read(ref next.Item).Frame is ControlFrame.MouseMove
               && _queue.TryDequeue(out var taken))
        {
            item = Take(taken);
        }
        return true;
    }

    private void Process(InputItem item, IDesktopAttacher attacher)
    {
        switch (item.Frame)
        {
            case ControlFrame.ReleaseAll:
                // 控制端自己要的全部松开（失焦）：排在前面的按下处理完了再松；和以前一样不看控制模式
                Release(attacher);
                break;
            case ControlFrame.Text t:
                SendText(item, t.Value, attacher);
                break;
            default:
                if (!Apply(item, item.Frame, attacher)) ReportDrop();
                break;
        }
    }

    /// <summary>拿着锁看一眼还能不能发，能就发。返回 true = 发出去了，系统也全收下了（不让发、挡掉了、没送进去都是 false）。</summary>
    private bool Apply(InputItem item, ControlFrame frame, IDesktopAttacher attacher)
    {
        // 连着发了一阵：先在锁外停一下，让等这把锁的 desktop-watch 进来看一眼
        var now = Now();
        if (_busySince < 0) _busySince = now;
        else if (now - _busySince >= GiveWayAfterMs)
        {
            GiveWay();
            _busySince = Now();
        }
        var up = frame is ControlFrame.Key { Down: false } or ControlFrame.MouseButton { Down: false };
        if (Target is not null && !Follow(attacher))
        {
            // 没挂上（输入桌面刚换了、不让去）：这个输入丢掉；松开的话按着的那个还记着，过一会儿全部松开再发
            if (up) Owe();
            return false;
        }
        if (BeforeApply is { } before && !before(item))
        {
            if (up) Owe();
            return false;
        }
        InputApplied result;
        lock (_gateLock)
        {
            if (!_canApply(item, attacher.Current))
            {
                // 不让发的松开：按着的那个还记着（InputController 没动），等确认了能发的界面上全部松开再发
                if (up && Target is not null) Owe();
                return false;
            }
            result = _apply(frame);
        }
        if (result != InputApplied.Failed) return result == InputApplied.Sent;
        _recheck();
        // 松开没送进去：InputController 还记着，过一会儿（挂上允许的桌面时）全部松开再发
        if (frame is ControlFrame.Key { Down: false } or ControlFrame.MouseButton { Down: false } or ControlFrame.SpecialKey) Owe();
        return false;
    }

    /// <summary>
    /// 挂到 <see cref="Target"/> 说的桌面上（锁里问、锁外切：SetThreadDesktop 不在锁里做）。返回 false = 现在哪里都不让发（回到原来的桌面），
    /// 或者输入桌面不是那个、挂不上（请桌面那边马上再看一次）。挂上之后到 SendInput 之间输入桌面又换了的话，canApply 里对的
    /// "这个线程挂着的桌面"和 gate 的对不上，或者 SendInput 送不进去，一样不会落到别的桌面上。
    /// </summary>
    private bool Follow(IDesktopAttacher attacher)
    {
        string? target;
        lock (_gateLock) target = Target!();
        if (target is null)
        {
            attacher.ReturnToOriginal();
            return false;
        }
        if (attacher.EnsureAttached(n => SameDesktop(n, target)) && SameDesktop(attacher.Current, target)) return true;
        _recheck();
        return false;
    }

    private static bool SameDesktop(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 文字一段一段发；中途不让发了（换了控制端、进了锁屏）、挡掉了（管理员权限的窗口到了前台）或者没送进去，
    /// 剩下的都不发（不留中间缺一截的字）。
    /// </summary>
    private void SendText(InputItem item, string text, IDesktopAttacher attacher)
    {
        for (var i = 0; i < text.Length;)
        {
            var n = ChunkLength(text, i);
            if (i > 0)
            {
                if (_releaseNow) Release(attacher);
                if (_completed) { ReportDrop(); return; }
            }
            if (!Apply(item, new ControlFrame.Text(text.Substring(i, n)), attacher))
            {
                ReportDrop();
                return;
            }
            i += n;
        }
    }

    /// <summary>
    /// 从 start 起的这一段有多长：最多 <see cref="TextChunk"/> 个码元，一对代理项（表情符号这类）不拆到两段里；
    /// 回车、Tab 单独一段（先看窗口再发的空子里漏过去的一段，不会自己把打进去的一行提交掉）。
    /// </summary>
    internal static int ChunkLength(string text, int start)
    {
        if (text[start] is '\n' or '\t') return 1;
        var max = Math.Min(TextChunk, text.Length - start);
        var n = 1;
        while (n < max && text[start + n] is not ('\n' or '\t')) n++;
        if (n == TextChunk && char.IsHighSurrogate(text[start + n - 1])) n--;
        return n;
    }

    private void Release(IDesktopAttacher attacher)
    {
        _releaseNow = false;
        // 允许操作的安全桌面上也能全部松开（按着 Ctrl 进了 UAC 提示，在那上面松开）；平常的桌面上看 ReleaseAllowed（现在确实是平常的桌面才行）。
        // 哪里都不让操作了：先回到原来的桌面（别留在 Winlogon 上）
        string? target = null;
        if (Target is { } current)
        {
            lock (_gateLock) target = current();
            if (target is null) attacher.ReturnToOriginal();
        }
        if (!attacher.EnsureAttached(n => _allowDesktop(n) || (target is not null && SameDesktop(n, target))))
        {
            Defer($"全部松开先等一下：{attacher.Problem ?? "这个线程不在输入桌面上"}");
            return;
        }
        if (Target is not null && BeforeApply is { } before && !before(ReleaseItem))
        {
            Defer("全部松开先等一下：现在这个界面上不能发");
            return;
        }
        bool sent;
        lock (_gateLock)
        {
            // 挂上以后在锁里再对一次：输入桌面就是挂着的这个、现在还允许在这里松开（EnsureAttached 在已经挂着时不问 allow）
            if (ReleaseAllowed is { } allowed && !allowed(attacher.Current, Target?.Invoke()))
            {
                Defer("全部松开先等一下：现在这个界面上不能发");
                return;
            }
            sent = _apply(ReleaseFrame) != InputApplied.Failed;
        }
        if (sent)
        {
            _releaseOwed = false;
            if (_releaseDeferred)
            {
                _releaseDeferred = false;
                RaiseNote("全部松开补发出去了");
            }
            return;
        }
        _recheck();
        Defer("全部松开没全送进去，过一会儿再发");
    }

    private void Defer(string note)
    {
        Owe();
        if (_releaseDeferred) return;
        _releaseDeferred = true;
        RaiseNote(note);
    }

    private void Owe()
    {
        _releaseOwed = true;
        _retryAt = Now() + RetryMs;
    }

    private void RaiseNote(string note)
    {
        try
        {
            Note?.Invoke(note);
        }
        catch (Exception)
        {
            // 同 Report
        }
    }
}
