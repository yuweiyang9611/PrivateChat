using PrivateChat.Agent.Input;
using PrivateChat.Agent.Platform;
using PrivateChat.Agent.Service;
using PrivateChat.Agent.Session;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Api.Tests;

/// <summary>
/// 第三步·7、9 和第 6 小步复查（f78b）里的几条：在 UAC 上操作（键鼠线程跟到允许的桌面上）、锁屏只给 PIN / 免同意（级别 2 的远程怎么都看不到）、
/// 服务说"按锁屏算"、Winlogon 上最上面的窗口换了要重新确认、电脑前的人动了真键鼠就停一下、远程替人解锁以后要不要锁回去、
/// 勾选绑定到回答的那个人、没定义的同意方式什么都不给。
/// </summary>
public class SecureDesktopFollowTests
{
    private const RemoteViewerFeatures Acks = RemoteViewerFeatures.FollowsDesktop | RemoteViewerFeatures.AcksDesktop;
    private static readonly DesktopSnapshot Default = DesktopSnapshot.Normal(1);
    private static readonly DesktopSnapshot Winlogon = Default with { Name = "Winlogon", ConsentRunning = true, TopWindow = 11 };
    private static readonly DesktopSnapshot Curtain = Default with { Locked = true };
    private static readonly DesktopSnapshot LogonUi = Default with { Name = "Winlogon", Locked = true };

    private static AgentSessionRequest Request(RemoteConsentType consent, int level, bool checkbox = false, RemoteSessionMode mode = RemoteSessionMode.Control)
        => new(Guid.NewGuid(), "家人", mode, consent, DateTimeOffset.UtcNow, true, 0, level, checkbox);

    /// <summary>gate 用的钟（每个用例一个实例，从 0 开始）。</summary>
    private long _now;

    private DesktopGate Gate(AgentSessionRequest request, SecureDesktopLevel ceiling)
    {
        Func<long> clock = () => _now;
        var grant = SecureDesktopGrant.ForSession(request, ceiling);
        var gate = new DesktopGate(request.Mode, kind => (DesktopPolicy.Decide(kind, request.Mode, request.Consent, grant),
            DesktopPolicy.Reason(kind, request.Mode, request.Consent, grant)), clock);
        gate.SetViewer(Acks);
        return gate;
    }

    /// <summary>连着看几次（每次隔 100 ms，钟跟着走）。</summary>
    private void See(DesktopGate gate, DesktopSnapshot s, RemoteDesktopKind kind, int times = 3)
    {
        for (var i = 0; i < times; i++) gate.Observe(s, kind, _now += 100);
    }

    [Fact]
    public void This_version_operates_uac_and_lets_only_pin_and_trusted_sessions_onto_the_lock_screen()
    {
        foreach (var consent in new[] { RemoteConsentType.Unattended, RemoteConsentType.Trusted })
        {
            var full = SecureDesktopGrant.ForSession(Request(consent, 3), SecureDesktopLevel.LockScreen);
            Assert.Equal(new DesktopAccess(true, true), DesktopPolicy.Decide(RemoteDesktopKind.SecurePrompt, RemoteSessionMode.Control, consent, full));
            Assert.Equal(new DesktopAccess(true, true), DesktopPolicy.Decide(RemoteDesktopKind.LockScreen, RemoteSessionMode.Control, consent, full));
            Assert.Equal(new DesktopAccess(true, false), DesktopPolicy.Decide(RemoteDesktopKind.LockScreen, RemoteSessionMode.View, consent, full));
            // 级别 2（本机或服务器只到 UAC）：锁屏一点都不给，原因说清楚
            var uacOnly = SecureDesktopGrant.ForSession(Request(consent, 3), SecureDesktopLevel.UacAlways);
            Assert.Equal(DesktopAccess.None, DesktopPolicy.Decide(RemoteDesktopKind.LockScreen, RemoteSessionMode.Control, consent, uacOnly));
            Assert.Equal(RemoteDesktopReason.LocalOff, DesktopPolicy.Reason(RemoteDesktopKind.LockScreen, RemoteSessionMode.Control, consent, uacOnly));
            var server2 = SecureDesktopGrant.ForSession(Request(consent, 2), SecureDesktopLevel.LockScreen);
            Assert.Equal(DesktopAccess.None, DesktopPolicy.Decide(RemoteDesktopKind.LockScreen, RemoteSessionMode.Control, consent, server2));
            Assert.Equal(RemoteDesktopReason.ServerOff, DesktopPolicy.Reason(RemoteDesktopKind.LockScreen, RemoteSessionMode.Control, consent, server2));
        }
        // 点同意的：勾了也只有 UAC，锁屏永远不给
        var prompt = SecureDesktopGrant.ForSession(Request(RemoteConsentType.Prompt, 3, true), SecureDesktopLevel.LockScreen);
        Assert.Equal(new DesktopAccess(true, true), DesktopPolicy.Decide(RemoteDesktopKind.SecurePrompt, RemoteSessionMode.Control, RemoteConsentType.Prompt, prompt));
        Assert.Equal(DesktopAccess.None, DesktopPolicy.Decide(RemoteDesktopKind.LockScreen, RemoteSessionMode.Control, RemoteConsentType.Prompt, prompt));
        Assert.Equal(RemoteDesktopReason.LockNeedsPin, DesktopPolicy.Reason(RemoteDesktopKind.LockScreen, RemoteSessionMode.Control, RemoteConsentType.Prompt, prompt));
    }

