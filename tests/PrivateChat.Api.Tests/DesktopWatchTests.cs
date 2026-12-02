using PrivateChat.Agent.Input;
using PrivateChat.Agent.Platform;
using PrivateChat.Agent.Session;
using PrivateChat.Agent.Video;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Api.Tests;

/// <summary>
/// 服务模式的 desktop-watch（假的探测、假的钟，直接调 Probe，不起线程）：截屏被拒、系统却说是平常的桌面时马上暂停，不被拒了再放宽；
/// 每种认不出来的原因只记一次；控制台换了会话要每秒一次、连着两次才结束；看的时候出错只暂停、不算控制台换了；
/// WTSSessionInfoEx 问不到时只暂停（"控制台换了会话"用单独问的连接状态）；平常桌面上停顿超过 1 秒不换段、不全部松开
/// （这中间有键鼠没发出去也一样：没发出去的 gate 当时就说了，不等它）。
/// </summary>
public class DesktopWatchTests
{
    private const uint Own = 1;
    private static readonly DesktopSnapshot Normal = DesktopSnapshot.Normal(Own);
    private static readonly DesktopSnapshot Switched = Normal with { OwnSessionIsConsole = false, ActiveConsole = Own + 1 };
    private const string CausePrefix = "桌面：认不出来，先暂停（";

    /// <summary>这一步的规矩：平常桌面以外都看不了（原因 NotYet）。</summary>
    private static (DesktopAccess, RemoteDesktopReason) Today(RemoteDesktopKind kind)
        => (DesktopPolicy.Decide(kind, RemoteSessionMode.Control, RemoteConsentType.Unattended, SecureDesktopGrant.None),
            DesktopPolicy.Reason(kind, RemoteSessionMode.Control, RemoteConsentType.Unattended, SecureDesktopGrant.None));

    private sealed class FakeProbe : IDesktopProbe
    {
        public DesktopSnapshot Next = Normal;
        /// <summary>每次看时现算的（不给就用 Next）。</summary>
        public Func<DesktopSnapshot>? Make;
        public Exception? Fail;
        public int Calls;
        public string? ThreadName;

        public DesktopSnapshot Snapshot()
        {
            Interlocked.Increment(ref Calls);
            ThreadName = Thread.CurrentThread.Name;
            if (Fail is { } e) throw e;
            return Make?.Invoke() ?? Next;
        }
    }

    /// <summary>一份 desktop-watch：gate 和它用同一个假钟（Now）。</summary>
    private sealed class Rig
    {
        public long Now;
        public bool Denied;
        public int Releases;
        /// <summary>gate 说的"只因为太久没看没发出去"（true = 是松开）。</summary>
        public readonly List<bool> Dropped = [];
        public readonly FakeProbe Probe = new();
        public readonly object Lock = new();
        public readonly DesktopGate Gate;
        public readonly DesktopWatch Watch;
        public readonly List<string> Notes = [];
        public readonly List<Exception> Errors = [];
        public readonly List<string> Lost = [];

        public Rig()
        {
            Gate = new DesktopGate(RemoteSessionMode.Control, Today, () => Now);
            Gate.StaleDropped += Dropped.Add;
            Watch = new DesktopWatch(Probe, Lock, Gate, Own, () => Denied, (_, _, _) => { }, () => Releases++, Lost.Add);
            Watch.Note += Notes.Add;
            Watch.Error += Errors.Add;
        }

        /// <summary>过 ms 毫秒再看一次（不给是 50 ms，desktop-watch 平常的节奏）。</summary>
        public void Look(long ms = DesktopWatch.IntervalMs)
        {
            Now += ms;
            Watch.Probe();
        }

        /// <summary>每 50 ms 看一次，一直看到 until。</summary>
        public void LookUntil(long until)
        {
            while (Now + DesktopWatch.IntervalMs <= until) Look();
        }

        /// <summary>平常的桌面上看准了（两次隔 100 ms）。</summary>
        public Rig Started()
        {
            Look();
            Look(100);
            Assert.Equal((RemoteDesktopKind.Normal, true), (Gate.Kind, Gate.Access.See));
            return this;
        }

