using System.Drawing;
using PrivateChat.Agent.Input;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Api.Tests;

/// <summary>
/// 服务模式里管理员权限的窗口收不收远程的键鼠（InputTargetPolicy / InputTargetFilter）：移动、松开、全部松开一律放行；
/// 按下、滚轮、文字、特殊键落在 High / System / consent.exe / 认不出来的窗口上时挡掉，除非这次远程能处理 UAC。
/// </summary>
public class InputTargetFilterTests
{
    private static readonly InputEventKind[] PassingKinds = [InputEventKind.MouseMove, InputEventKind.ButtonUp, InputEventKind.KeyUp, InputEventKind.ReleaseAll];
    private static readonly InputEventKind[] GatedKinds = [InputEventKind.ButtonDown, InputEventKind.Wheel, InputEventKind.KeyDown, InputEventKind.Text, InputEventKind.Special];

    [Fact]
    public void Every_kind_is_either_always_passing_or_gated()
        => Assert.Equal(Enum.GetValues<InputEventKind>().Order(), PassingKinds.Concat(GatedKinds).Order());

    public static TheoryData<InputEventKind> Passing() => Data(PassingKinds);
    public static TheoryData<InputEventKind> Gated() => Data(GatedKinds);

    private static TheoryData<InputEventKind> Data(IEnumerable<InputEventKind> kinds)
    {
        var data = new TheoryData<InputEventKind>();
        foreach (var kind in kinds) data.Add(kind);
        return data;
    }

    [Theory]
    [MemberData(nameof(Passing))]
    public void Moves_ups_and_release_all_always_pass(InputEventKind kind)
    {
        foreach (var integrity in Enum.GetValues<TargetIntegrity>())
        foreach (var consent in new[] { false, true })
        foreach (var running in new[] { false, true })
        foreach (var uac in new[] { false, true })
            Assert.True(InputTargetPolicy.Allows(kind, new TargetInfo(7, integrity, consent, ConsentRunning: running), uac),
                $"{kind} {integrity} consent={consent} running={running} uac={uac}");
    }

    [Theory]
    [MemberData(nameof(Gated))]
    public void While_consent_is_running_gated_kinds_are_dropped_on_every_window(InputEventKind kind)
    {
        // 先看窗口、再 SendInput 中间有空子：UAC 提示（consent.exe）在跑时，平常的窗口也不给，别让控制端赶在它弹到前台时按到"是"
        foreach (var integrity in Enum.GetValues<TargetIntegrity>())
        {
            Assert.False(InputTargetPolicy.Allows(kind, new TargetInfo(7, integrity, ConsentRunning: true), false), $"{kind} {integrity}");
            Assert.True(InputTargetPolicy.Allows(kind, new TargetInfo(7, integrity, ConsentRunning: true), true), $"{kind} {integrity} uac");
        }
    }

    [Theory]
    [MemberData(nameof(Gated))]
    public void Downs_wheel_text_and_special_keys_skip_elevated_consent_and_unknown_windows(InputEventKind kind)
    {
        bool Allows(TargetIntegrity integrity, bool consent = false, bool uac = false) => InputTargetPolicy.Allows(kind, new TargetInfo(7, integrity, consent), uac);
        Assert.True(Allows(TargetIntegrity.Medium));
        Assert.True(Allows(TargetIntegrity.Low)); // 开始菜单、商店应用（AppContainer）
        Assert.False(Allows(TargetIntegrity.High));
        Assert.False(Allows(TargetIntegrity.System));
        Assert.False(Allows(TargetIntegrity.Unknown)); // 打不开的进程、找不到的窗口：拿不准就不放
        Assert.False(Allows(TargetIntegrity.Medium, consent: true));
        Assert.False(Allows(TargetIntegrity.System, consent: true));
        Assert.False(InputTargetPolicy.Allows(kind, TargetInfo.Unknown, false));
        // 能处理 UAC 的远程什么都不挡
        foreach (var integrity in Enum.GetValues<TargetIntegrity>())
        foreach (var consent in new[] { false, true })
            Assert.True(Allows(integrity, consent, uac: true), $"{kind} {integrity} consent={consent}");
    }

    [Theory]
    [InlineData(0x0000u, TargetIntegrity.Low)] // Untrusted
    [InlineData(0x1000u, TargetIntegrity.Low)]
    [InlineData(0x2000u, TargetIntegrity.Medium)]
    [InlineData(0x2100u, TargetIntegrity.Medium)] // Medium Plus
    [InlineData(0x3000u, TargetIntegrity.High)]
    [InlineData(0x4000u, TargetIntegrity.System)]
    [InlineData(0x5000u, TargetIntegrity.System)] // Protected process
    public void Integrity_rids_map_to_levels(uint rid, TargetIntegrity expected)
        => Assert.Equal(expected, InputTargetPolicy.FromRid(rid));

