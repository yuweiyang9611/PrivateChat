using System.Runtime.InteropServices;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent.Platform;

/// <summary>
/// 一次远程的显示器电源请求状态机（SetThreadExecutionState 按调用线程生效，所有调用必须落在同一线程）。
/// 纯状态机供单元测试同步调用；运行时由 <see cref="SessionDisplayPowerHost"/> 在独立的持久线程上驱动，
/// 即使采集线程卡在显卡驱动里，断连、锁屏或会话退出也能可靠释放持续请求。
/// </summary>
internal sealed class SessionDisplayPower(Func<uint, uint> setState, Action? onWake = null) : IDisposable
{
    internal const uint Continuous = 0x80000000, SystemRequired = 1, DisplayRequired = 2;
    internal const int WakeIntervalMs = 5000;
    internal const int RetryIntervalMs = 1000;
    private volatile bool _holding;
    private long _nextWake;
    private long _nextHoldAttempt;

    internal bool Holding => _holding;

    internal const int DisplayKeepAwakeInputWindowMs = 120_000;
    internal static bool IsViewerInput(RemoteSessionMode mode, ControlFrame? frame) =>
        mode == RemoteSessionMode.Control && frame is ControlFrame.MouseMove or ControlFrame.MouseButton or ControlFrame.Wheel
            or ControlFrame.Key or ControlFrame.SpecialKey or ControlFrame.Text;

    internal static bool HasRecentViewerInput(long last, long now)
        => last != long.MinValue && unchecked(now - last) is >= 0 and < DisplayKeepAwakeInputWindowMs;

    public void Update(bool active, bool normalDesktop, bool captureDenied, long now)
    {
        if (!active || !normalDesktop)
        {
            Clear();
            return;
        }
        if (!_holding && now >= _nextHoldAttempt)
        {
            _nextHoldAttempt = now + RetryIntervalMs;
            _holding = setState(Continuous | SystemRequired | DisplayRequired) != 0;
        }
        if (captureDenied && now >= _nextWake)
        {
            _nextWake = now + WakeIntervalMs;
            setState(DisplayRequired);
            onWake?.Invoke();
        }
    }

    public void Clear()
    {
        if (_holding && setState(Continuous) != 0) _holding = false;
        _nextHoldAttempt = 0;
    }

    public void Dispose() => Clear();

    [DllImport("kernel32.dll")]
    internal static extern uint SetThreadExecutionState(uint flags);
}

/// <summary>
/// 用独立持久线程成对执行 <see cref="SessionDisplayPower"/>：
/// 采集线程只投递最新状态，从不阻塞；超过 <see cref="StaleMs"/> 没收到更新（如采集线程卡在驱动里）自动释放，
/// 会话结束时 <see cref="Dispose"/> 立即唤醒并在同一线程清理后退出。
/// </summary>
internal sealed class SessionDisplayPowerHost : IDisposable
{
    internal const int StaleMs = 5000;
    private readonly object _gate = new();
    private readonly SessionDisplayPower _power;
    private readonly Func<long> _clock;
    private readonly int _staleMs;
    private readonly Action<Exception>? _onError;
    private readonly Thread _thread;
    private bool _active;
    private bool _normalDesktop;
    private bool _captureDenied;
    private long _updatedAt = long.MinValue;
    private long _lastNow;
    private bool _dirty;
    private bool _disposed;

    public SessionDisplayPowerHost(Func<uint, uint> setState, Func<long>? clock = null, int staleMs = StaleMs,
        Action? onWake = null, Action<Exception>? onError = null)
    {
        _power = new SessionDisplayPower(setState, onWake);
        _clock = clock ?? (() => Environment.TickCount64);
        _staleMs = Math.Max(50, staleMs);
        _onError = onError;
        _thread = new Thread(Run) { IsBackground = true, Name = "display-power" };
        _thread.Start();
    }

    public static SessionDisplayPowerHost? ForScreen(bool realScreen, Action? onWake = null)
        => realScreen && OperatingSystem.IsWindows() ? new(SessionDisplayPower.SetThreadExecutionState, onWake: onWake) : null;

    public void Update(bool active, bool normalDesktop, bool captureDenied, long now)
    {
        lock (_gate)
        {
            if (_disposed) return;
            var clockNow = _clock();
            var refreshOnly = !captureDenied && !_captureDenied && _active == active && _normalDesktop == normalDesktop
                && _power.Holding == (active && normalDesktop) && _updatedAt != long.MinValue && clockNow - _updatedAt < _staleMs / 3;
            _lastNow = now;
            _updatedAt = clockNow;
            // 原来那次 Wait 到期时会在同一把锁里重算期限。申请没成功时仍叫醒线程，让它按期再试。
            if (refreshOnly) return;
            _active = active;
            _normalDesktop = normalDesktop;
            _captureDenied = captureDenied;
            _dirty = true;
            Monitor.Pulse(_gate);
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            if (_disposed || (!_active && !_normalDesktop && !_captureDenied && _updatedAt == long.MinValue)) return;
            _active = false;
            _normalDesktop = false;
            _captureDenied = false;
            _updatedAt = long.MinValue;
            _dirty = true;
            Monitor.Pulse(_gate);
        }
    }

    private void Run()
    {
        try
        {
            while (true)
            {
                bool active, normal, denied;
                long now;
                lock (_gate)
                {
                    while (!_dirty && !_disposed)
                    {
                        var holding = _active && _normalDesktop && _updatedAt != long.MinValue;
                        if (!holding)
                        {
                            // 释放失败后即使再没有心跳，也要在持有请求的线程上重试。
                            if (!Monitor.Wait(_gate, _power.Holding ? SessionDisplayPower.RetryIntervalMs : Timeout.Infinite)) break;
                            continue;
                        }
                        var remaining = _staleMs - (_clock() - _updatedAt);
                        if (remaining <= 0) break;
                        Monitor.Wait(_gate, (int)Math.Min(remaining, int.MaxValue));
                    }
                    if (_disposed) break;
                    _dirty = false;
                    if (_updatedAt != long.MinValue && _clock() - _updatedAt >= _staleMs)
                    {
                        _active = false;
                        _normalDesktop = false;
                        _captureDenied = false;
                        _updatedAt = long.MinValue;
                    }
                    (active, normal, denied, now) = (_active, _normalDesktop, _captureDenied, _lastNow);
                }
                try { _power.Update(active, normal, denied, now); }
                catch (Exception ex) { Report(ex); }
            }
        }
        finally
        {
            try { _power.Dispose(); }
            catch (Exception ex) { Report(ex); }
        }
    }

    private void Report(Exception ex)
    {
        try { _onError?.Invoke(ex); }
        catch (Exception) { /* 错误回调也不能让这个线程停下 */ }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            Monitor.Pulse(_gate);
        }
        if (Thread.CurrentThread != _thread) _thread.Join(TimeSpan.FromSeconds(2));
    }
}
