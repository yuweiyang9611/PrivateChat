using PrivateChat.Agent.Input;
using PrivateChat.Agent.Platform;
using PrivateChat.Agent.Session;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Api.Tests;

/// <summary>
/// 服务模式的桌面状态（DesktopGate）：变紧马上生效、变松要连着两次隔至少 100 ms；换到另一个能看的界面先停、再等两次；
/// ViewerHello 只在看准了的界面上马上多给；隔了 1 秒以上：安全界面上、有围栏时算新的一段，平常桌面上不算；换控制端重来；
/// 报给控制端没发出去下次再发；剪贴板只在平常桌面上；老网页、不回 DesktopSeen 的网页在安全界面上一律看不了；
/// 围栏只认会回 DesktopSeen 的控制端说的，画面确认（FrameAck）不算；收到时围栏还关着的输入，之后围栏开了也不发；
/// 超过 500 ms 没看：看、操作、剪贴板都先停（说一次），再看一次就恢复；这中间没发出去的键鼠当时就说（松开要全部松开一次，移动不算）；
/// 一直这样 5 秒算 desktop-watch 卡死了。
/// </summary>
public class DesktopGateTests
{
    private static readonly DesktopSnapshot Default = DesktopSnapshot.Normal(1);
    private static readonly DesktopSnapshot Winlogon = Default with { Name = "Winlogon", ConsentRunning = true };
    private static readonly DesktopSnapshot Curtain = Default with { Locked = true };
    /// <summary>PromptOnSecureDesktop=0：UAC 提示在平常的桌面上（consent.exe 在前台）。</summary>
    private static readonly DesktopSnapshot ConsentOnDefault = Default with { ConsentForeground = true };
    /// <summary>以后会回 DesktopSeen 的网页。</summary>
    private const RemoteViewerFeatures Acks = RemoteViewerFeatures.FollowsDesktop | RemoteViewerFeatures.AcksDesktop;

    /// <summary>这一步的规矩：平常桌面以外都看不了（原因 NotYet）。</summary>
    private static (DesktopAccess, RemoteDesktopReason) Today(RemoteDesktopKind kind)
        => (DesktopPolicy.Decide(kind, RemoteSessionMode.Control, RemoteConsentType.Unattended, SecureDesktopGrant.None),
            DesktopPolicy.Reason(kind, RemoteSessionMode.Control, RemoteConsentType.Unattended, SecureDesktopGrant.None));

    /// <summary>以后的规矩（UAC 能看能操作）：用来测围栏。</summary>
    private static (DesktopAccess, RemoteDesktopReason) UacAllowed(RemoteDesktopKind kind)
        => kind is RemoteDesktopKind.Normal or RemoteDesktopKind.SecurePrompt ? (new DesktopAccess(true, true), RemoteDesktopReason.None) : (DesktopAccess.None, RemoteDesktopReason.NotYet);

    /// <summary>clock：不给时钟停在最近一次看的那一刻（一直算刚看过，测新鲜度的用例自己给）。</summary>
    private static DesktopGate Gate(Func<RemoteDesktopKind, (DesktopAccess, RemoteDesktopReason)>? decide = null, RemoteSessionMode mode = RemoteSessionMode.Control,
        Func<long>? clock = null)
    {
        DesktopGate? gate = null;
        gate = new DesktopGate(mode, decide ?? Today, clock ?? (() => gate!.LastProbeAt ?? 0));
        return gate;
    }

    /// <summary>以后的规矩（UAC 只能看、不能操作）。</summary>
    private static (DesktopAccess, RemoteDesktopReason) UacSeeOnly(RemoteDesktopKind kind) => kind switch
    {
        RemoteDesktopKind.Normal => (new DesktopAccess(true, true), RemoteDesktopReason.None),
        RemoteDesktopKind.SecurePrompt => (new DesktopAccess(true, false), RemoteDesktopReason.None),
        _ => (DesktopAccess.None, RemoteDesktopReason.NotYet),
    };

    /// <summary>
    /// 2026-11-27 虚拟机：点同意、没勾 UAC（或者本机关了）的远程遇到认不出是 UAC 的 Winlogon，盖住时说的是"为什么这次远程不能看 UAC"，
    /// 不是"认不出来"；网页靠这个说清楚该请对方做什么。
    /// </summary>
    [Fact]
    public void Covering_an_unconfirmed_winlogon_tells_the_policy_reason_when_uac_is_not_allowed_anyway()
    {
        static (DesktopAccess, RemoteDesktopReason) NotTicked(RemoteDesktopKind kind) => kind switch
        {
            RemoteDesktopKind.Normal => (new DesktopAccess(true, true), RemoteDesktopReason.None),
            RemoteDesktopKind.SecurePrompt => (DesktopAccess.None, RemoteDesktopReason.NeedsUacConsent),
            RemoteDesktopKind.LockScreen => (DesktopAccess.None, RemoteDesktopReason.LockNeedsPin),
            _ => (DesktopAccess.None, RemoteDesktopReason.Unknown),
        };
        var gate = Started(NotTicked);
        Assert.True(gate.Observe(Winlogon with { ConsentRunning = false }, RemoteDesktopKind.SecurePrompt, 300));
        Assert.Equal(RemoteDesktopKind.Unknown, gate.Kind);
        Assert.Equal(RemoteDesktopReason.NeedsUacConsent, gate.Frame().Reason);
        Assert.False(gate.CanSee());
        // 能看 UAC 的远程（勾了）遇到认不出来的：照旧按"认不出来的界面"那条规矩的原因说，不说成没勾
        var ticked = Started(UacSeeOnly);
        Assert.True(ticked.Observe(Winlogon with { ConsentRunning = false }, RemoteDesktopKind.SecurePrompt, 300));
        Assert.Equal(RemoteDesktopKind.Unknown, ticked.Kind);
        Assert.Equal(UacSeeOnly(RemoteDesktopKind.Unknown).Item2, ticked.Frame().Reason);
        Assert.NotEqual(RemoteDesktopReason.NeedsUacConsent, ticked.Frame().Reason);
    }

    /// <summary>认出了系统的 consent.exe 才在 Desktop 帧里标"这是 UAC 提示"；Ctrl+Alt+Del 之类（能看锁屏的远程才给看）不标。</summary>
    [Fact]
    public void Only_a_confirmed_consent_prompt_is_flagged_as_uac()
    {
        long now = 100;
        var gate = Started(kind => kind == RemoteDesktopKind.LockScreen ? (new DesktopAccess(true, false), RemoteDesktopReason.None) : UacSeeOnly(kind), clock: () => now);
        for (now = 150; now <= 2200; now += 50) gate.Observe(Winlogon with { ConsentRunning = false, TopWindow = 700 }, RemoteDesktopKind.SecurePrompt, now);
        Assert.True(gate.CanSee());
        Assert.False(gate.Frame().Flags.HasFlag(RemoteDesktopFlags.UacPrompt));
        // 换成了一个 UAC 提示（另一个进程）：重新确认，认出来以后标上
        gate.Observe(Winlogon with { TopWindow = 800 }, RemoteDesktopKind.SecurePrompt, now += 50);
        gate.Observe(Winlogon with { TopWindow = 800 }, RemoteDesktopKind.SecurePrompt, now += 150);
        gate.Observe(Winlogon with { TopWindow = 800 }, RemoteDesktopKind.SecurePrompt, now += 150);
        Assert.True(gate.CanSee());
        Assert.True(gate.Frame().Flags.HasFlag(RemoteDesktopFlags.UacPrompt));
        // 平常桌面上前台是 consent.exe（PromptOnSecureDesktop=0）也是 UAC 提示
        var onDefault = Started(UacSeeOnly);
        onDefault.Observe(ConsentOnDefault, RemoteDesktopKind.SecurePrompt, 300);
        onDefault.Observe(ConsentOnDefault, RemoteDesktopKind.SecurePrompt, 450);
        Assert.Equal(RemoteDesktopKind.SecurePrompt, onDefault.Kind);
        Assert.True(onDefault.Frame().Flags.HasFlag(RemoteDesktopFlags.UacPrompt));
    }