    /// <summary>假的 Windows：下一次问到的窗口是什么，问了几次、问的是鼠标还是键盘、带的位置。</summary>
    private sealed class FakeProbe : IInputTargetProbe
    {
        public TargetInfo Next = new(1, TargetIntegrity.Medium);
        public readonly List<(string Kind, Point? At)> Asked = [];

        public TargetInfo Pointer(Point? lastInjected)
        {
            Asked.Add(("pointer", lastInjected));
            return Next;
        }

        public TargetInfo Keyboard(Point? lastInjected)
        {
            Asked.Add(("keyboard", lastInjected));
            return Next;
        }
    }

    [Fact]
    public void Mouse_kinds_ask_at_the_last_injected_position_and_keyboard_kinds_ask_for_the_foreground()
    {
        var probe = new FakeProbe();
        var filter = new InputTargetFilter(probe);
        Assert.True(filter.Allows(InputEventKind.ButtonDown));
        filter.Moved(10, 20);
        Assert.True(filter.Allows(InputEventKind.Wheel));
        Assert.True(filter.Allows(InputEventKind.KeyDown));
        Assert.True(filter.Allows(InputEventKind.Text));
        Assert.True(filter.Allows(InputEventKind.Special));
        // 移动、松开不用问
        Assert.True(filter.Allows(InputEventKind.MouseMove));
        Assert.True(filter.Allows(InputEventKind.ButtonUp));
        Assert.True(filter.Allows(InputEventKind.KeyUp));
        Assert.Equal<(string, Point?)>(
            [("pointer", null), ("pointer", new Point(10, 20)), ("keyboard", new Point(10, 20)), ("keyboard", new Point(10, 20)), ("keyboard", new Point(10, 20))],
            probe.Asked);
    }

    [Fact]
    public void A_session_that_may_handle_uac_is_not_filtered_and_does_not_probe()
    {
        var probe = new FakeProbe { Next = new TargetInfo(1, TargetIntegrity.System, IsConsent: true) };
        var filter = new InputTargetFilter(probe) { UacAllowed = true };
        Assert.True(filter.Allows(InputEventKind.ButtonDown));
        Assert.True(filter.Allows(InputEventKind.Text));
        Assert.Empty(probe.Asked);
    }

    [Fact]
    public void Blocked_fires_once_per_window_and_again_after_a_new_controller()
    {
        var probe = new FakeProbe { Next = new TargetInfo(5, TargetIntegrity.High, Image: "Taskmgr.exe") };
        var filter = new InputTargetFilter(probe);
        var blocked = new List<TargetInfo>();
        filter.Blocked += blocked.Add;

        Assert.False(filter.Allows(InputEventKind.ButtonDown));
        Assert.False(filter.Allows(InputEventKind.KeyDown));
        Assert.False(filter.Allows(InputEventKind.Text));
        Assert.Single(blocked);
        Assert.Equal("Taskmgr.exe", blocked[0].Image);

        // 平常的窗口照常放行，不算换了窗口
        probe.Next = new TargetInfo(6, TargetIntegrity.Medium);
        Assert.True(filter.Allows(InputEventKind.ButtonDown));
        probe.Next = new TargetInfo(5, TargetIntegrity.High);
        Assert.False(filter.Allows(InputEventKind.ButtonDown));
        Assert.Single(blocked);

        // 另一个管理员权限的窗口：再说一次
        probe.Next = new TargetInfo(9, TargetIntegrity.System, IsConsent: true);
        Assert.False(filter.Allows(InputEventKind.Wheel));
        Assert.Equal(2, blocked.Count);

        filter.ResetNotice();
        Assert.False(filter.Allows(InputEventKind.Wheel));
        Assert.Equal(3, blocked.Count);
    }

    [Fact]
    public void A_uac_prompt_over_an_already_noticed_window_is_announced_again()
    {
        var probe = new FakeProbe { Next = new TargetInfo(6, TargetIntegrity.Medium, Image: "notepad.exe", ConsentRunning: true) };
        var filter = new InputTargetFilter(probe);
        var blocked = new List<TargetInfo>();
        filter.Blocked += blocked.Add;

        Assert.False(filter.Allows(InputEventKind.KeyDown));
        Assert.False(filter.Allows(InputEventKind.ButtonDown));
        Assert.Single(blocked);
        Assert.True(blocked[0].ConsentRunning);

        // UAC 提示没了：同一个窗口照常放行
        probe.Next = new TargetInfo(6, TargetIntegrity.Medium, Image: "notepad.exe");
        Assert.True(filter.Allows(InputEventKind.KeyDown));
        // 又弹了一次：再说一次
        probe.Next = new TargetInfo(6, TargetIntegrity.Medium, Image: "notepad.exe", ConsentRunning: true);
        Assert.False(filter.Allows(InputEventKind.KeyDown));
        Assert.Equal(2, blocked.Count);
    }

