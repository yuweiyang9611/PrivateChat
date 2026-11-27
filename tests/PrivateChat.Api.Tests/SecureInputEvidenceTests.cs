using PrivateChat.Agent.Input;
using PrivateChat.Agent.Platform;
using PrivateChat.Agent.Service;
using PrivateChat.Agent.Session;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Api.Tests;

/// <summary>
/// f9b 复查的几条：只有真送进系统的才算"锁屏上操作了"；不让发的松开欠着、等能发的界面上全部松开；全部松开也要先过最后那道闸；
/// 重新锁屏的记录带版本号（旧的盖不掉新的）；Pending 只按真送进去的操作算（工作进程没了才连"问过许可的"也算）。
/// </summary>
public class SecureInputEvidenceTests
{
    private sealed class SwitchSink : IInputSink
    {
        public bool Works = true;
        public readonly List<string> Delivered = [];

        private bool Add(string e)
        {
            if (!Works) return false;
            Delivered.Add(e);
            return true;
        }

        public bool MouseMove(int x, int y) => Add($"move {x},{y}");
        public bool MouseButton(RemoteMouseButton button, bool down) => Add($"{button} {(down ? "down" : "up")}");
        public bool Wheel(int dx, int dy) => Add($"wheel {dx},{dy}");
        public bool Key(ushort scanCode, bool down) => Add($"key {scanCode:x} {(down ? "down" : "up")}");
        public bool Text(string text) => Add($"text {text}");
    }

    [Fact]
    public void Only_input_that_reached_the_sink_counts_as_delivered()
    {
        var sink = new SwitchSink();
        var input = new InputController(sink, keepFailedUps: true);
        Assert.True(input.Wheel(0, 0)); // 零滚动：没什么可发，不算
        Assert.True(input.Text(""));
        Assert.True(input.MouseButton(RemoteMouseButton.Left, false)); // 没按下过的松开：忽略，不算
        Assert.Equal(0, input.Delivered);
        sink.Works = false;
        Assert.False(input.Key(0x1E, true)); // sink 没收下：不算
        Assert.False(input.Text("a"));
        Assert.Equal(0, input.Delivered);
        sink.Works = true;
        Assert.True(input.Key(0x1E, true));
        Assert.True(input.Text("bc"));
        Assert.True(input.Wheel(0, 120));
        Assert.Equal(3, input.Delivered);
    }

    [Fact]
    public void A_key_up_the_gate_refuses_is_owed_and_release_all_also_passes_before_apply()
    {
        var gate = new object();
        var applied = new List<ControlFrame>();
        var allowApply = true;
        var allowRelease = false;
        using var done = new SemaphoreSlim(0);
        var pump = new InputPump(() => new FakeDesktopAttacher(() => "Winlogon"), gate, (_, _) => allowApply,
            f =>
            {
                applied.Add(f);
                done.Release();
                return InputApplied.Sent;
            }, () => { }, n => n == "Default")
        {
            Target = () => "Winlogon",
            // 全部松开之前也问一次（最后那道闸：围栏、新鲜、没在收尾）
            BeforeApply = item => item.Frame is not ControlFrame.ReleaseAll || Volatile.Read(ref allowRelease),
            ReleaseAllowed = (current, now) => current == now,
        };
        pump.Start();
        try
        {
            Assert.True(pump.Post(new InputItem(new ControlFrame.Key(0x1D, true), 0)));
            Assert.True(done.Wait(TimeSpan.FromSeconds(5)));
            // 界面刚换、这一下不让发：松开不丢，欠着
            lock (gate) allowApply = false;
            Assert.True(pump.Post(new InputItem(new ControlFrame.Key(0x1D, false), 0)));
            Assert.False(done.Wait(TimeSpan.FromMilliseconds(3 * InputPump.RetryMs)));
            lock (gate) Assert.Equal([new ControlFrame.Key(0x1D, true)], applied);
            // 确认了能发：欠着的全部松开补出去
            lock (gate) allowApply = true;
            Volatile.Write(ref allowRelease, true);
            Assert.True(done.Wait(TimeSpan.FromSeconds(5)));
            lock (gate) Assert.Equal([new ControlFrame.Key(0x1D, true), new ControlFrame.ReleaseAll()], applied);
        }
        finally { Assert.True(pump.Complete(TimeSpan.FromSeconds(5))); }
    }

    [Fact]
    public void Relock_records_are_versioned_and_an_older_write_does_not_replace_a_newer_one()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"relock-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var pending = new RelockMarker(Guid.NewGuid(), 2, DateTime.UtcNow, 100, RelockState.Pending, 900, null, null, false, true, Guid.NewGuid(), "家人", false,
                Version: 1);
            var localUse = pending with { State = RelockState.LocalUse, Version = 2 };
            Assert.True(localUse.SaveIfNewer(dir));
            Assert.False(pending.SaveIfNewer(dir));
            Assert.Equal(RelockState.LocalUse, RelockMarker.Read(RelockMarker.PathFor(dir, pending.Id))!.State);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void A_pending_record_counts_only_delivered_operations_unless_the_worker_was_lost()
    {
        var marker = new RelockMarker(Guid.NewGuid(), 2, DateTime.UtcNow, 100, RelockState.Pending, 5000, null, null, false, true, Guid.NewGuid(), "家人", false);
        Assert.Null(marker.LastActivityAt(workerLost: false)); // 只拿过许可、没送进去：不算
        Assert.Equal(5000, marker.LastActivityAt(workerLost: true));
        marker = marker with { LastOperatedAt = 4000 };
        Assert.Equal(4000, marker.LastActivityAt(false));
        Assert.Equal(5000, marker.LastActivityAt(true));

        // 账本：只问过许可的不算"操作了"（给电脑前的人的话里说"看了"）
        var t = new RelockTracker();
        t.OnOperating(1000);
        Assert.False(t.Operated);
        t.OnOperated(1100);
        Assert.True(t.Operated);
    }
}