    /// <summary>平常桌面上看准了（两次隔 100 ms）。viewer：控制端的 ViewerHello（默认是以后会回 DesktopSeen 的网页）。</summary>
    private static DesktopGate Started(Func<RemoteDesktopKind, (DesktopAccess, RemoteDesktopReason)>? decide = null, long at = 0, RemoteViewerFeatures viewer = Acks,
        Func<long>? clock = null)
    {
        var gate = Gate(decide, clock: clock);
        if (viewer != RemoteViewerFeatures.None) gate.SetViewer(viewer);
        Assert.False(gate.Observe(Default, RemoteDesktopKind.Normal, at));
        Assert.True(gate.Observe(Default, RemoteDesktopKind.Normal, at + 100));
        return gate;
    }

    private static InputItem Item(DesktopGate gate, ControlFrame? frame = null)
    {
        var s = gate.Snapshot();
        return new InputItem(frame ?? new ControlFrame.Key(0x1E, true), s.Generation, s.Epoch, s.FenceOpen);
    }

    [Fact]
    public void Secure_desktop_text_limit_counts_the_whole_frame_in_utf16_units()
    {
        var gate = Started(UacAllowed);
        var limit = string.Concat(Enumerable.Repeat("🙂", 128));
        Assert.False(gate.TextTooLong(limit + "x"));
        gate.Observe(Winlogon, RemoteDesktopKind.SecurePrompt, 150);
        gate.Observe(Winlogon, RemoteDesktopKind.SecurePrompt, 250);
        Assert.False(gate.TextTooLong(limit));
        Assert.True(gate.TextTooLong(limit + "x"));
    }

    [Fact]
    public void Winlogon_without_consent_waits_longer_and_lock_notice_overrides_stale_probes()
    {
        long now = 100;
        // 认不出是 UAC 的 Winlogon 只给能看锁屏的远程：这里用能看锁屏的规矩
        var gate = Started(kind => kind == RemoteDesktopKind.LockScreen ? (new DesktopAccess(true, false), RemoteDesktopReason.None) : UacSeeOnly(kind), clock: () => now);
        var securityScreen = Winlogon with { ConsentRunning = false };
        for (now = 150; now < 2150; now += 50)
        {
            gate.Observe(securityScreen, RemoteDesktopKind.SecurePrompt, now);
            Assert.False(gate.CanSee());
        }
        gate.Observe(securityScreen, RemoteDesktopKind.SecurePrompt, now);
        Assert.True(gate.CanSee());
        gate.ReconfirmForeground();
        Assert.False(gate.CanSee());
        now += 100;
        gate.Observe(Winlogon, RemoteDesktopKind.SecurePrompt, now);
        Assert.True(gate.CanSee());
        // 服务说锁上了：马上停，之后看到的 UAC 也当锁屏，一直到服务确认解锁；放开以后要再看准才给
        gate.HoldLock(true);
        Assert.False(gate.CanSee());
        Assert.Equal(RemoteDesktopKind.LockScreen, gate.Kind);
        for (var i = 0; i < 100; i++)
        {
            now += 50;
            gate.Observe(Winlogon, RemoteDesktopKind.SecurePrompt, now);
            // 按锁屏算（这里的规矩能看锁屏、不能操作）：一直是锁屏，不会因为看到的像 UAC 就给 UAC
            Assert.Equal(RemoteDesktopKind.LockScreen, gate.Kind);
            Assert.False(gate.Access.Operate);
        }
        gate.HoldLock(false);
        now += 50;
        gate.Observe(Winlogon, RemoteDesktopKind.SecurePrompt, now);
        Assert.False(gate.CanSee());
        now += 100;
        gate.Observe(Winlogon, RemoteDesktopKind.SecurePrompt, now);
        Assert.Equal(RemoteDesktopKind.SecurePrompt, gate.Kind);
        Assert.True(gate.CanSee());
    }

    [Fact]
    public void Nothing_is_granted_or_reported_before_the_first_look()
    {
        var gate = Gate();
        Assert.False(gate.Known);
        Assert.False(gate.CanApply(Item(gate), "Default"));
        Assert.False(gate.CanUseClipboard(gate.Generation));
        var sent = 0;
        gate.Report(_ => ++sent > 0, _ => ++sent > 0);
        Assert.Equal(0, sent);
        // 第一次看到平常的桌面也要等第二次（变松）
        Assert.False(gate.Observe(Default, RemoteDesktopKind.Normal, 0));
        Assert.False(gate.Observe(Default, RemoteDesktopKind.Normal, 50));
        Assert.False(gate.Access.See);
        Assert.True(gate.Observe(Default, RemoteDesktopKind.Normal, 100));
        Assert.Equal(new DesktopAccess(true, true), gate.Access);
        Assert.True(gate.CanApply(Item(gate), "Default"));
    }

    [Fact]
    public void A_first_look_at_a_paused_screen_applies_at_once()
    {
        var gate = Gate();
        Assert.True(gate.Observe(Winlogon, RemoteDesktopKind.SecurePrompt, 0));
        Assert.True(gate.Known);
        Assert.Equal((RemoteDesktopKind.SecurePrompt, RemoteDesktopReason.NotYet), (gate.Kind, gate.Reason));
        Assert.False(gate.Access.See);
    }