        public string[] Causes => [.. Notes.Where(n => n.StartsWith(CausePrefix, StringComparison.Ordinal))];

        public InputItem Item(ControlFrame? frame = null)
        {
            lock (Lock)
            {
                var s = Gate.Snapshot();
                return new InputItem(frame ?? new ControlFrame.Key(0x1E, true), s.Generation, s.Epoch, s.FenceOpen);
            }
        }

        public bool CanApply(InputItem item)
        {
            lock (Lock) return Gate.CanApply(item, DesktopPolicy.DefaultDesktop);
        }
    }

    [Fact]
    public void Normal_with_the_capture_denied_is_unknown_at_once_and_widens_back_after_the_flag_clears()
    {
        var rig = new Rig().Started();
        var releases = rig.Releases;
        var item = rig.Item();

        // 截屏被拒（桌面复制说是安全桌面），系统却说是平常的桌面：马上暂停（变紧），全部松开
        rig.Denied = true;
        rig.Look();
        Assert.Equal((RemoteDesktopKind.Unknown, false), (rig.Gate.Kind, rig.Gate.Access.See));
        Assert.True(rig.Watch.ProbeSaysNormal); // 采集线程据此再试着截一次
        Assert.Equal(releases + 1, rig.Releases);
        Assert.False(rig.CanApply(item));
        rig.Look();
        rig.Look();
        Assert.Single(rig.Causes, c => c.Contains("截屏被拒", StringComparison.Ordinal));

        // 不被拒了：变松要连着两次、隔至少 100 ms
        rig.Denied = false;
        rig.Look();
        Assert.Equal(RemoteDesktopKind.Unknown, rig.Gate.Kind);
        rig.Look();
        Assert.Equal(RemoteDesktopKind.Unknown, rig.Gate.Kind);
        rig.Look();
        Assert.Equal((RemoteDesktopKind.Normal, true), (rig.Gate.Kind, rig.Gate.Access.See));
        Assert.True(rig.CanApply(rig.Item()));
        Assert.Contains("认不出来的界面", rig.Watch.Summary(), StringComparison.Ordinal);
    }

    [Fact]
    public void Each_unknown_cause_is_logged_and_reported_once_even_if_the_reporter_throws()
    {
        var rig = new Rig().Started();
        var reported = new List<string>();
        var entered = new List<string>();
        var telemetry = new SessionTelemetry("test");
        rig.Watch.UnknownCause += telemetry.OnUnknownDesktop;
        rig.Watch.UnknownCauseEntered += entered.Add;
        rig.Watch.UnknownCause += cause =>
        {
            reported.Add(cause);
            throw new InvalidOperationException("telemetry unavailable");
        };
        foreach (var next in new[]
                 {
                     Normal with { Locked = null }, Normal with { Name = null }, Normal with { Locked = null },
                     Normal with { Name = "Disconnect" }, Normal, Normal with { Name = null },
                 })
        {
            rig.Probe.Next = next;
            rig.LookUntil(rig.Now + 500);
        }
        Assert.Equal(
            [$"{CausePrefix}问不到锁屏标志（输入桌面 Default）；同样的原因不再记）", $"{CausePrefix}打不开输入桌面；同样的原因不再记）",
                $"{CausePrefix}没见过的输入桌面 Disconnect；同样的原因不再记）"],
            rig.Causes);
        Assert.Equal(["问不到锁屏标志（输入桌面 Default）", "打不开输入桌面", "没见过的输入桌面 Disconnect"], reported);
        Assert.Equal(["问不到锁屏标志（输入桌面 Default）", "打不开输入桌面", "问不到锁屏标志（输入桌面 Default）",
            "没见过的输入桌面 Disconnect", "打不开输入桌面"], entered);
        Assert.Equal(reported.Select(c => $"桌面暂停（认不出来）：{c}"), telemetry.Build(true).Errors);
        Assert.Equal(reported.Count, rig.Errors.Count);
        rig.Probe.Next = Normal with { Name = "Private window title.docx" };
        rig.Look();
        Assert.Equal("没见过的输入桌面 其他", entered[^1]);
        Assert.Empty(rig.Lost);
    }

