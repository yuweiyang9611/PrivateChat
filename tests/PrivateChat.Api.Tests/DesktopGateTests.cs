using PrivateChat.Agent.Input;
using PrivateChat.Agent.Platform;
using PrivateChat.Agent.Session;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Api.Tests;

/// <summary>
/// 服务模式的桌面状态（DesktopGate）：变紧马上生效、变松要连着两次隔至少 100 ms；换到另一个能看的界面先停、再等两次；
/// ViewerHello 只在看准了的界面上马上多给；隔了 1 秒以上算新的一段；换控制端重来；报给控制端没发出去下次再发；剪贴板只在平常桌面上；
/// 老网页、不回 DesktopSeen 的网页在安全界面上一律看不了；围栏只认会回 DesktopSeen 的控制端说的，画面确认（FrameAck）不算；
/// 收到时围栏还关着的输入，之后围栏开了也不发。
/// </summary>
public class DesktopGateTests
{
    private static readonly DesktopSnapshot Default = DesktopSnapshot.Normal(1);
    private static readonly DesktopSnapshot Winlogon = Default with { Name = "Winlogon" };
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

    private static DesktopGate Gate(Func<RemoteDesktopKind, (DesktopAccess, RemoteDesktopReason)>? decide = null, RemoteSessionMode mode = RemoteSessionMode.Control)
        => new(mode, decide ?? Today);

    /// <summary>以后的规矩（UAC 只能看、不能操作）。</summary>
    private static (DesktopAccess, RemoteDesktopReason) UacSeeOnly(RemoteDesktopKind kind) => kind switch
    {
        RemoteDesktopKind.Normal => (new DesktopAccess(true, true), RemoteDesktopReason.None),
        RemoteDesktopKind.SecurePrompt => (new DesktopAccess(true, false), RemoteDesktopReason.None),
        _ => (DesktopAccess.None, RemoteDesktopReason.NotYet),
    };

    /// <summary>平常桌面上看准了（两次隔 100 ms）。viewer：控制端的 ViewerHello（默认是以后会回 DesktopSeen 的网页）。</summary>
    private static DesktopGate Started(Func<RemoteDesktopKind, (DesktopAccess, RemoteDesktopReason)>? decide = null, long at = 0, RemoteViewerFeatures viewer = Acks)
    {
        var gate = Gate(decide);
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
    public void A_gap_over_one_second_starts_a_new_epoch_and_restarts_widening()
    {
        var gate = Started();
        var epoch = gate.Epoch;
        var item = Item(gate);
        Assert.False(gate.Observe(Default, RemoteDesktopKind.Normal, 1100)); // 隔 1 秒整：不算
        Assert.True(gate.Observe(Default, RemoteDesktopKind.Normal, 2101));
        Assert.Equal((epoch + 1) & 0xFFFF, gate.Epoch);
        Assert.False(gate.CanApply(item, "Default"));

        // 等着变松时隔了 1 秒以上：从头看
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
        var now = 200L;
        while (gate.Epoch != 0xFFFF) Assert.True(gate.Observe(Default, RemoteDesktopKind.Normal, now += 1001));
        Assert.True(gate.Observe(Default, RemoteDesktopKind.Normal, now + 1001));
        Assert.Equal(0, gate.Epoch);
        Assert.Equal(0, RemoteFrames.ParseDesktop(RemoteFrames.Desktop(gate.Frame()))!.Epoch);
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
        // ViewerHello 不带 FollowsDesktop：还是看不了
        Assert.True(gate.SetViewer(RemoteViewerFeatures.None));
        Assert.False(gate.Access.See);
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
        // 看准了以后来回发 ViewerHello：变紧马上，再变松也马上（界面没变）
        Assert.True(gate.SetViewer(RemoteViewerFeatures.None));
        Assert.False(gate.Access.See);
        Assert.True(gate.SetViewer(Acks));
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

        var view = new DesktopGate(RemoteSessionMode.View, kind => (new DesktopAccess(true, false), RemoteDesktopReason.None));
        view.Observe(Default, RemoteDesktopKind.Normal, 0);
        view.Observe(Default, RemoteDesktopKind.Normal, 100);
        Assert.False(view.CanUseClipboard(view.Generation));
        Assert.False(view.CanApply(Item(view), "Default"));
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
        gate.OnSeen(gate.Epoch);
        Assert.True(gate.CanApply(Item(gate), "Default"));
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

    [Fact]
    public void A_viewer_that_stops_acking_leaves_no_fence_behind()
    {
        var gate = Started(UacAllowed);
        gate.Observe(Winlogon, RemoteDesktopKind.SecurePrompt, 150);
        gate.Observe(Winlogon, RemoteDesktopKind.SecurePrompt, 250);
        gate.Observe(Default, RemoteDesktopKind.Normal, 300);
        Assert.True(gate.Observe(Default, RemoteDesktopKind.Normal, 400));
        Assert.True(gate.FenceArmed);
        // 又说了一次 ViewerHello、不带 AcksDesktop：它开不了围栏，不能就这样一直挡着
        Assert.False(gate.SetViewer(RemoteViewerFeatures.FollowsDesktop));
        Assert.False(gate.FenceArmed);
        Assert.True(gate.CanApply(Item(gate), "Default"));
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
        FakeDesktopAttacher? attacher = null;
        var pump = new InputPump(() => attacher = new FakeDesktopAttacher(() => "Winlogon"), gate,
            (item, attached) => gate.CanApply(item, attached),
            f =>
            {
                if (f is not ControlFrame.ReleaseAll) applied.Add(f);
                return InputApplied.Sent;
            },
            () => { }, n => n == "Winlogon");
        pump.Start();
        try
        {
            // 键鼠线程先挂到 Winlogon 上（这一步只有全部松开会切过去；以后每个输入之前都会）
            pump.RequestReleaseAll();
            Assert.True(SpinWait.SpinUntil(() => attacher?.Current == "Winlogon", 5000));
            var click = new ControlFrame.MouseButton(RemoteMouseButton.Left, true);
            lock (gate)
            {
                // 键鼠线程卡在这把锁上（先塞一个进去让它取走）
                Assert.True(pump.Post(Item(gate, new ControlFrame.MouseMove(0.5f, 0.5f))));
                Assert.True(SpinWait.SpinUntil(() => pump.Pending == 0, 5000));
                Assert.True(pump.Post(Item(gate, click)));
                // 同一次读到的下一帧就是 DesktopSeen
                Assert.Equal(GateControl.Handled, gate.OnControl(new ControlFrame.DesktopSeen(gate.Epoch)));
                Assert.True(gate.FenceOpen);
            }
            // 围栏开了以后收到的照常发
            var after = new ControlFrame.MouseButton(RemoteMouseButton.Left, false);
            lock (gate) Assert.True(pump.Post(Item(gate, after)));
            Assert.True(SpinWait.SpinUntil(() =>
            {
                lock (gate) return applied.Count >= 1;
            }, 5000));
            Thread.Sleep(100);
            lock (gate) Assert.Equal([after], applied);
        }
        finally
        {
            pump.Complete(TimeSpan.FromSeconds(2));
        }
    }
}