    [Fact]
    public void Narrowing_applies_at_once_and_widening_needs_two_looks_100_ms_apart()
    {
        var gate = Started();
        var item = Item(gate);
        var (generation, epoch) = (gate.Generation, gate.Epoch);
        Assert.True(gate.Observe(Winlogon, RemoteDesktopKind.SecurePrompt, 150));
        Assert.Equal(RemoteDesktopKind.SecurePrompt, gate.Kind);
        Assert.Equal("Winlogon", gate.Name);
        Assert.False(gate.Access.See);
        Assert.True(gate.Generation > generation);
        Assert.Equal((epoch + 1) & 0xFFFF, gate.Epoch);
        // 之前收到的不发了
        Assert.False(gate.CanApply(item, "Default"));

        // 回到平常的桌面：两次隔不到 100 ms 不算；中间看到别的从头来
        Assert.False(gate.Observe(Default, RemoteDesktopKind.Normal, 200));
        Assert.False(gate.Observe(Default, RemoteDesktopKind.Normal, 250));
        Assert.False(gate.Access.See);
        Assert.True(gate.Observe(Curtain, RemoteDesktopKind.LockScreen, 280)); // 没变松（还是看不了）：马上生效
        Assert.Equal(RemoteDesktopKind.LockScreen, gate.Kind);
        Assert.False(gate.Observe(Default, RemoteDesktopKind.Normal, 300));
        Assert.False(gate.Observe(Default, RemoteDesktopKind.Normal, 399));
        Assert.True(gate.Observe(Default, RemoteDesktopKind.Normal, 400));
        Assert.Equal((RemoteDesktopKind.Normal, true), (gate.Kind, gate.Access.See));
        Assert.True(gate.CanApply(Item(gate), "Default"));
    }

    [Fact]
    public void Changing_to_another_screen_that_can_be_seen_stops_at_once_and_waits_before_showing_it()
    {
        // 以后的规矩：UAC 能看。锁屏的那一下输入桌面先换、锁屏标志后到，中间会被认成 UAC：平常桌面上的马上停，UAC 要连着两次才给看
        var gate = Started(UacAllowed);
        var item = Item(gate);
        Assert.True(gate.Observe(Winlogon, RemoteDesktopKind.SecurePrompt, 150));
        Assert.Equal((RemoteDesktopKind.SecurePrompt, DesktopAccess.None), (gate.Kind, gate.Access));
        Assert.False(gate.CanApply(item, "Default"));
        Assert.True(gate.Observe(Curtain with { Name = "Winlogon" }, RemoteDesktopKind.LockScreen, 200));
        Assert.Equal(RemoteDesktopKind.LockScreen, gate.Kind);
        Assert.False(gate.Access.See);

        // 真的 UAC：停下来，隔 100 ms 再看到才给看
        gate = Started(UacAllowed);
        Assert.True(gate.Observe(Winlogon, RemoteDesktopKind.SecurePrompt, 150));
        Assert.False(gate.Observe(Winlogon, RemoteDesktopKind.SecurePrompt, 200));
        Assert.False(gate.Access.See);
        Assert.True(gate.Observe(Winlogon, RemoteDesktopKind.SecurePrompt, 250));
        Assert.Equal(new DesktopAccess(true, true), gate.Access);
        // 回到平常的桌面也一样：UAC 上的马上停，平常桌面隔 100 ms 再给
        Assert.True(gate.Observe(Default, RemoteDesktopKind.Normal, 300));
        Assert.Equal((RemoteDesktopKind.Normal, DesktopAccess.None), (gate.Kind, gate.Access));
        Assert.False(gate.CanUseClipboard(gate.Generation)); // 还没看准：剪贴板也先不动
        Assert.False(gate.Observe(Default, RemoteDesktopKind.Normal, 350));
        Assert.True(gate.Observe(Default, RemoteDesktopKind.Normal, 400));
        Assert.Equal(new DesktopAccess(true, true), gate.Access);
        Assert.False(gate.CanUseClipboard(gate.Generation));
        gate.MarkFresh(400);
        Assert.False(gate.CanUseClipboard(gate.Generation));
        Assert.True(gate.OnSeen(gate.Epoch));
        Assert.True(gate.CanUseClipboard(gate.Generation));
    }

    [Fact]
    public void Losing_operate_on_another_screen_that_can_still_be_seen_applies_at_once()
    {
        // 以后的规矩：UAC 只能看。平常桌面上弹出 UAC（PromptOnSecureDesktop=0，consent.exe 在平常桌面上）：
        // 不能等 100 ms 还当平常桌面（平常桌面上不看键鼠线程挂在哪），键鼠马上停
        var gate = Started(UacSeeOnly);
        var item = Item(gate);
        Assert.True(gate.Observe(ConsentOnDefault, RemoteDesktopKind.SecurePrompt, 150));
        Assert.Equal((RemoteDesktopKind.SecurePrompt, "Default", DesktopAccess.None), (gate.Kind, gate.Name, gate.Access));
        Assert.False(gate.CanApply(item, "Default"));
        Assert.False(gate.CanApply(Item(gate), "Default"));
        Assert.True(gate.Observe(ConsentOnDefault, RemoteDesktopKind.SecurePrompt, 250));
        Assert.Equal(new DesktopAccess(true, false), gate.Access);
        Assert.False(gate.CanApply(Item(gate), "Default"));
    }

    [Fact]
    public void A_gap_over_one_second_on_the_normal_desktop_without_a_fence_keeps_the_epoch()
    {
        // 和 0.8.13 一样：平常桌面上停顿一下（电脑忙、线程卡了一下）不丢排着的键鼠、不全部松开
        var gate = Started();
        gate.Report(_ => true, _ => true);
        var (generation, epoch) = (gate.Generation, gate.Epoch);
        var item = Item(gate);
        Assert.False(gate.Observe(Default, RemoteDesktopKind.Normal, 1100)); // 隔 1 秒整
        Assert.False(gate.Observe(Default, RemoteDesktopKind.Normal, 2101)); // 隔 1 秒以上
        Assert.False(gate.Observe(Default, RemoteDesktopKind.Normal, 9000));
        Assert.Equal((generation, epoch), (gate.Generation, gate.Epoch));
        Assert.Equal(new DesktopAccess(true, true), gate.Access);
        Assert.True(gate.CanApply(item, "Default"));
        Assert.True(gate.CanUseClipboard(generation));
        Assert.False(gate.ReportPending);

        // 只说了 FollowsDesktop、老网页也一样（它们在平常桌面上从来没有围栏）
        foreach (var viewer in new[] { RemoteViewerFeatures.FollowsDesktop, RemoteViewerFeatures.None })
        {
            gate = Started(UacAllowed, viewer: viewer);
            epoch = gate.Epoch;
            Assert.False(gate.Observe(Default, RemoteDesktopKind.Normal, 5000));
            Assert.Equal(epoch, gate.Epoch);
        }
    }