    /// <summary>复查第 1 条：服务器发来没定义的同意方式（转换器也收数字），不能落到"点同意"那条规矩里拿 AllowUac 算数。</summary>
    [Theory]
    [InlineData(3)]
    [InlineData(-1)]
    [InlineData(99)]
    public void An_undefined_consent_type_gets_nothing_but_the_normal_desktop(int value)
    {
        var consent = (RemoteConsentType)value;
        foreach (var level in Enum.GetValues<SecureDesktopLevel>())
        {
            Assert.Equal(DesktopAccess.None, SecureDesktopRules.Decide(RemoteDesktopKind.SecurePrompt, RemoteSessionMode.Control, consent, level, true));
            Assert.Equal(DesktopAccess.None, SecureDesktopRules.Decide(RemoteDesktopKind.LockScreen, RemoteSessionMode.Control, consent, level, true));
            Assert.True(SecureDesktopRules.Decide(RemoteDesktopKind.Normal, RemoteSessionMode.Control, consent, level, true).See);
        }
        Assert.Null(SecureDesktopRules.Required(RemoteDesktopKind.SecurePrompt, consent));
        Assert.Equal(RemoteDesktopReason.Unknown,
            SecureDesktopRules.Reason(RemoteDesktopKind.SecurePrompt, RemoteSessionMode.Control, consent, 3, SecureDesktopLevel.LockScreen, SecureDesktopLevel.LockScreen, true));
        var request = Request(consent, 3, true);
        Assert.False(SecureAttention.Granted(request, SecureDesktopGrant.ForSession(request, SecureDesktopLevel.LockScreen) with { CanSendSas = true }));
    }

    [Fact]
    public void A_pin_session_follows_the_curtain_and_logonui_only_at_the_lock_level()
    {
        _now = 0;
        var gate = Gate(Request(RemoteConsentType.Unattended, 3), SecureDesktopLevel.LockScreen);
        See(gate, Default, RemoteDesktopKind.Normal);
        See(gate, Curtain, RemoteDesktopKind.LockScreen);
        Assert.Equal((RemoteDesktopKind.LockScreen, new DesktopAccess(true, true)), (gate.Kind, gate.Access));
        Assert.True(gate.FenceArmed);
        See(gate, LogonUi, RemoteDesktopKind.LockScreen);
        Assert.Equal(("Winlogon", true), (gate.Name, gate.Access.Operate));

        // 级别 2 的同一种远程：锁屏的幕布、密码框都不给
        _now = 0;
        var uacOnly = Gate(Request(RemoteConsentType.Unattended, 2), SecureDesktopLevel.LockScreen);
        See(uacOnly, Default, RemoteDesktopKind.Normal);
        foreach (var s in new[] { Curtain, LogonUi })
        {
            See(uacOnly, s, RemoteDesktopKind.LockScreen, 30);
            Assert.False(uacOnly.CanSee());
            Assert.Equal(RemoteDesktopReason.ServerOff, uacOnly.Reason);
        }
    }