    [Fact]
    public void The_fixed_probe_reports_every_window_as_normal()
    {
        var probe = new FixedTargetProbe();
        Assert.Equal(TargetIntegrity.Medium, probe.Pointer(new Point(5000, 5000)).Integrity);
        Assert.Equal(TargetIntegrity.Medium, probe.Keyboard(null).Integrity);
    }

    [Theory]
    [InlineData(0, 0, false)]
    [InlineData(639, 360, false)]
    [InlineData(640, 360, true)]
    [InlineData(1279, 719, true)]
    [InlineData(1280, 360, false)] // 第二块显示器
    [InlineData(960, 720, false)] // 主显示器下面
    public void The_test_region_probe_marks_the_right_half_of_the_primary_screen_as_elevated(int x, int y, bool elevated)
    {
        var probe = new RegionTargetProbe(new Rectangle(0, 0, 1280, 720));
        var expected = elevated ? TargetIntegrity.High : TargetIntegrity.Medium;
        Assert.Equal(expected, probe.Pointer(new Point(x, y)).Integrity);
        // 键盘落在鼠标最后在的那一半上
        Assert.Equal(expected, probe.Keyboard(new Point(x, y)).Integrity);
        Assert.Equal(TargetIntegrity.Medium, probe.Pointer(null).Integrity);
    }
}

/// <summary>
/// InputController 带着 filter（服务模式）：挡掉的按下不记下、它的松开照样发，全部松开只松真发出去的；
/// 不带 filter（普通模式）和以前一样。
/// </summary>
public class InputControllerTests
{
    private static readonly Rectangle Primary = new(0, 0, 1280, 720);

    private sealed class RecordingSink : IInputSink
    {
        public readonly List<string> Events = [];
        public bool MouseMove(int x, int y) => Add($"move {x},{y}");
        public bool MouseButton(RemoteMouseButton button, bool down) => Add($"{button} {(down ? "down" : "up")}");
        public bool Wheel(int dx, int dy) => Add($"wheel {dx},{dy}");
        public bool Key(ushort scanCode, bool down) => Add($"key {scanCode:x} {(down ? "down" : "up")}");
        public bool Text(string text) => Add($"text {text}");

        private bool Add(string e)
        {
            Events.Add(e);
            return true;
        }
    }

    /// <summary>右半边是"管理员权限的窗口"（键盘落在鼠标最后在的那一半上）。</summary>
    private static (InputController Input, RecordingSink Sink, List<TargetInfo> Blocked) Create()
    {
        var sink = new RecordingSink();
        var filter = new InputTargetFilter(new RegionTargetProbe(Primary));
        var blocked = new List<TargetInfo>();
        filter.Blocked += blocked.Add;
        return (new InputController(sink, filter), sink, blocked);
    }

    [Fact]
    public void A_dropped_button_down_is_not_recorded_but_its_up_is_still_sent()
    {
        var (input, sink, blocked) = Create();
        input.MouseMove(Primary, 0.75f, 0.5f);
        input.MouseButton(RemoteMouseButton.Left, true);
        input.MouseButton(RemoteMouseButton.Left, false);
        Assert.Equal(["move 959,360", "Left up"], sink.Events);
        Assert.Single(blocked);
        // 没记下：全部松开时不去松它
        sink.Events.Clear();
        input.MouseButton(RemoteMouseButton.Right, true);
        input.ReleaseAll();
        Assert.Empty(sink.Events);
        // 只松一次：再来一个多余的松开照旧忽略
        input.MouseButton(RemoteMouseButton.Left, false);
        Assert.Empty(sink.Events);
    }

    [Fact]
    public void A_button_pressed_on_a_normal_window_is_released_over_an_elevated_one()
    {
        var (input, sink, _) = Create();
        input.MouseMove(Primary, 0.25f, 0.5f);
        input.MouseButton(RemoteMouseButton.Left, true);
        input.MouseMove(Primary, 0.75f, 0.5f);
        input.MouseButton(RemoteMouseButton.Left, false);
        Assert.Equal(["move 320,360", "Left down", "move 959,360", "Left up"], sink.Events);
    }