    [Fact]
    public void A_gap_over_one_second_on_a_secure_screen_or_with_a_fence_starts_a_new_epoch()
    {
        // 安全界面上（暂停着的也算）：之前看到的画面不算数了，之前收到的输入不发
        var gate = Started();
        Assert.True(gate.Observe(Winlogon, RemoteDesktopKind.SecurePrompt, 150));
        var item = Item(gate);
        var epoch = gate.Epoch;
        Assert.False(gate.Observe(Winlogon, RemoteDesktopKind.SecurePrompt, 1150));
        Assert.True(gate.Observe(Winlogon, RemoteDesktopKind.SecurePrompt, 2151));
        Assert.Equal((epoch + 1) & 0xFFFF, gate.Epoch);
        Assert.False(gate.CanApply(item, "Winlogon"));

        // 能看的安全界面上
        gate = Started(UacAllowed);
        gate.Observe(Winlogon, RemoteDesktopKind.SecurePrompt, 150);
        Assert.True(gate.Observe(Winlogon, RemoteDesktopKind.SecurePrompt, 250));
        gate.MarkFresh(100);
        gate.OnSeen(gate.Epoch);
        item = Item(gate);
        Assert.True(gate.CanApply(item, "Winlogon"));
        Assert.True(gate.Observe(Winlogon, RemoteDesktopKind.SecurePrompt, 1300));
        Assert.False(gate.CanApply(item, "Winlogon"));
        Assert.False(gate.FenceOpen); // 新的一段：控制端要再说一次画出来了

        // 回到平常桌面的第一段（有围栏）：控制端还没说画出来，接着围；说了以后围栏这一段还在，下一次停顿也换段（之后就没有围栏了）
        gate.Observe(Default, RemoteDesktopKind.Normal, 1350);
        Assert.True(gate.Observe(Default, RemoteDesktopKind.Normal, 1450));
        Assert.True(gate.FenceArmed);
        epoch = gate.Epoch;
        Assert.True(gate.Observe(Default, RemoteDesktopKind.Normal, 2500));
        Assert.Equal((epoch + 1) & 0xFFFF, gate.Epoch);
        Assert.True(gate.FenceArmed);
        gate.MarkFresh(100);
        gate.OnSeen(gate.Epoch);
        Assert.True(gate.Observe(Default, RemoteDesktopKind.Normal, 3600));
        Assert.False(gate.FenceArmed);
        epoch = gate.Epoch;
        Assert.False(gate.Observe(Default, RemoteDesktopKind.Normal, 4700));
        Assert.Equal(epoch, gate.Epoch);
    }

    [Fact]
    public void A_gap_over_one_second_restarts_widening()
    {
        // 等着变松时隔了 1 秒以上：从头看
        var gate = Started();
        Assert.True(gate.Observe(Winlogon, RemoteDesktopKind.SecurePrompt, 2150));
        Assert.False(gate.Observe(Default, RemoteDesktopKind.Normal, 2200));
        Assert.True(gate.Observe(Default, RemoteDesktopKind.Normal, 3500)); // 新的一段（还是暂停的那种），不是变松
        Assert.False(gate.Access.See);
        Assert.False(gate.Observe(Default, RemoteDesktopKind.Normal, 3550));
        Assert.True(gate.Observe(Default, RemoteDesktopKind.Normal, 3600));
        Assert.True(gate.Access.See);
    }

    [Fact]
    public void The_epoch_wraps_at_16_bits()
    {
        var gate = Started();
        while (gate.Epoch != 0xFFFF) Assert.True(gate.BumpEpoch());
        Assert.True(gate.BumpEpoch());
        Assert.Equal(0, gate.Epoch);
        Assert.Equal(0, RemoteFrames.ParseDesktop(RemoteFrames.Desktop(gate.Frame()))!.Epoch);
    }

    /// <summary>超过 500 ms 没看：能不能看、操作、用剪贴板都先停（这一回只说一次），不换段、不报；再看一次就恢复。</summary>
    [Fact]
    public void Reads_fail_closed_when_the_last_look_is_over_500_ms_old()
    {
        var now = 0L;
        var stale = new List<long>();
        var dropped = new List<bool>();
        var gate = Started(clock: () => now);
        gate.Stale += stale.Add;
        gate.StaleDropped += dropped.Add;
        gate.Report(_ => true, _ => true);
        var item = Item(gate);
        var (generation, epoch) = (gate.Generation, gate.Epoch);

        now = 100 + DesktopGate.FreshMs; // 最近一次是 100 看的
        Assert.True(gate.CanSee());
        Assert.True(gate.CanApply(item, "Default"));
        Assert.True(gate.CanUseClipboard(generation));
        Assert.Empty(stale);
        Assert.Empty(dropped);

        now++;
        Assert.False(gate.CanSee());
        Assert.False(gate.CanApply(item, "Default"));
        Assert.False(gate.CanUseClipboard(generation));
        Assert.False(gate.CanApply(item, "Default"));
        // 这一回不管问几次只说一次；没发出去的键鼠（这里是按下）每个都说，不是松开
        Assert.Equal([DesktopGate.FreshMs + 1L], stale);
        Assert.Equal([false, false], dropped);
        // 状态本身没变：不换段、不报给控制端（只是现在不敢用）
        Assert.Equal((generation, epoch, RemoteDesktopKind.Normal), (gate.Generation, gate.Epoch, gate.Kind));
        Assert.Equal(new DesktopAccess(true, true), gate.Access);
        Assert.False(gate.ReportPending);

        // 再看一次（隔了不到 1 秒，什么都没变）：马上恢复，之前收到的照样能发
        Assert.False(gate.Observe(Default, RemoteDesktopKind.Normal, now));
        Assert.True(gate.CanSee());
        Assert.True(gate.CanApply(item, "Default"));
        Assert.True(gate.CanUseClipboard(generation));
        Assert.Single(stale);
        Assert.Equal(2, dropped.Count);

        // 下一回又太久没看：再说一次。只问了能不能看、用剪贴板：没有没发出去的键鼠
        now += DesktopGate.FreshMs + 1;
        Assert.False(gate.CanSee());
        Assert.False(gate.CanUseClipboard(generation));
        Assert.Equal(2, stale.Count);
        gate.Observe(Default, RemoteDesktopKind.Normal, now);
        Assert.Equal(2, dropped.Count);
    }

    /// <summary>
    /// 只因为太久没看没发出去的键鼠当时就说：松开（键、鼠标键）说"要全部松开"，按下、滚轮、文字、特殊键只说没送到，移动不说；
    /// 本来就不发的（代数对不上）不算。
    /// </summary>
    [Fact]
    public void Only_a_release_held_back_by_staleness_asks_for_a_release_all()
    {
        var now = 0L;
        var stale = 0;
        var dropped = new List<bool>();
        var gate = Started(clock: () => now);
        gate.Stale += _ => stale++;
        gate.StaleDropped += dropped.Add;
        var old = Item(gate, new ControlFrame.Key(0x1E, false));
        gate.Observe(Winlogon, RemoteDesktopKind.SecurePrompt, 150);
        gate.Observe(Default, RemoteDesktopKind.Normal, 200);
        Assert.True(gate.Observe(Default, RemoteDesktopKind.Normal, 300));
        now = 300 + DesktopGate.FreshMs + 1;
        // 代数早就对不上的：本来就不发，不算"因为太久没看没发的"，也不说（哪怕它是松开）
        Assert.False(gate.CanApply(old, "Default"));
        Assert.Empty(dropped);
        Assert.Equal(0, stale);

        // 移动：不说（下一个移动会盖掉它）——拖着的时候不会因为它松开鼠标键
        Assert.False(gate.CanApply(Item(gate, new ControlFrame.MouseMove(0.5f, 0.5f)), "Default"));
        Assert.Equal(1, stale);
        Assert.Empty(dropped);
        // 按下、滚轮、文字、特殊键：没送到，对方电脑上没留下什么，不用全部松开
        foreach (var frame in new ControlFrame[]
                 {
                     new ControlFrame.Key(0x1E, true), new ControlFrame.MouseButton(RemoteMouseButton.Left, true), new ControlFrame.Wheel(0, 1),
                     new ControlFrame.Text("字"), new ControlFrame.SpecialKey(RemoteSpecialKey.TaskManager),
                 })
            Assert.False(gate.CanApply(Item(gate, frame), "Default"));
        Assert.Equal([false, false, false, false, false], dropped);
        // 松开：那个键在对方电脑上还按着，要全部松开一次
        dropped.Clear();
        Assert.False(gate.CanApply(Item(gate, new ControlFrame.Key(0x1E, false)), "Default"));
        Assert.False(gate.CanApply(Item(gate, new ControlFrame.MouseButton(RemoteMouseButton.Left, false)), "Default"));
        Assert.Equal([true, true], dropped);

        // 看过了：照常发，不再说
        dropped.Clear();
        gate.Observe(Default, RemoteDesktopKind.Normal, now);
        Assert.True(gate.CanApply(Item(gate, new ControlFrame.Key(0x1E, false)), "Default"));
        Assert.Empty(dropped);

        // 说的时候外面出错，不影响问它的线程
        gate.StaleDropped += _ => throw new InvalidOperationException("外面出错了");
        now += DesktopGate.FreshMs + 1;
        Assert.False(gate.CanApply(Item(gate), "Default"));
    }