    /// <summary>复查第 8 条：服务说按锁屏算时，平常桌面、UAC 都当锁屏——级别 3 的 PIN 远程照样能看锁屏，级别 2 的、点同意的什么都看不到；认不出来的不变成锁屏。</summary>
    [Fact]
    public void A_held_lock_is_strict_in_both_directions()
    {
        foreach (var (request, sees) in new[]
                 {
                     (Request(RemoteConsentType.Unattended, 3), true),
                     (Request(RemoteConsentType.Unattended, 2), false),
                     (Request(RemoteConsentType.Prompt, 3, true), false),
                 })
        {
            _now = 0;
            var gate = Gate(request, SecureDesktopLevel.LockScreen);
            See(gate, Default, RemoteDesktopKind.Normal);
            gate.HoldLock(true);
            Assert.Equal(RemoteDesktopKind.LockScreen, gate.Kind);
            Assert.False(gate.CanSee());
            See(gate, Winlogon, RemoteDesktopKind.SecurePrompt, 30);
            Assert.Equal((RemoteDesktopKind.LockScreen, sees), (gate.Kind, gate.CanSee()));
            See(gate, Default, RemoteDesktopKind.Normal, 30);
            Assert.Equal((RemoteDesktopKind.LockScreen, sees), (gate.Kind, gate.CanSee()));
            // 认不出来的照旧是认不出来（不会因为按锁屏算反而给了）
            See(gate, Default with { OwnSessionIsConsole = false }, RemoteDesktopKind.Unknown);
            Assert.Equal((RemoteDesktopKind.Unknown, false), (gate.Kind, gate.CanSee()));
            gate.HoldLock(false);
            See(gate, Default, RemoteDesktopKind.Normal);
            Assert.Equal((RemoteDesktopKind.Normal, true), (gate.Kind, gate.CanSee()));
        }
    }

    /// <summary>复查第 4 条：Winlogon 上最上面的窗口换了（UAC 后面接着是锁屏、另一个提示）：同一种界面也先停、重新确认；没有 consent 的窗口在最上面就走长的确认时间。</summary>
    [Fact]
    public void A_new_top_window_on_winlogon_is_confirmed_again()
    {
        _now = 0;
        var gate = Gate(Request(RemoteConsentType.Unattended, 2), SecureDesktopLevel.LockScreen);
        See(gate, Default, RemoteDesktopKind.Normal);
        See(gate, Winlogon, RemoteDesktopKind.SecurePrompt);
        Assert.True(gate.CanSee());
        Assert.Equal(11, gate.TopWindow);
        var epoch = gate.Epoch;
        _now += 50;
        Assert.True(gate.Observe(Winlogon with { TopWindow = 12, ConsentRunning = false }, RemoteDesktopKind.SecurePrompt, _now));
        Assert.NotEqual(epoch, gate.Epoch);
        Assert.False(gate.CanSee());
        // 最上面不是 consent 的窗口：要连着看 2 秒
        for (var i = 0; i < 19; i++) gate.Observe(Winlogon with { TopWindow = 12, ConsentRunning = false }, RemoteDesktopKind.SecurePrompt, _now += 100);
        Assert.False(gate.CanSee());
        gate.Observe(Winlogon with { TopWindow = 12, ConsentRunning = false }, RemoteDesktopKind.SecurePrompt, _now += 200);
        Assert.True(gate.CanSee());
    }

    [Fact]
    public void Physical_input_pauses_operating_on_secure_screens_for_five_seconds_but_not_on_the_desktop()
    {
        _now = 0;
        var gate = Gate(Request(RemoteConsentType.Trusted, 3), SecureDesktopLevel.LockScreen);
        See(gate, Default, RemoteDesktopKind.Normal);
        // 平常桌面上电脑前的人动了键鼠：不管（红条、快捷键在那里能用）
        gate.NotePhysical(_now);
        See(gate, Default, RemoteDesktopKind.Normal);
        Assert.True(gate.Access.Operate);

        See(gate, Curtain, RemoteDesktopKind.LockScreen, 60);
        Assert.True(gate.Access.Operate);
        var click = Item(gate);
        gate.NotePhysical(_now);
        Assert.True(gate.Observe(Curtain, RemoteDesktopKind.LockScreen, _now += 50));
        Assert.Equal((true, false, RemoteDesktopReason.LocalUser), (gate.Access.See, gate.Access.Operate, gate.Reason));
        Assert.Equal(RemoteDesktopFlags.See, gate.Frame().Flags & (RemoteDesktopFlags.See | RemoteDesktopFlags.Operate));
        Assert.False(gate.CanApply(click, null));
        Assert.False(gate.CanApply(Item(gate), Curtain.Name));
        // 5 秒以后接着能操作（新的一段，要先画出新画面）
        for (var i = 0; i < 48; i++) gate.Observe(Curtain, RemoteDesktopKind.LockScreen, _now += 100);
        Assert.False(gate.Access.Operate);
        gate.Observe(Curtain, RemoteDesktopKind.LockScreen, _now += 300);
        Assert.True(gate.Access.Operate);
        Assert.True(gate.FenceArmed);
        Assert.False(gate.CanApply(Item(gate), Curtain.Name));
        gate.MarkFresh(1);
        Assert.True(gate.OnSeen(gate.Epoch));
        Assert.True(gate.CanApply(Item(gate), Curtain.Name));
    }