    [Fact]
    public void Repeated_denial_on_the_unlocked_desktop_stays_paused_and_warns_once_after_ten_seconds()
    {
        var rig = new Rig().Started();
        var screen = new ScreenInfo(0, new(0, 0, 2, 2), true, "DISPLAY1");
        using var source = new ScreenCapture(ScreenCaptures.CaptureMode.Dxgi, new HashSet<string>());
        source.DesktopChanged(rig.Gate.Epoch, rig.Gate.Kind);
        source.Capture(screen, 2, 2);
        rig.Denied = source.SecureDesktop;
        rig.Look();
        Assert.Equal(RemoteDesktopKind.Unknown, rig.Gate.Kind);
        var epoch = rig.Gate.Epoch;
        source.DesktopChanged(epoch, rig.Gate.Kind);
        var warning = new CaptureDenialWarning();
        for (var second = 0; second <= 12; second++)
        {
            source.Capture(screen, 2, 2);
            rig.Denied = source.SecureDesktop;
            Assert.Equal(second == 10, warning.Due(rig.Denied && rig.Watch.ProbeSaysNormal, rig.Now));
            rig.LookUntil(rig.Now + 1000);
            Assert.Equal((RemoteDesktopKind.Unknown, epoch, false), (rig.Gate.Kind, rig.Gate.Epoch, rig.Gate.Access.See));
        }
    }

    [Fact]
    public void Power_requires_a_fresh_unlocked_default_desktop_including_when_only_capture_is_denied()
    {
        var rig = new Rig();
        bool CanPower() => rig.Watch.NormalForDisplayPower(rig.Gate.CanTryCapture());
        Assert.False(CanPower());
        rig.Started();
        Assert.True(CanPower());
        rig.Denied = true;
        rig.Look();
        Assert.Equal(RemoteDesktopKind.Unknown, rig.Gate.Kind);
        Assert.True(CanPower());
        rig.Now += DesktopGate.FreshMs + 1;
        Assert.False(CanPower());
        rig.Look();
        rig.Gate.HoldLock(true);
        Assert.False(CanPower());
        rig.Gate.HoldLock(false);
        foreach (var snapshot in new[] { Normal with { Locked = true }, Normal with { Locked = null },
                     Normal with { Name = "Winlogon" }, Normal with { LoggedOn = false } })
        {
            rig.Probe.Next = snapshot;
            rig.Look();
            Assert.False(CanPower());
        }
    }

    [Fact]
    public void A_console_switch_ends_the_session_after_two_checks_a_second_apart()
    {
        var rig = new Rig().Started(); // 第一次看（50）时查过一次控制台
        rig.Probe.Next = Switched;
        rig.Look();
        // 认界面马上是认不出来（先暂停），结束要等每秒一次的检查
        Assert.Equal(RemoteDesktopKind.Unknown, rig.Gate.Kind);
        rig.LookUntil(1000);
        Assert.Empty(rig.Lost);
        rig.Look(); // 1050：第一次
        Assert.Empty(rig.Lost);
        rig.LookUntil(2000);
        Assert.Empty(rig.Lost);
        rig.Look(); // 2050：连着第二次
        Assert.Equal(["控制台换成了会话 2（工作进程在会话 1，连接状态 0）"], rig.Lost);
        rig.LookUntil(5000);
        Assert.Single(rig.Lost);
    }

    [Fact]
    public void A_probe_exception_is_unknown_and_never_a_console_strike()
    {
        var rig = new Rig().Started();
        rig.Probe.Fail = new InvalidOperationException("WTS 出错了");
        rig.LookUntil(3200);
        Assert.Equal((RemoteDesktopKind.Unknown, false), (rig.Gate.Kind, rig.Gate.Access.See));
        Assert.Empty(rig.Lost);
        // 同样的错只报一次；换了一个错再报
        Assert.Single(rig.Errors);
        Assert.Equal([$"{CausePrefix}看输入桌面时出错；同样的原因不再记）"], rig.Causes);
        rig.Probe.Fail = new IOException("另一个错");
        rig.Look();
        Assert.Equal(2, rig.Errors.Count);

        // 出错的那几次一次都没算：之后控制台真换了，也要从头连着两次才结束
        rig.Probe.Fail = null;
        rig.Probe.Next = Switched;
        rig.Look(); // 第一次（上一次查控制台早就过了 1 秒）
        Assert.Empty(rig.Lost);
        rig.Probe.Next = Normal;
        rig.LookUntil(rig.Now + 1000); // 又查了一次：没换，清零
        rig.Probe.Next = Switched;
        rig.LookUntil(rig.Now + 1000);
        Assert.Empty(rig.Lost);
        rig.LookUntil(rig.Now + 1000);
        Assert.Single(rig.Lost);
    }