    /// <summary>
    /// desktop-watch 卡死了：问它的连着 5 秒看到的都是太久没看（一直没告诉，或者每次告诉的都是 500 ms 以前看的）。
    /// 从第一次问到太久没看起算；按时告诉了一次、问到一次最近看过的就从头算。
    /// </summary>
    [Fact]
    public void The_watch_counts_as_stuck_after_five_seconds_of_stale_answers()
    {
        var now = 0L;
        var gate = Gate(clock: () => now);
        Assert.False(gate.WatchStuck()); // 还没看过：不算
        gate.Observe(Default, RemoteDesktopKind.Normal, 0);
        Assert.True(gate.Observe(Default, RemoteDesktopKind.Normal, 100));
        var (generation, epoch) = (gate.Generation, gate.Epoch);

        // 电脑睡了一觉刚醒（钟跳了一大截）：第一次问只是开始算
        now = 100 + 3_600_000;
        Assert.False(gate.WatchStuck());
        now += DesktopGate.StuckMs - 1;
        Assert.False(gate.WatchStuck());
        // 这时它看了一次（按时告诉的）：从头算
        gate.Observe(Default, RemoteDesktopKind.Normal, now);
        Assert.False(gate.WatchStuck());

        // 一直没告诉：每 33 ms 问一次，满 5 秒才算
        var since = now + DesktopGate.FreshMs + 1;
        for (now = since; now - since < DesktopGate.StuckMs; now += 33) Assert.False(gate.WatchStuck());
        Assert.True(gate.WatchStuck());
        Assert.True(gate.WatchStuck());
        // 只是问：状态没变（结束这次远程是外面的事）
        Assert.Equal((generation, epoch), (gate.Generation, gate.Epoch));

        // 每次告诉的都已经是 600 ms 以前看的（看得慢、等锁等了很久）：一直用不上，照样算卡死；按时告诉一次就不算了
        gate.Observe(Default, RemoteDesktopKind.Normal, now - 600);
        Assert.True(gate.WatchStuck());
        gate.Observe(Default, RemoteDesktopKind.Normal, now);
        Assert.False(gate.WatchStuck());
        since = now;
        for (; now - since < DesktopGate.StuckMs + DesktopGate.FreshMs + 700; now += 33)
        {
            if (now > since && (now - since) % 660 == 0) gate.Observe(Default, RemoteDesktopKind.Normal, now - 600);
            var stuck = gate.WatchStuck();
            if (now - since < DesktopGate.StuckMs) Assert.False(stuck);
        }
        Assert.True(gate.WatchStuck());

        // 采集线程自己停了很久没问（这中间它卡过又好了）：按时告诉过，不算
        gate.Observe(Default, RemoteDesktopKind.Normal, now);
        now += DesktopGate.FreshMs + 1;
        Assert.False(gate.WatchStuck()); // 开始算
        gate.Observe(Default, RemoteDesktopKind.Normal, now + 100); // 好了
        now += DesktopGate.StuckMs + 1000; // 采集线程这么久没问，desktop-watch 又卡住了
        Assert.False(gate.WatchStuck());

        // 暂停着时（本来就看不了）也问得出来
        gate = Started(clock: () => now);
        gate.Observe(Winlogon, RemoteDesktopKind.SecurePrompt, 150);
        Assert.False(gate.Access.See);
        now = 150 + DesktopGate.FreshMs + 1;
        Assert.False(gate.WatchStuck());
        now += DesktopGate.StuckMs;
        Assert.True(gate.WatchStuck());
    }

    /// <summary>平常的节奏（每 50 ms 看一次，加上看、等锁、电脑忙时被耽误的；偶尔慢到 450 ms）：从来不会因为太久没看停下，也不换段。</summary>
    [Fact]
    public void Normal_probe_timing_never_reads_as_stale()
    {
        var now = 0L;
        var stale = 0;
        var dropped = 0;
        var gate = Started(clock: () => now);
        gate.Stale += _ => stale++;
        gate.StaleDropped += _ => dropped++;
        var item = Item(gate);
        var random = new Random(7);
        var look = 100L;
        for (var i = 0; i < 2000; i++)
        {
            var next = look + DesktopWatch.IntervalMs + (i % 200 == 0 ? 400 : random.Next(0, 40));
            for (var k = 0; k < 3; k++)
            {
                now = random.NextInt64(look, next + 1);
                Assert.True(gate.CanSee() && gate.CanApply(item, "Default") && gate.CanUseClipboard(item.Generation));
                Assert.False(gate.WatchStuck());
            }
            now = look = next;
            Assert.False(gate.Observe(Default, RemoteDesktopKind.Normal, next));
        }
        Assert.Equal(0, stale);
        Assert.Equal(0, dropped);
    }

    [Fact]
    public void An_old_viewer_never_sees_a_secure_screen()
    {
        var gate = Started(UacAllowed, viewer: RemoteViewerFeatures.None);
        Assert.True(gate.Observe(Winlogon, RemoteDesktopKind.SecurePrompt, 150)); // 对它来说是变紧
        Assert.False(gate.Access.See);
        Assert.False(gate.Observe(Winlogon, RemoteDesktopKind.SecurePrompt, 250)); // 又看到一次：看准了，对它来说没变
        var frames = 0;
        var statuses = new List<bool>();
        gate.Report(_ => ++frames > 0, see =>
        {
            statuses.Add(see);
            return true;
        });
        // 老网页只收到"安全桌面"的状态，没有 Desktop 帧
        Assert.Equal(0, frames);
        Assert.Equal([false], statuses);
        // 说了会回 DesktopSeen 之后就能看了（界面已经看准了，直接生效）
        Assert.True(gate.SetViewer(Acks));
        Assert.True(gate.Access.See);
        // 同一个控制端说过的只增不减：又说一次不带 FollowsDesktop 的 ViewerHello 也不收回
        Assert.False(gate.SetViewer(RemoteViewerFeatures.None));
        Assert.True(gate.Access.See);
        Assert.True(gate.ViewerAcks);
    }

