using System.Collections.Concurrent;
using PrivateChat.Agent.Platform;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Api.Tests;

public class SessionDisplayPowerTests
{
    private const uint KeepAwake = SessionDisplayPower.Continuous | SessionDisplayPower.SystemRequired | SessionDisplayPower.DisplayRequired;

    [Fact]
    public void Lock_disconnect_and_exit_release_the_request_on_the_video_thread()
    {
        var calls = new List<(uint Flags, int Thread)>();
        var video = new Thread(() =>
        {
            using var power = new SessionDisplayPower(flags =>
            {
                calls.Add((flags, Environment.CurrentManagedThreadId));
                return SessionDisplayPower.Continuous;
            });
            power.Update(false, true, true, 0);  // 离线
            power.Update(true, false, true, 0);  // 已经锁屏
            power.Update(true, true, false, 10);
            power.Update(true, true, false, 20);
            power.Update(true, false, true, 30); // 刚锁屏
            power.Update(true, true, false, 40);
            power.Update(false, true, true, 50); // 控制端离线
            power.Update(true, true, false, 60); // 重连，退出时由 Dispose 清掉
        });
        video.Start();
        Assert.True(video.Join(TimeSpan.FromSeconds(5)));
        Assert.Equal([KeepAwake, SessionDisplayPower.Continuous, KeepAwake, SessionDisplayPower.Continuous,
            KeepAwake, SessionDisplayPower.Continuous], calls.Select(c => c.Flags));
        Assert.All(calls, call => Assert.Equal(video.ManagedThreadId, call.Thread));
    }

    [Fact]
    public void Wake_pulses_are_throttled_and_only_sent_while_denied_on_the_unlocked_desktop()
    {
        var calls = new List<uint>();
        var wakes = 0;
        using var power = new SessionDisplayPower(flags => { calls.Add(flags); return SessionDisplayPower.Continuous; }, () => wakes++);
        power.Update(true, true, true, 0);
        power.Update(true, true, true, 1000);
        power.Update(true, true, false, 5000);
        Assert.Equal([KeepAwake, SessionDisplayPower.DisplayRequired], calls);
        Assert.Equal(1, wakes);
        power.Update(true, true, true, 5100);
        power.Update(true, false, true, 11_000);
        power.Update(false, true, true, 12_000);
        Assert.Equal([KeepAwake, SessionDisplayPower.DisplayRequired, SessionDisplayPower.DisplayRequired, SessionDisplayPower.Continuous], calls);
        Assert.Equal(2, wakes);
    }

    [Fact]
    public void Synthetic_sources_and_non_windows_hosts_make_no_native_requests()
    {
        Assert.Null(SessionDisplayPowerHost.ForScreen(false));
        if (!OperatingSystem.IsWindows())
            Assert.Null(SessionDisplayPowerHost.ForScreen(true));
    }

    [Fact]
    public void Host_expires_a_stale_hold_and_reacquires_then_releases_on_dispose()
    {
        using var calls = new BlockingCollection<(uint Flags, int Thread)>();
        long clock = 0;
        using var host = new SessionDisplayPowerHost(flags =>
        {
            calls.Add((flags, Environment.CurrentManagedThreadId));
            return SessionDisplayPower.Continuous;
        }, clock: () => Volatile.Read(ref clock), staleMs: 100);
        host.Update(true, true, false, 0);
        var hold = Next(calls);
        Assert.Equal(KeepAwake, hold.Flags);
        Assert.NotEqual(Environment.CurrentManagedThreadId, hold.Thread);
        Volatile.Write(ref clock, 100);
        Assert.Equal((SessionDisplayPower.Continuous, hold.Thread), Next(calls));
        host.Update(true, true, false, 101);
        Assert.Equal(hold, Next(calls));
        host.Dispose();
        Assert.True(calls.TryTake(out var released));
        Assert.Equal((SessionDisplayPower.Continuous, hold.Thread), released);
    }

    [Fact]
    public void Frequent_refreshes_extend_the_hold_past_the_original_deadline()
    {
        using var calls = new BlockingCollection<uint>();
        long clock = 0;
        using var host = new SessionDisplayPowerHost(flags => { calls.Add(flags); return 1; },
            clock: () => Volatile.Read(ref clock), staleMs: 100);
        host.Update(true, true, false, 0);
        Assert.Equal(KeepAwake, Next(calls));
        for (var now = 20; now <= 100; now += 20)
        {
            Volatile.Write(ref clock, now);
            host.Update(true, true, false, now);
        }
        Volatile.Write(ref clock, 199);
        Assert.False(calls.TryTake(out _, 150));
        Volatile.Write(ref clock, 200);
        Assert.Equal(SessionDisplayPower.Continuous, Next(calls));
    }

    [Fact]
    public void Clear_releases_immediately_and_repeated_clears_do_not_send_another_release()
    {
        using var calls = new BlockingCollection<uint>();
        using var host = new SessionDisplayPowerHost(flags => { calls.Add(flags); return 1; }, clock: () => 0);
        host.Update(true, true, false, 0);
        Assert.Equal(KeepAwake, Next(calls));
        host.Clear();
        Assert.Equal(SessionDisplayPower.Continuous, Next(calls));
        host.Clear();
        host.Clear();
        host.Update(true, true, false, 1);
        Assert.Equal(KeepAwake, Next(calls));
        host.Dispose();
        Assert.Equal([SessionDisplayPower.Continuous], calls.ToArray());
    }