    private static InputItem Item(DesktopGate gate, ControlFrame? frame = null)
    {
        var s = gate.Snapshot();
        return new InputItem(frame ?? new ControlFrame.Key(0x1E, true), s.Generation, s.Epoch, s.FenceOpen);
    }

    /// <summary>键鼠线程跟到允许操作的桌面上（Target）再注入；不让操作时回到原来的桌面、丢掉；全部松开在允许的安全桌面上也能发。</summary>
    [Fact]
    public void The_pump_follows_the_operable_desktop_and_drops_input_when_none_is_allowed()
    {
        _now = 0;
        var gate = Gate(Request(RemoteConsentType.Unattended, 2), SecureDesktopLevel.LockScreen);
        var desktop = "Default";
        FakeDesktopAttacher? attacher = null;
        var applied = new List<(ControlFrame Frame, string? On)>();
        using var done = new SemaphoreSlim(0);
        var pump = new InputPump(() => attacher = new FakeDesktopAttacher(() => desktop), gate, (item, on) => gate.CanApply(item, on),
            f =>
            {
                applied.Add((f, attacher!.Current));
                return InputApplied.Sent;
            }, () => { }, n => n == "Default")
        {
            Target = () => gate.Access.Operate ? gate.Name : null,
        };
        pump.Start();
        try
        {
            ControlFrame Post(ControlFrame f)
            {
                lock (gate) Assert.True(pump.Post(Item(gate, f)));
                return f;
            }
            void Wait() => SpinWait.SpinUntil(() => pump.Pending == 0, 2000);
            See(gate, Default, RemoteDesktopKind.Normal);
            var first = Post(new ControlFrame.MouseButton(RemoteMouseButton.Left, true));
            Wait();
            Thread.Sleep(50);
            lock (gate) Assert.Contains((first, "Default"), applied);

            // UAC 提示出来了、看准了、画出来了：键鼠线程跟到 Winlogon 上去点
            desktop = "Winlogon";
            lock (gate)
            {
                See(gate, Winlogon, RemoteDesktopKind.SecurePrompt);
                gate.MarkFresh(5);
                Assert.True(gate.OnSeen(gate.Epoch));
            }
            var yes = Post(new ControlFrame.MouseButton(RemoteMouseButton.Middle, true));
            Wait();
            Thread.Sleep(50);
            lock (gate) Assert.Contains((yes, "Winlogon"), applied);
            Assert.Contains("Winlogon", attacher!.Attached);

            // 不让操作了（调低、换了界面）：回到原来的桌面，排着的丢掉
            lock (gate) gate.HoldLock(true);
            var late = Post(new ControlFrame.MouseButton(RemoteMouseButton.Right, true));
            Wait();
            Thread.Sleep(50);
            lock (gate) Assert.DoesNotContain(applied, a => a.Frame.Equals(late));
            Assert.Equal("Default", attacher.Current);
        }
        finally
        {
            Assert.True(pump.Complete(TimeSpan.FromSeconds(5)));
        }
    }