    /// <summary>
    /// 这一版网页只说 FollowsDesktop、不回 DesktopSeen：以后被控端放开 UAC 时它也看不了安全界面（只知道原因），
    /// 也就不会有围栏——不然它看过一次 UAC，回到平常桌面后的点击会一直被挡着。
    /// </summary>
    [Fact]
    public void A_viewer_that_follows_but_never_acks_gets_the_reason_but_no_secure_screen_and_no_fence()
    {
        var gate = Started(UacAllowed, viewer: RemoteViewerFeatures.FollowsDesktop);
        Assert.True(gate.ViewerFollows);
        Assert.False(gate.ViewerAcks);
        Assert.True(gate.Observe(Winlogon, RemoteDesktopKind.SecurePrompt, 150));
        Assert.False(gate.Observe(Winlogon, RemoteDesktopKind.SecurePrompt, 250));
        Assert.Equal((RemoteDesktopKind.SecurePrompt, DesktopAccess.None, RemoteDesktopReason.NotYet), (gate.Kind, gate.Access, gate.Reason));
        Assert.False(gate.FenceArmed);
        var desktops = new List<DesktopFrame>();
        gate.Report(f =>
        {
            desktops.Add(f);
            return true;
        }, _ => true);
        // 它收到 Desktop 帧（知道为什么停了）
        Assert.Equal(new DesktopFrame(gate.Epoch, RemoteDesktopKind.SecurePrompt, RemoteDesktopFlags.None, RemoteDesktopReason.NotYet), desktops[^1]);
        Assert.False(gate.OnSeen(gate.Epoch));

        // 回到平常的桌面：没有围栏，点击照常
        Assert.False(gate.Observe(Default, RemoteDesktopKind.Normal, 300));
        Assert.True(gate.Observe(Default, RemoteDesktopKind.Normal, 400));
        Assert.False(gate.FenceArmed);
        Assert.True(gate.CanApply(Item(gate), "Default"));
    }

    /// <summary>
    /// ViewerHello 让能给的变多（重连、来回发 ViewerHello）：界面只看了一次时不能马上给（锁屏的那一下会被认成 UAC），等 desktop-watch 再看。
    /// </summary>
    [Fact]
    public void Viewer_hello_widens_at_once_only_on_a_screen_seen_twice_100_ms_apart()
    {
        var gate = Started(UacAllowed, viewer: RemoteViewerFeatures.None);
        Assert.True(gate.Observe(Winlogon, RemoteDesktopKind.SecurePrompt, 150));
        Assert.False(gate.SetViewer(Acks));
        Assert.False(gate.Access.See);
        Assert.False(gate.Observe(Winlogon, RemoteDesktopKind.SecurePrompt, 200)); // 隔不到 100 ms
        Assert.False(gate.Access.See);
        Assert.True(gate.Observe(Winlogon, RemoteDesktopKind.SecurePrompt, 250));
        Assert.True(gate.Access.See);
        // 看准了以后来回发 ViewerHello：说过的不收回，什么都不变
        Assert.False(gate.SetViewer(RemoteViewerFeatures.None));
        Assert.True(gate.Access.See);
        Assert.False(gate.SetViewer(Acks));
        Assert.True(gate.Access.See);

        // 那一下其实是锁屏：只看了一次的 UAC 在 ViewerHello 时不给看，下一次就认出是锁屏
        gate = Started(UacAllowed, viewer: RemoteViewerFeatures.None);
        Assert.True(gate.Observe(Winlogon, RemoteDesktopKind.SecurePrompt, 150));
        Assert.False(gate.SetViewer(Acks));
        Assert.True(gate.Observe(Curtain with { Name = "Winlogon" }, RemoteDesktopKind.LockScreen, 200));
        Assert.False(gate.Access.See);

        // 换控制端（ResetPeer 先按没说过 ViewerHello 算）：界面早就看准了，新来的说了马上能看
        gate = Started(UacAllowed);
        gate.Observe(Winlogon, RemoteDesktopKind.SecurePrompt, 150);
        gate.Observe(Winlogon, RemoteDesktopKind.SecurePrompt, 250);
        gate.ResetPeer();
        Assert.False(gate.Access.See);
        Assert.True(gate.SetViewer(Acks));
        Assert.True(gate.Access.See);
    }

    [Fact]
    public void Report_sends_desktop_to_following_viewers_then_status_and_retries_until_both_are_sent()
    {
        var gate = Started();
        var desktops = new List<DesktopFrame>();
        var statuses = new List<bool>();
        var desktopOk = false;
        var statusOk = true;
        bool SendDesktop(DesktopFrame f)
        {
            if (desktopOk) desktops.Add(f);
            return desktopOk;
        }
        bool SendStatus(bool see)
        {
            if (statusOk) statuses.Add(see);
            return statusOk;
        }

        // Desktop 帧没发出去：Status 也不发，还算没报
        gate.Report(SendDesktop, SendStatus);
        Assert.True(gate.ReportPending);
        Assert.Empty(statuses);
        desktopOk = true;
        gate.Report(SendDesktop, SendStatus);
        Assert.False(gate.ReportPending);
        Assert.Equal([true], statuses);
        Assert.Equal(new DesktopFrame(gate.Epoch, RemoteDesktopKind.Normal, RemoteDesktopFlags.See | RemoteDesktopFlags.Operate, RemoteDesktopReason.None), desktops[^1]);
        // 报过了就不再报
        gate.Report(SendDesktop, SendStatus);
        Assert.Single(statuses);

        // 暂停：Desktop 带原因；Status 没发出去下次再发（Desktop 也再发一次）
        gate.Observe(Winlogon, RemoteDesktopKind.SecurePrompt, 150);
        statusOk = false;
        gate.Report(SendDesktop, SendStatus);
        Assert.True(gate.ReportPending);
        statusOk = true;
        gate.Report(SendDesktop, SendStatus);
        Assert.Equal([true, false], statuses);
        Assert.Equal(new DesktopFrame(gate.Epoch, RemoteDesktopKind.SecurePrompt, RemoteDesktopFlags.None, RemoteDesktopReason.NotYet), desktops[^1]);
        Assert.Equal(3, desktops.Count);

        // 同样看不了、换了一种界面：只有 Desktop 帧，Status 不重复发（和 0.8.12 一样，看不了只说一次）
        gate.Observe(Curtain, RemoteDesktopKind.LockScreen, 200);
        gate.Report(SendDesktop, SendStatus);
        Assert.Equal([true, false], statuses);
        Assert.Equal(RemoteDesktopKind.LockScreen, desktops[^1].Kind);
    }