    [Fact]
    public void A_failed_stale_release_is_retried_without_another_update()
    {
        using var calls = new BlockingCollection<uint>();
        long clock = 0;
        var releases = 0;
        using var host = new SessionDisplayPowerHost(flags =>
        {
            calls.Add(flags);
            return flags == SessionDisplayPower.Continuous && ++releases == 1 ? 0u : 1u;
        }, clock: () => Volatile.Read(ref clock), staleMs: 100);
        host.Update(true, true, false, 0);
        Assert.Equal(KeepAwake, Next(calls));
        Volatile.Write(ref clock, 100);
        Assert.Equal(SessionDisplayPower.Continuous, Next(calls));
        Assert.Equal(SessionDisplayPower.Continuous, Next(calls));
        host.Dispose();
        Assert.Empty(calls);
    }

    [Fact]
    public void Host_throttles_wake_pulses_and_survives_callback_exceptions()
    {
        using var calls = new BlockingCollection<uint>();
        using var errors = new BlockingCollection<Exception>();
        using var host = new SessionDisplayPowerHost(flags => { calls.Add(flags); return 1; }, clock: () => 0,
            onWake: () => throw new InvalidOperationException("唤醒回调"),
            onError: ex => { errors.Add(ex); throw new InvalidOperationException("日志回调"); });
        host.Update(true, true, true, 0);
        Assert.Equal(KeepAwake, Next(calls));
        Assert.Equal(SessionDisplayPower.DisplayRequired, Next(calls));
        Assert.Equal("唤醒回调", Next(errors).Message);
        host.Update(true, true, true, SessionDisplayPower.WakeIntervalMs - 1);
        Assert.False(calls.TryTake(out _, 100));
        host.Update(true, true, true, SessionDisplayPower.WakeIntervalMs);
        Assert.Equal(SessionDisplayPower.DisplayRequired, Next(calls));
        Assert.Equal("唤醒回调", Next(errors).Message);
        host.Dispose();
        Assert.Equal([SessionDisplayPower.Continuous], calls.ToArray());
    }

    [Fact]
    public void A_failed_hold_is_retried_on_refresh_and_a_dispose_exception_is_reported()
    {
        using var calls = new BlockingCollection<uint>();
        using var errors = new BlockingCollection<Exception>();
        var first = true;
        using var host = new SessionDisplayPowerHost(flags =>
        {
            if (first) { first = false; throw new InvalidOperationException("申请失败"); }
            if (flags == SessionDisplayPower.Continuous) throw new InvalidOperationException("释放失败");
            calls.Add(flags);
            return 1;
        }, clock: () => 0, onError: errors.Add);
        host.Update(true, true, false, 0);
        Assert.Equal("申请失败", Next(errors).Message);
        host.Update(true, true, false, 1000);
        Assert.Equal(KeepAwake, Next(calls));
        host.Dispose();
        Assert.Equal("释放失败", Assert.Single(errors).Message);
    }

    [Fact]
    public void Only_recent_control_input_holds_the_display_and_idle_releases_it()
    {
        ControlFrame[] inputs = [new ControlFrame.MouseMove(0, 0), new ControlFrame.MouseButton(RemoteMouseButton.Left, true),
            new ControlFrame.Wheel(0, 120), new ControlFrame.Key(1, true), new ControlFrame.SpecialKey(RemoteSpecialKey.Win), new ControlFrame.Text("字")];
        foreach (var input in inputs)
        {
            Assert.True(SessionDisplayPower.IsViewerInput(RemoteSessionMode.Control, input));
            Assert.False(SessionDisplayPower.IsViewerInput(RemoteSessionMode.View, input));
        }
        ControlFrame[] passive = [new ControlFrame.FrameAck(1), new ControlFrame.Pong(1), new ControlFrame.Clipboard("字"), new ControlFrame.ReleaseAll()];
        Assert.All(passive, frame => Assert.False(SessionDisplayPower.IsViewerInput(RemoteSessionMode.Control, frame)));

        const long last = 100;
        var expiry = last + SessionDisplayPower.DisplayKeepAwakeInputWindowMs;
        Assert.False(SessionDisplayPower.HasRecentViewerInput(long.MinValue, last));
        Assert.False(SessionDisplayPower.HasRecentViewerInput(last, last - 1));
        Assert.True(SessionDisplayPower.HasRecentViewerInput(last, last));
        Assert.True(SessionDisplayPower.HasRecentViewerInput(last, expiry - 1));
        Assert.False(SessionDisplayPower.HasRecentViewerInput(last, expiry));
        using var calls = new BlockingCollection<uint>();
        using var host = new SessionDisplayPowerHost(flags => { calls.Add(flags); return 1; }, clock: () => 0);
        host.Update(SessionDisplayPower.HasRecentViewerInput(last, expiry - 1), true, false, expiry - 1);
        Assert.Equal(KeepAwake, Next(calls));
        host.Update(SessionDisplayPower.HasRecentViewerInput(last, expiry), true, true, expiry);
        Assert.Equal(SessionDisplayPower.Continuous, Next(calls));
        host.Dispose();
        Assert.Empty(calls);
    }

    private static T Next<T>(BlockingCollection<T> calls)
    {
        Assert.True(calls.TryTake(out var call, TimeSpan.FromSeconds(3)), "电源线程没有在期限内响应");
        return call!;
    }
}
