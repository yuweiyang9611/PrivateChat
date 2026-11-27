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
    /// <summary>
    /// 复查第 4 条、f9 第 1 条：Winlogon 上最上面的窗口换了（UAC 后面接着是锁屏、另一个提示）：同一种界面也先停、重新确认；
    /// 认不出是 UAC 提示的（最上面不是 consent 的窗口）只给本来就能看锁屏的远程（要连着看 2 秒），级别 2 的、点同意的一直盖着。
    /// </summary>
    [Fact]
    public void A_new_top_window_on_winlogon_is_confirmed_again_and_ambiguous_winlogon_needs_lock_access()
    {
        var other = Winlogon with { TopWindow = 12, ConsentRunning = false };
        _now = 0;
        var gate = Gate(Request(RemoteConsentType.Unattended, 3), SecureDesktopLevel.LockScreen);
        See(gate, Default, RemoteDesktopKind.Normal);
        See(gate, Winlogon, RemoteDesktopKind.SecurePrompt);
        Assert.True(gate.CanSee());
        Assert.Equal(11, gate.TopWindow);
        var epoch = gate.Epoch;
        _now += 50;
        Assert.True(gate.Observe(other, RemoteDesktopKind.SecurePrompt, _now));
        Assert.NotEqual(epoch, gate.Epoch);
        Assert.False(gate.CanSee());
        for (var i = 0; i < 19; i++) gate.Observe(other, RemoteDesktopKind.SecurePrompt, _now += 100);
        Assert.False(gate.CanSee());
        gate.Observe(other, RemoteDesktopKind.SecurePrompt, _now += 200);
        Assert.True(gate.CanSee());

        foreach (var request in new[] { Request(RemoteConsentType.Unattended, 2), Request(RemoteConsentType.Prompt, 3, true) })
        {
            _now = 0;
            var uacOnly = Gate(request, SecureDesktopLevel.LockScreen);
            See(uacOnly, Default, RemoteDesktopKind.Normal);
            See(uacOnly, Winlogon, RemoteDesktopKind.SecurePrompt);
            Assert.True(uacOnly.CanSee());
            See(uacOnly, other, RemoteDesktopKind.SecurePrompt, 60);
            Assert.Equal((RemoteDesktopKind.Unknown, false), (uacOnly.Kind, uacOnly.CanSee()));
        }
    }

    /// <summary>f9 第 1 条：锁屏标志说锁着、桌面却是没见过的名字：不当锁屏，认不出来。</summary>
    [Fact]
    public void A_locked_snapshot_on_an_unknown_desktop_is_unknown()
    {
        Assert.Equal(RemoteDesktopKind.Unknown, DesktopPolicy.Classify(Curtain with { Name = "Something" }));
        Assert.Equal(RemoteDesktopKind.Unknown, DesktopPolicy.Classify(Curtain with { Name = null }));
        Assert.Equal(RemoteDesktopKind.LockScreen, DesktopPolicy.Classify(Curtain));
        Assert.Equal(RemoteDesktopKind.LockScreen, DesktopPolicy.Classify(LogonUi));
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

    /// <summary>
    /// 用户定的规则（f9 第 5 条）：解锁前 10 秒内远程在锁屏上成功操作过、之后电脑前没人用，结束时才锁回去；解锁前电脑前的人动过不算数。
    /// 服务这边用：锁屏标志是服务自己看的，"送进去了"是工作进程报的（只会多锁），工作进程没了才看"要操作了"。
    /// </summary>
    [Fact]
    public void Relock_follows_the_owner_rule_exactly()
    {
        // 远程打了密码 3 秒后解锁、之后没人用：要锁回去，确定
        var t = new RelockTracker();
        t.OnLockFlag(true, 0);
        t.OnOperating(900);
        t.OnOperated(1000);
        Assert.True(t.OnLockFlag(false, 4000));
        Assert.Equal(4000, t.PendingUnlock);
        Assert.True(t.Evaluate(workerAlive: true));
        Assert.Equal(new RemoteUnlock(4000, 1000, true), t.Obligation);
        Assert.False(t.LocalUseAfterUnlock);
        // 之后电脑前的人用了：第一次算，之后不再算
        Assert.True(t.OnLocalUse(5000));
        Assert.False(t.OnLocalUse(6000));
        Assert.True(t.LocalUseAfterUnlock);

        // 解锁之前电脑前的人动过（在幕布上动了鼠标就走了）：不否决
        t = new RelockTracker();
        t.OnLockFlag(true, 0);
        Assert.False(t.OnLocalUse(500));
        t.OnOperated(3000);
        t.OnLockFlag(false, 4000);
        Assert.True(t.Evaluate(true));

        // 只有"要操作了"、工作进程还在（就是没送进去）：不算远程解的；工作进程没了：算，但不确定
        t = new RelockTracker();
        t.OnLockFlag(true, 0);
        t.OnOperating(1000);
        t.OnLockFlag(false, 2000);
        Assert.False(t.Evaluate(true));
        Assert.Null(t.Obligation);
        t = new RelockTracker();
        t.OnLockFlag(true, 0);
        t.OnOperating(1000);
        t.OnLockFlag(false, 2000);
        Assert.True(t.Evaluate(false));
        Assert.False(t.Obligation!.Certain);

        // 远程操作是 10 秒以前的（睡醒以后自己解的锁）：不算；之后才操作的也不算
        t = new RelockTracker();
        t.OnLockFlag(true, 0);
        t.OnOperated(1000);
        t.OnLockFlag(false, 11_001);
        Assert.False(t.Evaluate(true));
        t = new RelockTracker();
        t.OnLockFlag(true, 0);
        t.OnLockFlag(false, 2000);
        t.OnOperated(2500);
        Assert.False(t.Evaluate(true));

        // 只看锁屏标志：中间问不到（null）不打断；后来又锁上、电脑前的人自己解开：之前那次作废
        t = new RelockTracker();
        t.OnLockFlag(true, 0);
        t.OnOperated(1000);
        Assert.False(t.OnLockFlag(null, 1500));
        Assert.False(t.OnLockFlag(true, 1600));
        Assert.True(t.OnLockFlag(false, 2000));
        Assert.True(t.Evaluate(true));
        t.OnLockFlag(true, 3000);
        t.OnLockFlag(false, 20_000);
        Assert.False(t.Evaluate(true));
        Assert.Null(t.Obligation);

        // 锁着的时间：服务自己看到的
        Assert.Equal(2000 + 17_000, t.LockedMs(30_000));
        Assert.True(t.Operated);
    }

    [Fact]
    public void Relock_marker_applies_only_to_the_same_boot_session_and_logon()
    {
        var logon = new DateTime(2026, 11, 27, 8, 0, 0, DateTimeKind.Utc);
        var marker = new RelockMarker(Guid.NewGuid(), 2, logon, 100, RelockState.Obligation, 900, 5000, 1000, true, true, Guid.NewGuid(), "家人", true);
        Assert.True(marker.StillApplies(100, 2, logon));
        Assert.True(marker.StillApplies(101, 2, logon));
        Assert.False(marker.StillApplies(102, 2, logon));
        Assert.False(marker.StillApplies(100, 3, logon));
        Assert.False(marker.StillApplies(100, 2, logon.AddMinutes(1)));
        Assert.False(marker.StillApplies(100, 2, null));
        Assert.False((marker with { LogonTime = null }).StillApplies(100, 2, logon));
        // 开机时刻按含睡眠的时钟算：过了一会儿（睡了一觉也一样）再算还是同一个
        var wall = DateTimeOffset.FromUnixTimeMilliseconds(10_000_000);
        Assert.Equal(SleepClock.BootMinute(wall, 5_000_000), SleepClock.BootMinute(wall.AddHours(8), 5_000_000 + 8 * 3_600_000L));

        var dir = Path.Combine(Path.GetTempPath(), $"relock-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var second = marker with { Id = Guid.NewGuid() };
            marker.Save(dir);
            second.Save(dir);
            Assert.Equal(2, RelockMarker.All(dir).Count());
            Assert.Equal(marker, RelockMarker.Read(RelockMarker.PathFor(dir, marker.Id)));
            // 只删 Id 对得上的那一个
            RelockMarker.Delete(dir, marker.Id);
            Assert.Null(RelockMarker.Read(RelockMarker.PathFor(dir, marker.Id)));
            Assert.Equal(second, RelockMarker.Read(RelockMarker.PathFor(dir, second.Id)));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData(true, false, true, true, true)]
    [InlineData(true, true, true, true, false)]
    [InlineData(false, false, true, true, false)]
    [InlineData(true, false, false, true, false)]
    [InlineData(true, false, true, false, false)]
    public void Relock_only_when_owed_nobody_came_back_and_the_same_session_is_unlocked(bool obligation, bool localUse, bool console, bool unlocked, bool relock)
        => Assert.Equal(relock, RelockRules.ShouldRelock(obligation, localUse, console, unlocked));

    [Fact]
    public void The_notice_says_what_happened_in_plain_words_and_is_kept_per_logon()
    {
        Assert.Null(RelockRules.Notice("小明", true, 0, RelockOutcome.NotNeeded));
        Assert.Equal("刚才你锁屏的时候，小明 远程看了这台电脑不到 1 分钟。", RelockRules.Notice("小明", false, 20, RelockOutcome.NotNeeded));
        Assert.Equal("刚才你锁屏的时候，小明 远程操作了这台电脑 3 分钟。替你解了锁，结束时已经重新锁上。",
            RelockRules.Notice("小明", true, 170, RelockRules.Relocked(certain: true, presenceKnown: true)));
        Assert.EndsWith("你回来用了电脑，所以没有重新锁上。", RelockRules.Notice("小明", true, 70, RelockOutcome.SkippedLocalUse));
        Assert.EndsWith("不确定你是不是回来了，所以重新锁上了，请再解一次锁。", RelockRules.Notice("小明", true, 70, RelockRules.Relocked(false, true)));
        // 看不到真键鼠：说清楚
        Assert.EndsWith("这台电脑看不出你是不是回来了，所以重新锁上了，请再解一次锁。", RelockRules.Notice("小明", true, 70, RelockRules.Relocked(true, false)));
        Assert.Equal("刚才你锁屏的时候，小明 远程操作了这台电脑。替你解了锁，结束时已经重新锁上。", RelockRules.Notice("小明", true, -1, RelockOutcome.Relocked));

        var logon = new DateTime(2026, 11, 27, 8, 0, 0, DateTimeKind.Utc);
        var dir = Path.Combine(Path.GetTempPath(), $"notice-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var first = new NoticeRecord(Guid.NewGuid(), 2, logon, "一");
            var second = new NoticeRecord(Guid.NewGuid(), 2, logon, "二");
            first.Save(dir);
            second.Save(dir);
            Assert.Equal(2, NoticeRecord.All(dir).Count);
            // 没记账户的旧记录：只给那个会话、那一次登录
            Assert.True(first.For(2, logon, "S-1-5-21-1-2-3-1001"));
            Assert.False(first.For(2, logon.AddSeconds(1), "S-1-5-21-1-2-3-1001"));
            Assert.False(first.For(3, logon, "S-1-5-21-1-2-3-1001"));
            // 记了账户的：重启以后换了会话、换了一次登录，同一个人照样看到；别的账户看不到
            var owned = first with { UserSid = "S-1-5-21-1-2-3-1001" };
            Assert.True(owned.For(5, logon.AddHours(3), "s-1-5-21-1-2-3-1001"));
            Assert.True(owned.For(2, null, "S-1-5-21-1-2-3-1001"));
            Assert.False(owned.For(2, logon, "S-1-5-21-1-2-3-1002"));
            Assert.False(owned.For(2, logon, null));
            Assert.False(owned.For(2, logon, ""));
            // 看过一段只删那一段
            NoticeRecord.Delete(dir, first.Id);
            Assert.Equal([second], NoticeRecord.All(dir));
        }
        finally { Directory.Delete(dir, true); }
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

/// <summary>
/// f9 第 1、2、13 条：键鼠线程的几道新闸——锁屏上操作之前要先过 BeforeApply（问服务）；全部松开挂上桌面之后在锁里再对一次 ReleaseAllowed，
/// 不行就欠着、不发；哪里都不让操作时先回到原来的桌面；取走的文字格子不再留着打过的字。
/// </summary>
public class InputPumpGuardTests
{
    [Fact]
    public void Before_apply_can_drop_an_item_and_release_waits_until_it_is_allowed_here()
    {
        var gate = new object();
        var applied = new List<ControlFrame>();
        var allowRelease = false;
        string? target = "Winlogon";
        var desktop = "Winlogon";
        FakeDesktopAttacher? attacher = null;
        using var done = new SemaphoreSlim(0);
        var pump = new InputPump(() => attacher = new FakeDesktopAttacher(() => desktop), gate, (_, _) => true,
            f =>
            {
                applied.Add(f);
                done.Release();
                return InputApplied.Sent;
            }, () => { }, n => n == "Default")
        {
            Target = () => target,
            BeforeApply = item => item.Frame is not ControlFrame.Text { Value: "不许" },
            ReleaseAllowed = (current, now) => allowRelease && current == now,
        };
        pump.Start();
        try
        {
            Assert.True(pump.Post(new InputItem(new ControlFrame.Text("不许"), 0)));
            Assert.True(pump.Post(new InputItem(new ControlFrame.Text("可以"), 0)));
            Assert.True(done.Wait(TimeSpan.FromSeconds(5)));
            lock (gate) Assert.Equal([new ControlFrame.Text("可以")], applied);

            // 不允许在这里松开：欠着，不发
            pump.RequestReleaseAll();
            Assert.False(done.Wait(TimeSpan.FromMilliseconds(400)));
            lock (gate) Assert.DoesNotContain(applied, f => f is ControlFrame.ReleaseAll);
            // 允许了：补发出去
            lock (gate) allowRelease = true;
            Assert.True(done.Wait(TimeSpan.FromSeconds(5)));
            lock (gate) Assert.Contains(applied, f => f is ControlFrame.ReleaseAll);

            // 哪里都不让操作了：全部松开之前先回到原来的桌面（不留在 Winlogon 上）
            lock (gate) target = null;
            pump.RequestReleaseAll();
            SpinWait.SpinUntil(() => attacher!.Current == "Default", 2000);
            Assert.Equal("Default", attacher!.Current);
        }
        finally { Assert.True(pump.Complete(TimeSpan.FromSeconds(5))); }
    }
}