    [Fact]
    public void Reset_peer_starts_over_for_the_new_viewer()
    {
        var gate = Started(UacAllowed);
        var statuses = new List<bool>();
        gate.Report(_ => true, see =>
        {
            statuses.Add(see);
            return true;
        });
        Assert.True(gate.Observe(Winlogon, RemoteDesktopKind.SecurePrompt, 150)); // 平常桌面上的马上停
        Assert.False(gate.Access.See);
        Assert.True(gate.Observe(Winlogon, RemoteDesktopKind.SecurePrompt, 250));
        Assert.True(gate.Access.See);
        var item = Item(gate);
        var peer = gate.PeerGeneration;

        gate.ResetPeer();
        Assert.Equal(peer + 1, gate.PeerGeneration);
        Assert.False(gate.ViewerFollows);
        Assert.Equal(-1, gate.SeenEpoch);
        // 新来的还没说过 ViewerHello：在安全界面上看不了；之前收到的都作废
        Assert.False(gate.Access.See);
        Assert.False(gate.CanApply(item, "Winlogon"));
        // 新来的控制端也要收到一次状态
        gate.Report(_ => true, see =>
        {
            statuses.Add(see);
            return true;
        });
        Assert.Equal([true, false], statuses);
    }

    [Fact]
    public void The_clipboard_works_only_on_the_normal_desktop_in_control_mode()
    {
        var gate = Started(UacAllowed);
        Assert.True(gate.CanUseClipboard(gate.Generation));
        Assert.False(gate.CanUseClipboard(gate.Generation - 1));
        gate.Observe(Winlogon, RemoteDesktopKind.SecurePrompt, 150);
        gate.Observe(Winlogon, RemoteDesktopKind.SecurePrompt, 250);
        Assert.True(gate.Access.Operate);
        Assert.False(gate.CanUseClipboard(gate.Generation));

        var view = Gate(kind => (new DesktopAccess(true, false), RemoteDesktopReason.None), RemoteSessionMode.View);
        view.Observe(Default, RemoteDesktopKind.Normal, 0);
        view.Observe(Default, RemoteDesktopKind.Normal, 100);
        Assert.False(view.CanUseClipboard(view.Generation));
        Assert.False(view.CanApply(Item(view), "Default"));
        Assert.True(view.CanSee());
    }

    [Fact]
    public void The_fence_opens_only_on_desktop_seen_from_a_following_viewer_and_never_on_frame_acks()
    {
        var gate = Started(UacAllowed);
        Assert.True(gate.FenceOpen); // 平常桌面的第一段没有围栏
        gate.Observe(Winlogon, RemoteDesktopKind.SecurePrompt, 150);
        Assert.True(gate.Observe(Winlogon, RemoteDesktopKind.SecurePrompt, 250));
        Assert.True(gate.FenceArmed);
        Assert.False(gate.CanApply(Item(gate), "Winlogon"));

        // 画面确认、别的帧都不算
        foreach (var frame in new ControlFrame[] { new ControlFrame.FrameAck(uint.MaxValue), new ControlFrame.FrameAck(0), new ControlFrame.RequestKeyFrame(), new ControlFrame.MaxFps(0) })
            Assert.Equal(GateControl.NotMine, gate.OnControl(frame));
        Assert.False(gate.FenceOpen);
        // 别的段的不算
        Assert.False(gate.OnSeen(gate.Epoch));
        gate.MarkFresh(100);
        Assert.Equal(GateControl.Handled, gate.OnControl(new ControlFrame.DesktopSeen((gate.Epoch + 1) & 0xFFFF)));
        Assert.False(gate.FenceOpen);
        Assert.Equal(GateControl.Handled, gate.OnControl(new ControlFrame.DesktopSeen(gate.Epoch)));
        Assert.True(gate.FenceOpen);
        // 挂在别的桌面上不发
        Assert.True(gate.CanApply(Item(gate), "Winlogon"));
        Assert.False(gate.CanApply(Item(gate), "Default"));

        // 回到平常桌面的第一段也有围栏（控制端还在看安全界面的画面）
        gate.Observe(Default, RemoteDesktopKind.Normal, 300);
        Assert.True(gate.Observe(Default, RemoteDesktopKind.Normal, 400));
        Assert.True(gate.FenceArmed);
        Assert.False(gate.CanApply(Item(gate), "Default"));
        // 隔了一下又是同一种界面（新的一段）：还没说画出来，接着围
        Assert.True(gate.Observe(Default, RemoteDesktopKind.Normal, 1500));
        Assert.False(gate.FenceOpen);
        gate.MarkFresh(100);
        gate.OnSeen(gate.Epoch);
        Assert.True(gate.CanApply(Item(gate), "Default"));
        Assert.False(gate.CanApply(Item(gate), "Winlogon"));
        Assert.False(gate.CanApply(Item(gate), null));
        // 之后平常桌面上的新一段不围
        Assert.True(gate.Observe(Default, RemoteDesktopKind.Normal, 2600));
        Assert.False(gate.FenceArmed);
    }

    [Fact]
    public void Desktop_seen_from_a_viewer_that_does_not_follow_is_ignored()
    {
        var gate = Started(UacAllowed);
        gate.Observe(Winlogon, RemoteDesktopKind.SecurePrompt, 150);
        gate.Observe(Winlogon, RemoteDesktopKind.SecurePrompt, 250);
        Assert.True(gate.FenceArmed);
        gate.ResetPeer(); // 新来的没说过 ViewerHello
        Assert.False(gate.OnSeen(gate.Epoch));
        Assert.Equal(-1, gate.SeenEpoch);
        // 只说了 FollowsDesktop（不回 DesktopSeen 的网页）发来的也不算
        gate.SetViewer(RemoteViewerFeatures.FollowsDesktop);
        Assert.False(gate.OnSeen(gate.Epoch));
        Assert.Equal(-1, gate.SeenEpoch);
    }

    /// <summary>复查第 5 条：回到平常桌面那一段的围栏，同一个控制端不能靠再发一次"不回 DesktopSeen"的 ViewerHello 清掉（清掉的话它能对着旧画面点、写剪贴板）。</summary>
    [Fact]
    public void A_viewer_that_stops_acking_cannot_clear_an_armed_fence()
    {
        var gate = Started(UacAllowed);
        gate.Observe(Winlogon, RemoteDesktopKind.SecurePrompt, 150);
        gate.Observe(Winlogon, RemoteDesktopKind.SecurePrompt, 250);
        gate.Observe(Default, RemoteDesktopKind.Normal, 300);
        Assert.True(gate.Observe(Default, RemoteDesktopKind.Normal, 400));
        Assert.True(gate.FenceArmed);
        Assert.False(gate.SetViewer(RemoteViewerFeatures.FollowsDesktop));
        Assert.True(gate.FenceArmed);
        Assert.False(gate.CanApply(Item(gate), "Default"));
        Assert.False(gate.CanUseClipboard(gate.Generation));
        // 它照样能回 DesktopSeen（说过的不收回）：画出新画面以后围栏才开
        gate.MarkFresh(500);
        Assert.True(gate.OnSeen(gate.Epoch));
        Assert.True(gate.CanApply(Item(gate), "Default"));
        Assert.True(gate.CanUseClipboard(gate.Generation));
    }