    /// <summary>WTSSessionInfoEx 问不到（锁屏标志、连接状态都没有）：认不出来、暂停；"控制台换了会话"用单独问的连接状态，不当成换了用户。</summary>
    [Fact]
    public void A_failing_session_info_query_pauses_but_never_ends_the_session()
    {
        var rig = new Rig().Started();
        var connect = ConsoleOwnership.Active;
        var asked = 0;
        rig.Probe.Make = () => SystemSnapshot.Build(DesktopPolicy.DefaultDesktop, null, -1, () =>
        {
            asked++;
            return connect;
        }, Own, Own, true, false);
        rig.LookUntil(6000);
        Assert.Equal((RemoteDesktopKind.Unknown, false), (rig.Gate.Kind, rig.Gate.Access.See));
        Assert.Empty(rig.Lost);
        Assert.True(asked > 0);
        Assert.Single(rig.Causes, c => c.Contains("WTSSessionInfoEx", StringComparison.Ordinal));

        // 单独问到的也说断开了：那是真断开了，照样连着两次结束
        connect = 4;
        rig.LookUntil(rig.Now + 2100);
        Assert.Single(rig.Lost);

        // 两样都问不到（-1）：和第 1 小步定的一样算断开了，连着两次照样结束（原因还是"换了用户"）
        rig = new Rig().Started();
        rig.Probe.Make = () => SystemSnapshot.Build(DesktopPolicy.DefaultDesktop, null, -1, () => -1, Own, Own, true, false);
        rig.LookUntil(rig.Now + 2100);
        Assert.Single(rig.Lost);
    }

    [Fact]
    public void The_separate_connect_state_is_asked_only_when_session_info_fails()
    {
        var asked = 0;
        int Ask()
        {
            asked++;
            return 4;
        }
        Assert.Equal(Normal, SystemSnapshot.Build(DesktopPolicy.DefaultDesktop, false, 0, Ask, Own, Own, true, false));
        Assert.Equal(0, asked);
        var failed = SystemSnapshot.Build(DesktopPolicy.DefaultDesktop, null, -1, Ask, Own, Own, true, false);
        Assert.Equal(1, asked);
        Assert.Equal(Normal with { Locked = null, ConnectActive = null, ConnectState = 4 }, failed);
        Assert.Equal(RemoteDesktopKind.Unknown, DesktopPolicy.Classify(failed));
        Assert.False(SystemSnapshot.Build(DesktopPolicy.DefaultDesktop, false, 1, Ask, Own, Own, true, false).ConnectActive);
        Assert.Equal(Switched, SystemSnapshot.Build(DesktopPolicy.DefaultDesktop, false, 0, Ask, Own + 1, Own, true, false));
        Assert.Equal(1, asked);

        // 测试钩子文件 info:false 也是这样（active 是单独问到的连接状态）
        Assert.Equal(Normal with { Locked = null, ConnectActive = null }, FileDesktopProbe.Parse("""{"info":false}""", Own));
        Assert.Equal(Normal with { Locked = null, ConnectActive = null, ConnectState = 4 }, FileDesktopProbe.Parse("""{"info":false,"active":false}""", Own));
    }