    [Fact]
    public void Relock_tracker_counts_only_a_flag_edge_after_recent_remote_typing_with_nobody_at_the_pc()
    {
        // 远程在锁屏上打了密码，3 秒后解锁：算远程解的，之后没人用
        var t = new RelockTracker(true, true);
        t.OnLockFlag(true, 0);
        t.OnInjected(1000);
        Assert.Equal(UnlockEvent.Remote, t.OnLockFlag(false, 4000));
        Assert.Equal(new RemoteUnlock(4000, 1000, true), t.UnlockedByRemote);
        Assert.False(t.LocalSinceUnlock);
        // 之后电脑前的人动了键鼠：第一次要告诉服务，之后不再说
        Assert.True(t.OnPhysical(5000));
        Assert.False(t.OnPhysical(6000));
        Assert.True(t.LocalSinceUnlock);

        // 解锁前锁着的时候电脑前有人动过键鼠：不是远程解的
        t = new RelockTracker(true, true);
        t.OnLockFlag(true, 0);
        t.OnInjected(1000);
        t.OnPhysical(2000);
        Assert.Equal(UnlockEvent.None, t.OnLockFlag(false, 4000));
        Assert.Null(t.UnlockedByRemote);

        // 自己按 Win+L（锁上之前的键鼠）然后走开：不算"有人在"
        t = new RelockTracker(true, true);
        t.OnLockFlag(false, 0);
        t.OnPhysical(500);
        t.OnLockFlag(true, 600);
        t.OnInjected(3000);
        Assert.Equal(UnlockEvent.Remote, t.OnLockFlag(false, 5000));

        // 远程打字是 10 秒以前的（睡醒以后自己解的锁）：不算
        t = new RelockTracker(true, true);
        t.OnLockFlag(true, 0);
        t.OnInjected(1000);
        Assert.Equal(UnlockEvent.None, t.OnLockFlag(false, 11_001));

        // 只看锁屏标志：锁屏 → UAC → 平常桌面的解锁动画，中间问不到（null）也不打断
        t = new RelockTracker(true, true);
        t.OnLockFlag(true, 0);
        t.OnInjected(1000);
        Assert.Equal(UnlockEvent.None, t.OnLockFlag(null, 1500));
        Assert.Equal(UnlockEvent.None, t.OnLockFlag(true, 1600));
        Assert.Equal(UnlockEvent.Remote, t.OnLockFlag(false, 2000));
        // 后来又锁上，电脑前的人自己解开：之前那次作废
        t.OnLockFlag(true, 3000);
        Assert.Equal(UnlockEvent.Local, t.OnLockFlag(false, 20_000));
        Assert.Null(t.UnlockedByRemote);
        Assert.Null(t.LocalSinceUnlock);

        // 看不到 LogonUI 上的真键鼠：算远程解的，但标着不确定；看不到真键鼠：之后有没有人用也不知道
        t = new RelockTracker(true, false);
        t.OnLockFlag(true, 0);
        t.OnInjected(1000);
        t.OnLockFlag(false, 2000);
        Assert.False(t.UnlockedByRemote!.Certain);
        Assert.False(t.LocalSinceUnlock);
        t = new RelockTracker(false, false);
        t.OnLockFlag(true, 0);
        t.OnInjected(1000);
        t.OnLockFlag(false, 2000);
        Assert.Null(t.LocalSinceUnlock);

        // 没锁的时候打的字不算
        t = new RelockTracker(true, true);
        t.OnInjected(100);
        t.OnLockFlag(true, 200);
        Assert.Equal(UnlockEvent.None, t.OnLockFlag(false, 300));
    }

    [Fact]
    public void Relock_marker_applies_only_to_the_same_boot_session_and_logon()
    {
        var logon = new DateTime(2026, 11, 27, 8, 0, 0, DateTimeKind.Utc);
        var marker = new RelockMarker(2, logon, 100, 5000, 4000, Guid.NewGuid(), "家人", true, true);
        Assert.True(marker.StillApplies(100, 2, logon));
        Assert.False(marker.StillApplies(101, 2, logon));
        Assert.False(marker.StillApplies(100, 3, logon));
        Assert.False(marker.StillApplies(100, 2, logon.AddMinutes(1)));
        Assert.False(marker.StillApplies(100, 2, null));
        Assert.False((marker with { LogonTime = null }).StillApplies(100, 2, logon));
        // 开机时间按分钟算：同一次开机里过了一会儿再算还是同一个
        var wall = DateTimeOffset.FromUnixTimeMilliseconds(10_000_000);
        Assert.Equal(RelockMarker.CurrentBoot(wall, 5_000_000), RelockMarker.CurrentBoot(wall.AddMilliseconds(700), 5_000_700));

        var path = Path.Combine(Path.GetTempPath(), $"relock-{Guid.NewGuid():N}.json");
        try
        {
            marker.Save(path);
            Assert.Equal(marker, RelockMarker.Read(path));
            RelockMarker.Delete(path);
            Assert.Null(RelockMarker.Read(path));
        }
        finally { File.Delete(path); }
    }