    [Fact]
    public void Release_all_releases_only_what_was_delivered()
    {
        var (input, sink, _) = Create();
        input.MouseMove(Primary, 0.25f, 0.5f);
        input.Key(0x1D, true); // Ctrl，在平常的窗口上
        input.MouseButton(RemoteMouseButton.Left, true);
        input.MouseMove(Primary, 0.75f, 0.5f);
        input.Key(0x2A, true); // Shift，在管理员权限的窗口上：挡掉
        input.MouseButton(RemoteMouseButton.Right, true); // 挡掉
        sink.Events.Clear();
        input.ReleaseAll();
        Assert.Equal(["key 1d up", "Left up"], sink.Events);
    }

    [Fact]
    public void A_dropped_key_down_is_not_sent_or_recorded_but_its_up_is_sent()
    {
        var (input, sink, _) = Create();
        input.MouseMove(Primary, 0.75f, 0.5f);
        input.Key(0x30, true);
        input.Key(0x30, false);
        Assert.Equal(["move 959,360", "key 30 up"], sink.Events);
        sink.Events.Clear();
        input.Key(0x30, true);
        input.ReleaseAll();
        Assert.Empty(sink.Events);
    }

    [Fact]
    public void Wheel_text_and_special_keys_over_an_elevated_window_are_dropped()
    {
        var (input, sink, blocked) = Create();
        input.MouseMove(Primary, 0.75f, 0.5f);
        input.Wheel(0, -120);
        Assert.True(input.Text("右边", out var textBlocked)); // 挡掉了：没发，告诉键鼠线程剩下的段别发了
        Assert.True(textBlocked);
        Assert.True(input.Special(RemoteSpecialKey.Win)); // 挡掉了，不是"做不到"
        Assert.True(input.Special(RemoteSpecialKey.TaskManager));
        Assert.False(input.Special(RemoteSpecialKey.CtrlAltDel)); // 照旧：只有系统服务能发
        Assert.Equal(["move 959,360"], sink.Events);
        Assert.Single(blocked);

        // 回到左半边：和以前一样
        sink.Events.Clear();
        input.MouseMove(Primary, 0.25f, 0.5f);
        input.Wheel(0, -120);
        Assert.True(input.Text("左边", out textBlocked));
        Assert.False(textBlocked);
        Assert.True(input.Special(RemoteSpecialKey.Win));
        Assert.Equal(["move 320,360", "wheel 0,-120", "text 左边", "key e05b down", "key e05b up"], sink.Events);
    }

    [Fact]
    public void Local_question_releases_pressed_keys_and_discards_remote_input_until_closed()
    {
        var sink = new RecordingSink();
        var input = new InputController(sink);
        input.ApplyRemote(() => input.Key(0x30, true));
        var question = input.SuspendForLocalQuestion();
        input.ApplyRemote(() => input.MouseButton(RemoteMouseButton.Left, true));
        Assert.False(input.ApplyRemote(() => input.Text("blocked")));
        question.Dispose();
        Assert.True(input.ApplyRemote(() => input.Text("allowed")));
        Assert.Equal(["key 30 down", "key 30 up", "text allowed"], sink.Events);
    }

    [Fact]
    public void Overlapping_local_questions_resume_only_after_the_last_one_and_disposing_twice_counts_once()
    {
        var sink = new RecordingSink();
        var input = new InputController(sink);
        var first = input.SuspendForLocalQuestion();
        var second = input.SuspendForLocalQuestion();
        first.Dispose();
        first.Dispose();
        Assert.False(input.ApplyRemote(() => input.Text("still blocked")));
        second.Dispose();
        Assert.True(input.ApplyRemote(() => input.Text("allowed")));
        Assert.Equal(["text allowed"], sink.Events);
    }

    [Fact]
    public void Without_a_filter_nothing_changes()
    {
        var sink = new RecordingSink();
        var input = new InputController(sink);
        input.MouseMove(Primary, 0.75f, 0.5f);
        input.MouseButton(RemoteMouseButton.Left, false); // 没按下过的松开：忽略
        input.MouseButton(RemoteMouseButton.Left, true);
        input.Key(0x30, true);
        input.Wheel(0, 120);
        input.Text("字");
        Assert.True(input.Special(RemoteSpecialKey.AltTab));
        Assert.False(input.Special(RemoteSpecialKey.CtrlAltDel));
        input.ReleaseAll();
        Assert.Equal(["move 959,360", "Left down", "key 30 down", "wheel 0,120", "text 字", "key 38 down", "key f down", "key f up", "key 38 up", "key 30 up", "Left up"], sink.Events);
    }
}