    /// <summary>平常桌面上（没有围栏）停顿超过 1 秒（线程卡住、睡眠）：不换段，排着的键鼠照样发，也不全部松开（和 0.8.13 一样）。安全界面上照样换段。</summary>
    [Fact]
    public void A_pause_over_one_second_on_the_normal_desktop_keeps_queued_input_and_does_not_release()
    {
        var rig = new Rig().Started();
        var releases = rig.Releases;
        var item = rig.Item();
        rig.Look(1500);
        Assert.Equal(releases, rig.Releases);
        Assert.True(rig.CanApply(item));
        Assert.DoesNotContain(rig.Notes, n => n.Contains("重新算一段", StringComparison.Ordinal));

        // 停顿的这中间键鼠线程还在处理（移动、按下因为太久没看没发出去）：再看到时也不全部松开——拖着的鼠标键、按着的 Shift 都还按着
        rig.Now += 1500;
        Assert.False(rig.CanApply(rig.Item(new ControlFrame.MouseMove(0.3f, 0.3f))));
        Assert.False(rig.CanApply(item));
        Assert.Equal([false], rig.Dropped); // 按下没送到（告诉控制端一声）；移动不说
        rig.Look(0);
        Assert.Equal(releases, rig.Releases);
        Assert.True(rig.CanApply(item));
        Assert.DoesNotContain(rig.Notes, n => n.Contains("重新算一段", StringComparison.Ordinal));

        rig.Probe.Next = Normal with { Name = "Winlogon", ConsentRunning = true };
        rig.Look();
        Assert.Equal(RemoteDesktopKind.SecurePrompt, rig.Gate.Kind);
        releases = rig.Releases;
        rig.Look(1500);
        Assert.Equal(releases + 1, rig.Releases);
        Assert.Contains(rig.Notes, n => n.Contains("重新算一段", StringComparison.Ordinal));
    }

    /// <summary>
    /// desktop-watch 卡住超过 500 ms：gate 先什么都不给；这中间没发出去的松开 gate 当时就说（要全部松开，不等它再看——它可能一直卡着）。
    /// 它再看到时照常接着用：不换段，自己不再全部松开。一直卡着 5 秒：gate 说它卡死了。
    /// </summary>
    [Fact]
    public void A_release_held_back_while_the_watch_is_stalled_is_reported_at_once_and_the_next_look_just_resumes()
    {
        var rig = new Rig().Started();
        var releases = rig.Releases;
        var item = rig.Item();
        var up = rig.Item(new ControlFrame.Key(0x1E, false));
        var stale = new List<long>();
        rig.Gate.Stale += stale.Add;

        rig.Now += DesktopGate.FreshMs + 100; // 卡住了，还没看
        lock (rig.Lock) Assert.False(rig.Gate.CanSee());
        Assert.False(rig.CanApply(up));
        Assert.Equal([DesktopGate.FreshMs + 100L], stale);
        Assert.Equal([true], rig.Dropped); // 当时就说了，不用等下面这一次看
        lock (rig.Lock) Assert.False(rig.Gate.WatchStuck());
        rig.Look(0); // 终于看完了（看到的没变）
        Assert.Equal(releases, rig.Releases);
        Assert.True(rig.CanApply(item)); // 没换段：之前收到的照样能发
        lock (rig.Lock) Assert.True(rig.Gate.CanSee());
        Assert.Single(rig.Dropped);

        // 一直卡着：5 秒里采集线程问到的都是太久没看
        rig.Now += DesktopGate.FreshMs + 1;
        lock (rig.Lock) Assert.False(rig.Gate.WatchStuck());
        rig.Now += DesktopGate.StuckMs;
        lock (rig.Lock) Assert.True(rig.Gate.WatchStuck());
        rig.Look(0);
        lock (rig.Lock) Assert.False(rig.Gate.WatchStuck());
        Assert.Equal(releases, rig.Releases);
    }

    [Fact]
    public void It_runs_on_its_own_thread_and_stops()
    {
        var rig = new Rig();
        rig.Watch.Start();
        try
        {
            Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref rig.Probe.Calls) >= 2, 5000));
            Assert.Equal(DesktopWatch.ThreadName, rig.Probe.ThreadName);
            Assert.Throws<InvalidOperationException>(rig.Watch.Start);
        }
        finally
        {
            Assert.True(rig.Watch.Stop(TimeSpan.FromSeconds(5)));
        }
        var calls = Volatile.Read(ref rig.Probe.Calls);
        Thread.Sleep(150);
        Assert.Equal(calls, Volatile.Read(ref rig.Probe.Calls));
        rig.Watch.RequestRecheck(); // 退出以后再叫也不出错
    }
}