    [Theory]
    [InlineData(true, false, true, true, true)]
    [InlineData(true, null, true, true, true)]
    [InlineData(true, true, true, true, false)]
    [InlineData(false, false, true, true, false)]
    [InlineData(true, false, false, true, false)]
    [InlineData(true, false, true, false, false)]
    public void Relock_only_when_the_remote_unlocked_and_nobody_used_the_pc(bool unlocked, bool? local, bool console, bool sessionUnlocked, bool relock)
        => Assert.Equal(relock, RelockRules.ShouldRelock(unlocked, local, console, sessionUnlocked));

    [Fact]
    public void The_notice_says_what_happened_in_plain_words()
    {
        Assert.Null(RelockRules.Notice("小明", true, 0, RelockOutcome.NotNeeded));
        Assert.Equal("刚才你锁屏的时候，小明 远程看了这台电脑不到 1 分钟。", RelockRules.Notice("小明", false, 20, RelockOutcome.NotNeeded));
        Assert.Equal("刚才你锁屏的时候，小明 远程操作了这台电脑 3 分钟。替你解了锁，结束时已经重新锁上。",
            RelockRules.Notice("小明", true, 170, RelockOutcome.Relocked));
        Assert.EndsWith("你回来用了电脑，所以没有重新锁上。", RelockRules.Notice("小明", true, 70, RelockOutcome.SkippedLocalUse));
        Assert.EndsWith("不确定你是不是回来了，所以重新锁上了，请再解一次锁。", RelockRules.Notice("小明", true, 70, RelockOutcome.RelockedUnsure));
        Assert.Equal("刚才你锁屏的时候，小明 远程操作了这台电脑。替你解了锁，结束时已经重新锁上。", RelockRules.Notice("小明", true, -1, RelockOutcome.Relocked));
    }

    /// <summary>复查第 3 条：勾选只对回答的那个人、那一次登录算，起工作进程时控制台换了人就不认；只能用一次。</summary>
    [Fact]
    public void A_checkbox_is_bound_to_the_answering_session_and_logon()
    {
        var logon = new DateTime(2026, 11, 27, 8, 0, 0, DateTimeKind.Utc);
        Assert.True(ConsentBinding.Matches(2, logon, 2, logon));
        Assert.False(ConsentBinding.Matches(2, logon, 3, logon));
        Assert.False(ConsentBinding.Matches(2, logon, 2, logon.AddSeconds(1)));
        Assert.False(ConsentBinding.Matches(2, null, 2, null));
        Assert.False(ConsentBinding.Matches(uint.MaxValue, logon, uint.MaxValue, logon));
        var id = Guid.NewGuid();
        ConsentBinding.Remember(id, 2, logon);
        Assert.False(ConsentBinding.Take(id, 3, logon));
        Assert.False(ConsentBinding.Take(id, 2, logon));
        ConsentBinding.Remember(id, 2, logon);
        Assert.True(ConsentBinding.Take(id, 2, logon));
        Assert.False(ConsentBinding.Take(id, 2, logon));
    }

    [Fact]
    public void The_test_desktop_file_reports_physical_input_when_its_counter_changes()
    {
        var path = Path.Combine(Path.GetTempPath(), $"desktop-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(path, """{"name":"Default","locked":true,"physical":0}""");
            long tick = 100;
            var presence = new FilePresence(new FileDesktopProbe(path, 1), () => tick);
            Assert.True(presence.Available);
            Assert.Null(presence.LastPhysicalAt);
            tick = 200;
            Assert.Null(presence.LastPhysicalAt);
            File.WriteAllText(path, """{"name":"Default","locked":true,"physical":1}""");
            tick = 300;
            Assert.Equal(300, presence.LastPhysicalAt);
            tick = 400;
            Assert.Equal(300, presence.LastPhysicalAt);
        }
        finally { File.Delete(path); }
    }
}