    [Fact]
    public void Running_reduction_rechecks_the_current_desktop_without_waiting_for_a_probe()
    {
        var grant = new SecureDesktopGrant(3, SecureDesktopLevel.LockScreen, true, false, SecureDesktopLevel.UacAlways, false);
        var gate = new DesktopGate(RemoteSessionMode.Control, kind =>
            (DesktopPolicy.Decide(kind, RemoteSessionMode.Control, RemoteConsentType.Prompt, grant),
             DesktopPolicy.Reason(kind, RemoteSessionMode.Control, RemoteConsentType.Prompt, grant)), () => 250);
        gate.SetViewer(Acks);
        gate.Observe(Winlogon, RemoteDesktopKind.SecurePrompt, 150);
        gate.Observe(Winlogon, RemoteDesktopKind.SecurePrompt, 250);
        Assert.True(gate.CanSee());
        var epoch = gate.Epoch;
        grant = grant.Restrict(grant with { ServerLevel = 0 });
        gate.Restrict();
        Assert.NotEqual(epoch, gate.Epoch);
        Assert.False(gate.CanSee());
        Assert.Equal(RemoteDesktopReason.ServerOff, gate.Reason);
        Assert.False(gate.OnSeen(epoch));
    }

    [Fact]
    public void Failed_attachment_pauses_picture_and_input_until_a_new_epoch()
    {
        var gate = Started();
        var before = Item(gate);
        gate.ReportFollowFailure();
        var failedGeneration = gate.Generation;
        Assert.NotEqual(before.Generation, failedGeneration);
        gate.ReportFollowFailure();
        Assert.Equal(failedGeneration, gate.Generation);
        Assert.True(gate.CanTryCapture());
        Assert.False(gate.CanSee());
        Assert.False(gate.CanApply(before, "Default"));
        Assert.False(gate.CanUseClipboard(gate.Generation));
        gate.Report(f => f.Flags == RemoteDesktopFlags.None, see => !see);
        Assert.False(gate.ReportPending);
        gate.FollowRecovered();
        Assert.True(gate.CanSee());
        Assert.False(gate.CanApply(before, "Default"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_reduction_discards_even_an_acknowledged_click_already_in_the_pump(bool local)
    {
        var grant = new SecureDesktopGrant(3, SecureDesktopLevel.UacAlways, true, false, SecureDesktopLevel.UacAlways, true);
        var gate = Started(kind => (DesktopPolicy.Decide(kind, RemoteSessionMode.Control, RemoteConsentType.Prompt, grant),
            DesktopPolicy.Reason(kind, RemoteSessionMode.Control, RemoteConsentType.Prompt, grant)));
        gate.Observe(ConsentOnDefault, RemoteDesktopKind.SecurePrompt, 150);
        gate.Observe(ConsentOnDefault, RemoteDesktopKind.SecurePrompt, 250);
        gate.MarkFresh(10);
        Assert.True(gate.OnSeen(gate.Epoch));
        var click = Item(gate, new ControlFrame.MouseButton(RemoteMouseButton.Left, true));
        Assert.True(gate.CanApply(click, "Default"));

        using var checkedByPump = new ManualResetEventSlim();
        var applied = new List<ControlFrame>();
        var pump = new InputPump(() => new FakeDesktopAttacher(), gate, (item, name) =>
        {
            var allowed = gate.CanApply(item, name);
            checkedByPump.Set();
            return allowed;
        }, frame => { applied.Add(frame); return InputApplied.Sent; }, () => { }, _ => false);
        pump.Start();
        try
        {
            lock (gate)
            {
                Assert.True(pump.Post(click));
                grant = grant.Restrict(local ? grant with { LocalCeiling = SecureDesktopLevel.None } : grant with { ServerLevel = 0 });
                gate.Restrict();
            }
            Assert.True(checkedByPump.Wait(TimeSpan.FromSeconds(5)));
        }
        finally { Assert.True(pump.Complete(TimeSpan.FromSeconds(5))); }
        Assert.DoesNotContain(click.Frame, applied);
    }

    [Fact]
    public void A_follow_failure_changes_the_reason_until_the_next_epoch()
    {
        var gate = Started();
        gate.Observe(Winlogon, RemoteDesktopKind.SecurePrompt, 150);
        gate.Report(_ => true, _ => true);
        gate.ReportFollowFailure();
        Assert.Equal(RemoteDesktopReason.CannotFollow, gate.Reason);
        Assert.True(gate.ReportPending);
        // 再看一次还是同样的界面：原因不变
        Assert.False(gate.Observe(Winlogon, RemoteDesktopKind.SecurePrompt, 200));
        Assert.Equal(RemoteDesktopReason.CannotFollow, gate.Reason);
        Assert.True(gate.BumpEpoch());
        Assert.Equal(RemoteDesktopReason.NotYet, gate.Reason);
    }

    /// <summary>
    /// 以前的设计里的空子：一个点击在围栏关着时收到，键鼠线程还没处理；这时 DesktopSeen 到了（围栏开了），点击不能因此放过去——
    /// 它带着收到时的"围栏关着"。
    /// </summary>
    [Fact]
    public void An_input_received_while_the_fence_was_closed_stays_dropped_after_desktop_seen()
    {
        var gate = Started(UacAllowed);
        gate.Observe(Winlogon, RemoteDesktopKind.SecurePrompt, 150);
        gate.Observe(Winlogon, RemoteDesktopKind.SecurePrompt, 250);
        var applied = new List<ControlFrame>();
        using var released = new ManualResetEventSlim();
        using var processed = new ManualResetEventSlim();
        var after = new ControlFrame.MouseButton(RemoteMouseButton.Left, false);
        var pump = new InputPump(() => new FakeDesktopAttacher(() => "Winlogon"), gate,
            (item, attached) => gate.CanApply(item, attached),
            f =>
            {
                if (f is ControlFrame.ReleaseAll) released.Set();
                else applied.Add(f);
                if (f == after) processed.Set();
                return InputApplied.Sent;
            },
            () => { }, n => n == "Winlogon");
        pump.Start();
        try
        {
            // 键鼠线程先挂到 Winlogon 上（这一步只有全部松开会切过去；以后每个输入之前都会）
            pump.RequestReleaseAll();
            Assert.True(released.Wait(TimeSpan.FromSeconds(5)));
            var click = new ControlFrame.MouseButton(RemoteMouseButton.Left, true);
            lock (gate)
            {
                // 持锁排入点击、处理回执，键鼠线程只能在回执之后检查这个点击。
                Assert.True(pump.Post(Item(gate, click)));
                gate.MarkFresh(100);
                // 同一次读到的下一帧就是 DesktopSeen
                Assert.Equal(GateControl.Handled, gate.OnControl(new ControlFrame.DesktopSeen(gate.Epoch)));
                Assert.True(gate.FenceOpen);
            }
            // 围栏开了以后收到的照常发
            lock (gate) Assert.True(pump.Post(Item(gate, after)));
            Assert.True(processed.Wait(TimeSpan.FromSeconds(5)));
            lock (gate) Assert.Equal([after], applied);
        }
        finally
        {
            pump.Complete(TimeSpan.FromSeconds(2));
        }
    }
}
