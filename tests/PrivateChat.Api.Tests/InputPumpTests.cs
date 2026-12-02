using System.Drawing;
using PrivateChat.Agent.Input;
using PrivateChat.Agent.Platform;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Api.Tests;

/// <summary>
/// 服务模式的键鼠线程（InputPump）：按收到的顺序发、代数对不上的丢掉；拿着桌面状态锁的人往里塞东西不会卡住；
/// 队列满了、排着的文字太多了怎么办；全部松开在下一个输入之前；文字分段发（回车、Tab 单独一段）、中途不让发了或挡掉了就停；
/// 没送进去的松开挂上桌面后再发；Complete 之后不收；连着发了一阵就在锁外停一下（让等这把锁的 desktop-watch 进来）。
/// </summary>
public class InputPumpTests
{
    /// <summary>一个起好的键鼠线程：apply 记下发了什么（拿着 Gate 调的），结果、能不能发、输入桌面都能换。</summary>
    private sealed class Harness : IDisposable
    {
        public readonly object Gate = new();
        private readonly List<ControlFrame> _applied = [];
        public volatile Func<InputItem, bool> CanApply = _ => true;
        public volatile Func<ControlFrame, InputApplied> Result = _ => InputApplied.Sent;
        public volatile string Desktop = "Default";
        public int Rechecks;
        /// <summary>连着发了一阵、在锁外停一下的次数（这里只记数，不真停）；其中拿着 Gate 时停的（不该有）。</summary>
        public int GaveWay;
        public int GaveWayHoldingGate;
        public FakeDesktopAttacher? Attacher;
        public readonly InputPump Pump;

        public Harness(Func<long>? now = null, Func<ControlFrame, bool>? apply = null)
        {
            Pump = new InputPump(() => Attacher = new FakeDesktopAttacher(() => Desktop), Gate, (item, _) => CanApply(item),
                apply is null
                    ? f =>
                    {
                        _applied.Add(f);
                        return Result(f);
                    }
                    : f => apply(f) ? InputApplied.Sent : InputApplied.Failed,
                () => Interlocked.Increment(ref Rechecks), n => n == "Default")
            {
                Now = now ?? (() => Environment.TickCount64),
                GiveWay = () =>
                {
                    if (Monitor.IsEntered(Gate)) Interlocked.Increment(ref GaveWayHoldingGate);
                    Interlocked.Increment(ref GaveWay);
                },
            };
            Pump.Start();
        }

        public ControlFrame[] Applied()
        {
            lock (Gate) return [.. _applied];
        }

        public bool Post(ControlFrame frame, int generation = 0) => Pump.Post(new InputItem(frame, generation));

        /// <summary>拿着 Gate 时塞一个进去，等键鼠线程把它取走（它接着就卡在 Gate 上）。</summary>
        public void BlockOn(ControlFrame frame, int generation = 0)
        {
            Assert.True(Post(frame, generation));
            Assert.True(SpinWait.SpinUntil(() => Pump.Pending == 0, 5000), "键鼠线程没把第一个取走");
        }

        public void Dispose() => Pump.Complete(TimeSpan.FromSeconds(2));
    }

    private static ControlFrame Down(ushort scan) => new ControlFrame.Key(scan, true);
    private static ControlFrame Up(ushort scan) => new ControlFrame.Key(scan, false);
    private static ControlFrame Move(float x) => new ControlFrame.MouseMove(x, 0.5f);
    private static readonly ControlFrame Release = new ControlFrame.ReleaseAll();

    private static bool Eventually(Func<bool> condition, int ms = 5000) => SpinWait.SpinUntil(condition, ms);

    [Fact]
    public void Ten_thousand_mixed_frames_arrive_in_order()
    {
        using var h = new Harness();
        var sent = new List<ControlFrame>();
        for (var i = 0; i < 10_000; i++)
        {
            // 移动不挨着（挨着的移动在排得深时会只留最后一个）
            ControlFrame frame = (i % 6) switch
            {
                0 => Down((ushort)(0x10 + i % 20)),
                1 => Move(i / 10_000f),
                2 => new ControlFrame.MouseButton(RemoteMouseButton.Left, i % 4 == 0),
                3 => new ControlFrame.Wheel(0, (short)(i % 7 - 3)),
                4 => new ControlFrame.Text($"t{i}"),
                _ => Up((ushort)(0x10 + i % 20)),
            };
            sent.Add(frame);
            // 收的一方一般比发的快；这里不让队列满（满了会丢按下）
            Assert.True(Eventually(() => h.Pump.Pending < InputPump.Capacity - 8), "键鼠线程不处理了");
            Assert.True(h.Post(frame));
        }
        Assert.True(Eventually(() => h.Applied().Length >= sent.Count, 20_000), $"只发了 {h.Applied().Length} 个");
        Assert.Equal(sent, h.Applied());
    }

    [Fact]
    public void Items_from_an_old_generation_are_dropped()
    {
        using var h = new Harness();
        var generation = 1;
        var dropped = 0;
        h.Pump.Dropped += () => Interlocked.Increment(ref dropped);
        h.CanApply = item => item.Generation == Volatile.Read(ref generation);
        lock (h.Gate)
        {
            h.BlockOn(Down(0x1E), generation: 1); // 已经取走了，还没发
            Assert.True(h.Post(Down(0x30), generation: 1));
            // 换了控制端 / 进了锁屏：代数变了，排着的（和取走了还没发的）都作废
            Volatile.Write(ref generation, 2);
            Assert.True(h.Post(Down(0x2E), generation: 2));
        }
        Assert.True(Eventually(() => h.Applied().Length == 1));
        Thread.Sleep(100);
        Assert.Equal([Down(0x2E)], h.Applied());
        Assert.Equal(2, Volatile.Read(ref dropped));
    }

    [Fact]
    public async Task A_caller_holding_the_gate_lock_can_fill_the_queue_and_still_post_and_release_without_blocking()
    {
        using var h = new Harness();
        var done = Task.Run(() =>
        {
            lock (h.Gate)
            {
                h.BlockOn(Down(0x1E)); // 键鼠线程卡在 Gate 上
                for (var i = 0; i < InputPump.Capacity; i++) Assert.True(h.Post(Move(i / (float)InputPump.Capacity)));
                Assert.Equal(InputPump.Capacity, h.Pump.Pending);
                // 满了以后再塞、要全部松开，都马上返回（以前的方案在这里会互相等死）
                for (var i = 0; i < 1000; i++)
                {
                    h.Post(Down(0x30));
                    h.Post(Up(0x30));
                    h.Post(new ControlFrame.Text("字"));
                    h.Pump.RequestReleaseAll();
                }
            }
        });
        Assert.True(await Task.WhenAny(done, Task.Delay(TimeSpan.FromSeconds(10))) == done, "拿着锁往队列里塞东西卡住了");
        await done; // 里面的断言没过就在这里抛出来
        // 放开锁以后照样处理完，最后全部松开
        Assert.True(Eventually(() => h.Applied() is { Length: > 0 } a && a[^1] is ControlFrame.ReleaseAll));
    }

    [Fact]
    public void A_full_queue_replaces_the_tail_move_turns_ups_into_a_release_after_the_queue_and_drops_downs_and_text()
    {
        using var h = new Harness();
        var overflowed = 0;
        var dropped = 0;
        h.Pump.Dropped += () => Interlocked.Increment(ref dropped);
        h.Pump.Overflowed += () => Interlocked.Increment(ref overflowed);
        lock (h.Gate)
        {
            h.BlockOn(Move(0.1f));
            for (var i = 0; i < InputPump.Capacity - 1; i++) Assert.True(h.Post(Down(0x1E)));
            Assert.True(h.Post(Move(0.5f))); // 队尾是移动
            Assert.Equal(InputPump.Capacity, h.Pump.Pending);

            Assert.True(h.Post(Move(0.9f))); // 换掉队尾那个移动
            Assert.Equal(0, dropped);
            Assert.True(h.Post(Up(0x1E))); // 变成"排着的处理完以后全部松开"
            Assert.True(h.Post(new ControlFrame.MouseButton(RemoteMouseButton.Left, false)));
            Assert.False(h.Post(Down(0x30)));
            Assert.False(h.Post(new ControlFrame.MouseButton(RemoteMouseButton.Left, true)));
            Assert.False(h.Post(new ControlFrame.Wheel(0, -120)));
            Assert.False(h.Post(new ControlFrame.SpecialKey(RemoteSpecialKey.Win)));
            Assert.False(h.Post(new ControlFrame.Text("丢掉的字")));
            Assert.False(h.Post(new ControlFrame.Text("又一段")));
            Assert.Equal(6, dropped);
            Assert.Equal(1, overflowed); // 满着的这一阵只说一次
        }
        Assert.True(Eventually(() => h.Applied() is { Length: > 0 } a && a[^1] is ControlFrame.ReleaseAll));
        Thread.Sleep(100);
        var applied = h.Applied();
        Assert.Equal(1 + (InputPump.Capacity - 1) + 1 + 1, applied.Length);
        Assert.Equal(Move(0.1f), applied[0]);
        Assert.Equal(Move(0.9f), applied[^2]);
        Assert.DoesNotContain(Move(0.5f), applied);
        // 全部松开在排着的按下之后：不会先松、再按下去卡住
        Assert.Equal(InputPump.Capacity - 1, applied.Count(f => f == Down(0x1E)));
        Assert.Single(applied, f => f is ControlFrame.ReleaseAll);
        Assert.DoesNotContain(applied, f => f is ControlFrame.Text or ControlFrame.Wheel or ControlFrame.SpecialKey or ControlFrame.MouseButton or ControlFrame.Key { Down: false });
        Assert.DoesNotContain(Down(0x30), applied);

        // 有地方了又照常收
        Assert.True(h.Post(new ControlFrame.Text("又能打字了")));
        Assert.True(Eventually(() => h.Applied()[^1] == new ControlFrame.Text("又能打字了")));
    }

    [Fact]
    public void A_queue_that_stays_full_for_two_seconds_is_reported_stuck_once()
    {
        long now = 1000;
        using var h = new Harness(() => Interlocked.Read(ref now));
        var stuck = 0;
        h.Pump.Stuck += () => Interlocked.Increment(ref stuck);
        lock (h.Gate)
        {
            h.BlockOn(Down(0x1E));
            for (var i = 0; i < InputPump.Capacity; i++) h.Post(Down(0x1E));
            h.Post(Down(0x30)); // 满了：开始算
            Interlocked.Add(ref now, InputPump.StuckMs - 1);
            h.Post(Down(0x30));
            Assert.Equal(0, stuck);
            Interlocked.Add(ref now, 1);
            h.Post(Down(0x30));
            h.Post(Down(0x30));
            Assert.Equal(1, stuck);
        }
    }

    [Fact]
    public void Consecutive_moves_are_coalesced_only_when_the_queue_is_deep()
    {
        using var h = new Harness();
        lock (h.Gate)
        {
            h.BlockOn(Down(0x1E));
            for (var i = 0; i < 20; i++) h.Post(Move(i / 100f));
        }
        Assert.True(Eventually(() => h.Applied().Length == 21));
        Assert.Equal(Enumerable.Range(0, 20).Select(i => Move(i / 100f)), h.Applied().Skip(1));

        using var deep = new Harness();
        var dropped = 0;
        deep.Pump.Dropped += () => Interlocked.Increment(ref dropped);
        lock (deep.Gate)
        {
            deep.BlockOn(Down(0x1E));
            for (var i = 0; i < 200; i++) deep.Post(Move(i / 1000f));
            deep.Post(Down(0x30));
        }
        Assert.True(Eventually(() => deep.Applied() is { Length: > 0 } a && a[^1] == Down(0x30)));
        var moves = deep.Applied().OfType<ControlFrame.MouseMove>().Select(m => m.X).ToArray();
        Assert.True(moves.Length < 200, $"深的时候没合并：{moves.Length} 个移动");
        Assert.True(moves.Length >= InputPump.CoalesceDepth - 1, $"合并得太多了：{moves.Length} 个移动");
        Assert.Equal(199 / 1000f, moves[^1]); // 最后一个移动一定在
        Assert.Equal(moves.Order(), moves); // 顺序不变
        Assert.Equal(0, Volatile.Read(ref dropped));
    }

    [Fact]
    public void The_release_flag_is_handled_before_the_next_item()
    {
        using var h = new Harness();
        lock (h.Gate)
        {
            h.BlockOn(Down(0x1E));
            h.Post(Down(0x30));
            h.Pump.RequestReleaseAll();
        }
        Assert.True(Eventually(() => h.Applied().Length == 3));
        Assert.Equal([Down(0x1E), Release, Down(0x30)], h.Applied());
    }

    [Fact]
    public void A_release_all_from_the_controller_keeps_its_place_and_skips_the_gate()
    {
        using var h = new Harness();
        lock (h.Gate)
        {
            h.BlockOn(Down(0x1E));
            h.Post(Release);
            h.Post(Down(0x30));
        }
        Assert.True(Eventually(() => h.Applied().Length == 3));
        Assert.Equal([Down(0x1E), Release, Down(0x30)], h.Applied());

        // 控制端不在、会话在收尾（canApply 一律不行）：全部松开照样发，别的不发
        h.CanApply = _ => false;
        h.Post(Down(0x2E));
        h.Post(Release);
        h.Pump.RequestReleaseAll();
        Assert.True(Eventually(() => h.Applied().Length == 5));
        Thread.Sleep(100);
        Assert.Equal([Down(0x1E), Release, Down(0x30), Release, Release], h.Applied());
    }

    [Fact]
    public void Text_goes_out_in_chunks_and_a_gate_flip_in_the_middle_stops_the_rest()
    {
        var text = string.Concat(Enumerable.Range(0, 2048).Select(i => (char)('a' + i % 26)));
        var open = true;
        using var h = new Harness();
        h.CanApply = _ => Volatile.Read(ref open);
        h.Result = f =>
        {
            // 第三段发完：进了锁屏 / 换了控制端
            if (f is ControlFrame.Text && h.Applied().Length == 3) Volatile.Write(ref open, false);
            return InputApplied.Sent;
        };
        h.Post(new ControlFrame.Text(text));
        Assert.True(Eventually(() => h.Applied().Length == 3));
        Thread.Sleep(200);
        var chunks = h.Applied().Cast<ControlFrame.Text>().Select(t => t.Value).ToArray();
        Assert.Equal(3, chunks.Length);
        Assert.All(chunks, c => Assert.Equal(InputPump.TextChunk, c.Length));
        Assert.Equal(text[..(3 * InputPump.TextChunk)], string.Concat(chunks));
    }

    /// <summary>
    /// 这把锁不排队，刚放开的线程马上又能拿到：长文字一段接一段发的时候，等着它的 desktop-watch 会一直拿不到。
    /// 所以连着发了 25 ms 就在锁外停一下；歇过（队列空了、等过）就从头算，平常一个一个来的键鼠不停。
    /// </summary>
    [Fact]
    public void A_long_run_of_chunks_gives_way_outside_the_lock_every_25_ms()
    {
        long now = 0;
        using var h = new Harness(() => Interlocked.Read(ref now));
        // 每发一段过 10 ms
        h.Result = _ =>
        {
            Interlocked.Add(ref now, 10);
            return InputApplied.Sent;
        };
        const int chunks = 64;
        var text = string.Concat(Enumerable.Range(0, chunks * InputPump.TextChunk).Select(i => (char)('a' + i % 26)));
        h.Post(new ControlFrame.Text(text));
        Assert.True(Eventually(() => h.Applied().Length == chunks));
        // 第 4 段之前第一次停（已经连着发了 30 ms），之后每 3 段一次；都在锁外
        Assert.InRange(Volatile.Read(ref h.GaveWay), chunks / 3 - 1, chunks / 3 + 1);
        Assert.Equal(0, Volatile.Read(ref h.GaveWayHoldingGate));
        Assert.Equal(text, string.Concat(h.Applied().Cast<ControlFrame.Text>().Select(t => t.Value)));

        // 歇过以后从头算：一个一个来的不停，哪怕离上一个已经很久了
        var before = Volatile.Read(ref h.GaveWay);
        for (var i = 0; i < 3; i++)
        {
            Thread.Sleep(100); // 等键鼠线程处理完、歇下来
            Interlocked.Add(ref now, 1000);
            h.Post(Down(0x1E));
            var expected = chunks + i + 1;
            Assert.True(Eventually(() => h.Applied().Length == expected));
        }
        Assert.Equal(before, Volatile.Read(ref h.GaveWay));
    }

    [Fact]
    public void Text_chunks_never_split_a_surrogate_pair_and_join_back_to_the_text()
    {
        var text = new string('x', InputPump.TextChunk - 1) + "😀" + string.Concat(Enumerable.Repeat("你好😀", 40)) + "end";
        using var h = new Harness();
        h.Post(new ControlFrame.Text(text));
        Assert.True(Eventually(() => string.Concat(h.Applied().Cast<ControlFrame.Text>().Select(t => t.Value)) == text));
        var chunks = h.Applied().Cast<ControlFrame.Text>().Select(t => t.Value).ToArray();
        Assert.Equal(InputPump.TextChunk - 1, chunks[0].Length);
        Assert.All(chunks, c =>
        {
            Assert.InRange(c.Length, 1, InputPump.TextChunk);
            Assert.False(char.IsHighSurrogate(c[^1]), "一对代理项被拆开了");
            Assert.False(char.IsLowSurrogate(c[0]), "一对代理项被拆开了");
        });
    }

    [Fact]
    public void Enter_and_tab_go_out_as_chunks_of_their_own()
    {
        // 先看窗口再发的空子里漏到管理员权限窗口上的一段，不能连回车一起（一行命令打进去就提交了）
        var line = "net user a Pw1! /add & rem 12345";
        Assert.Equal(InputPump.TextChunk, line.Length);
        var text = line + "\n" + "ab\tcd\n\n" + new string('x', 40) + "\r\nend\t";
        using var h = new Harness();
        h.Post(new ControlFrame.Text(text));
        Assert.True(Eventually(() => string.Concat(h.Applied().Cast<ControlFrame.Text>().Select(t => t.Value)) == text));
        var chunks = h.Applied().Cast<ControlFrame.Text>().Select(t => t.Value).ToArray();
        Assert.Equal([line, "\n", "ab", "\t", "cd", "\n", "\n", new string('x', 32), "xxxxxxxx\r", "\n", "end", "\t"], chunks);
    }

    [Fact]
    public void A_blocked_chunk_stops_the_rest_of_the_text()
    {
        var text = new string('a', 5 * InputPump.TextChunk);
        using var h = new Harness();
        // 第二段时管理员权限的窗口到了前台：挡掉，剩下的不发（不留中间缺一截的字，也不再给它机会）
        h.Result = f => f is ControlFrame.Text && h.Applied().Length == 2 ? InputApplied.Blocked : InputApplied.Sent;
        h.Post(new ControlFrame.Text(text));
        h.Post(Down(0x1E)); // 后面的输入照常发
        Assert.True(Eventually(() => h.Applied().Length == 3));
        Thread.Sleep(100);
        Assert.Equal([new ControlFrame.Text(text[..InputPump.TextChunk]), new ControlFrame.Text(text[InputPump.TextChunk..(2 * InputPump.TextChunk)]), Down(0x1E)], h.Applied());
        Assert.Equal(0, Volatile.Read(ref h.Rechecks)); // 挡掉的不是"没送进去"
    }

    [Fact]
    public void Queued_text_over_the_budget_is_dropped_and_the_text_being_typed_does_not_count()
    {
        using var h = new Harness();
        var overflowed = 0;
        h.Pump.Overflowed += () => Interlocked.Increment(ref overflowed);
        h.CanApply = item => item.Frame is not ControlFrame.Text { Value.Length: > 100 }; // 长的不真打（这里只看排队）
        var big = new ControlFrame.Text(new string('a', InputPump.TextBudget));
        lock (h.Gate)
        {
            h.BlockOn(big); // 正在打的这段不算
            Assert.True(h.Post(big)); // 排着的没有文字：最长的一段也收下
            Assert.False(h.Post(new ControlFrame.Text("b"))); // 再多就丢掉，告诉控制端没打完
            Assert.False(h.Post(new ControlFrame.Text("c")));
            Assert.Equal(1, overflowed);
            Assert.True(h.Post(Down(0x30))); // 别的照常收
            Assert.False(h.Post(new ControlFrame.Text("d")));
            Assert.Equal(2, overflowed); // 中间收下过别的：再丢掉时再说一次
            Assert.Equal(2, h.Pump.Pending);
        }
        // 排着的那段取走了：又能排文字了
        Assert.True(Eventually(() => h.Applied().Contains(Down(0x30))));
        Assert.True(h.Post(new ControlFrame.Text("e")));
        Assert.True(Eventually(() => h.Applied().Length == 2));
        Assert.Equal([Down(0x30), new ControlFrame.Text("e")], h.Applied());
    }

    /// <summary>假的 SendInput：输入桌面不是 Default 时什么都送不进去（像线程挂在 Default 上、输入桌面换成了 Winlogon）。</summary>
    private sealed class DesktopSink(Func<string> desktop) : IInputSink
    {
        public readonly List<string> Delivered = [];
        public int Failed;

        private bool Add(string e)
        {
            lock (Delivered)
            {
                if (desktop() != "Default")
                {
                    Failed++;
                    return false;
                }
                Delivered.Add(e);
                return true;
            }
        }

        public string[] Snapshot()
        {
            lock (Delivered) return [.. Delivered];
        }

        public bool MouseMove(int x, int y) => Add($"move {x},{y}");
        public bool MouseButton(RemoteMouseButton button, bool down) => Add($"{button} {(down ? "down" : "up")}");
        public bool Wheel(int dx, int dy) => Add($"wheel {dx},{dy}");
        public bool Key(ushort scanCode, bool down) => Add($"key {scanCode:x} {(down ? "down" : "up")}");
        public bool Text(string text) => Add($"text {text}");
    }

    private static bool ApplyTo(InputController input, ControlFrame frame) => frame switch
    {
        ControlFrame.ReleaseAll => input.TryReleaseAll(),
        ControlFrame.Key k => input.Key(k.ScanCode, k.Down),
        ControlFrame.MouseButton b => input.MouseButton(b.Button, b.Down),
        ControlFrame.MouseMove m => input.MouseMove(new Rectangle(0, 0, 1280, 720), m.X, m.Y),
        _ => true,
    };

    [Fact]
    public void A_failed_key_up_is_kept_and_sent_after_the_next_attach()
    {
        var desktop = "Default";
        var sink = new DesktopSink(() => Volatile.Read(ref desktop));
        var input = new InputController(sink, keepFailedUps: true);
        using var h = new Harness(apply: f => ApplyTo(input, f));
        h.Desktop = "Default";

        h.Post(Down(0x1D));
        h.Post(new ControlFrame.MouseButton(RemoteMouseButton.Left, true));
        Assert.True(Eventually(() => sink.Snapshot().Length == 2));

        // 输入桌面换成了 Winlogon（这一步还不跟过去）：松开送不进去，还记着
        Volatile.Write(ref desktop, "Winlogon");
        h.Desktop = "Winlogon";
        h.Post(Up(0x1D));
        h.Post(new ControlFrame.MouseButton(RemoteMouseButton.Left, false));
        Assert.True(Eventually(() => Volatile.Read(ref h.Rechecks) >= 2));
        // 不在允许的桌面上：全部松开先等着
        Thread.Sleep(3 * InputPump.RetryMs);
        Assert.Equal(["key 1d down", "Left down"], sink.Snapshot());

        // 回到 Default：下一次挂上时补发
        Volatile.Write(ref desktop, "Default");
        h.Desktop = "Default";
        Assert.True(Eventually(() => sink.Snapshot().Length == 4, 3000), string.Join(" | ", sink.Snapshot()));
        Assert.Equal(["key 1d down", "Left down", "key 1d up", "Left up"], sink.Snapshot());
        // 只补一次，也没切过桌面（这一步只认 Default）
        Thread.Sleep(3 * InputPump.RetryMs);
        Assert.Equal(4, sink.Snapshot().Length);
        Assert.Empty(h.Attacher!.Attached);
    }

    [Fact]
    public void A_release_requested_on_a_desktop_that_is_not_allowed_waits_until_the_input_desktop_is_back()
    {
        using var h = new Harness();
        h.Desktop = "Winlogon";
        h.Pump.RequestReleaseAll();
        Thread.Sleep(3 * InputPump.RetryMs);
        Assert.Empty(h.Applied());
        h.Desktop = "Default";
        Assert.True(Eventually(() => h.Applied().Length == 1, 3000));
        Assert.Equal([Release], h.Applied());
        Thread.Sleep(3 * InputPump.RetryMs);
        Assert.Single(h.Applied());
    }

    [Fact]
    public void Complete_releases_joins_and_drops_late_posts()
    {
        var h = new Harness();
        h.Post(Down(0x1E));
        Assert.True(Eventually(() => h.Applied().Length == 1));
        h.CanApply = _ => false; // 会话收尾：_cts 已经取消
        h.Pump.RequestReleaseAll();
        Assert.True(h.Pump.Complete(TimeSpan.FromSeconds(1)));
        Assert.False(h.Pump.Running);
        Assert.Equal([Down(0x1E), Release], h.Applied());

        h.CanApply = _ => true;
        Assert.False(h.Post(Down(0x30)));
        h.Pump.RequestReleaseAll(); // 线程退出了也不出错
        Thread.Sleep(100);
        Assert.Equal([Down(0x1E), Release], h.Applied());
        Assert.True(h.Pump.Complete(TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void An_exception_while_applying_skips_that_item_and_keeps_going()
    {
        using var h = new Harness();
        var errors = new List<Exception>();
        h.Pump.Error += e =>
        {
            lock (errors) errors.Add(e);
        };
        h.Result = f => f == Down(0x30) ? throw new InvalidOperationException("测试") : InputApplied.Sent;
        h.Post(Down(0x30));
        h.Post(Down(0x1E));
        Assert.True(Eventually(() => h.Applied().Length == 2));
        Assert.True(Eventually(() =>
        {
            lock (errors) return errors.Count == 1;
        }));
        Assert.True(h.Pump.Running);
    }

    [Fact]
    public void A_throwing_drop_listener_is_reported_once_and_the_next_input_runs()
    {
        using var h = new Harness();
        var drops = 0;
        var errors = 0;
        h.Pump.Dropped += () => { Interlocked.Increment(ref drops); throw new InvalidOperationException(); };
        h.Pump.Error += _ => Interlocked.Increment(ref errors);
        h.Result = f => f == Down(1) ? InputApplied.Blocked : InputApplied.Sent;
        h.Post(Down(1));
        h.Post(Down(2));
        Assert.True(Eventually(() => h.Applied().Length == 2));
        Assert.Equal(1, Volatile.Read(ref drops));
        Assert.Equal(1, Volatile.Read(ref errors));
        Assert.True(h.Pump.Running);
    }

    [Fact]
    public void Teardown_counts_queued_discards_and_late_posts()
    {
        using var h = new Harness();
        var dropped = 0;
        h.Pump.Dropped += () => Interlocked.Increment(ref dropped);
        lock (h.Gate)
        {
            h.BlockOn(Down(1)); // 已经出队，等 Gate 放开后处理。
            h.Post(Down(2));
            h.Post(new ControlFrame.Text("字"));
            Assert.False(h.Pump.Complete(TimeSpan.Zero));
            Assert.False(h.Post(Down(3)));
        }
        Assert.True(h.Pump.Complete(TimeSpan.FromSeconds(2)));
        Assert.Equal([Down(1)], h.Applied());
        Assert.Equal(0, h.Pump.Pending);
        Assert.Equal(3, Volatile.Read(ref dropped));
    }
}

/// <summary>InputController 在键鼠线程上用（keepFailedUps）：没送进去的松开还记着，TryReleaseAll 再发；普通模式和以前一样。</summary>
public class InputControllerReleaseTests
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
    public void Ups_that_failed_stay_recorded_until_try_release_all_gets_them_out()
    {
        var sink = new SwitchSink();
        var input = new InputController(sink, keepFailedUps: true);
        Assert.True(input.Key(0x1D, true));
        Assert.True(input.MouseButton(RemoteMouseButton.Right, true));
        sink.Works = false;
        Assert.False(input.Key(0x1D, false));
        Assert.False(input.MouseButton(RemoteMouseButton.Right, false));
        Assert.False(input.TryReleaseAll()); // 还是送不进去：还记着
        sink.Works = true;
        Assert.True(input.TryReleaseAll());
        Assert.Equal(["key 1d down", "Right down", "key 1d up", "Right up"], sink.Delivered);
        Assert.True(input.TryReleaseAll()); // 都松了，不再发
        Assert.Equal(4, sink.Delivered.Count);
    }

    [Fact]
    public void A_special_key_whose_up_failed_is_released_later()
    {
        var sink = new SwitchSink();
        var input = new InputController(sink, keepFailedUps: true);
        sink.Works = false;
        Assert.True(input.Special(RemoteSpecialKey.TaskManager, out var delivered)); // 做得到，只是没送进去
        Assert.False(delivered);
        Assert.False(input.Special(RemoteSpecialKey.CtrlAltDel, out delivered));
        Assert.True(delivered);
        sink.Works = true;
        Assert.True(input.TryReleaseAll());
        Assert.Equal(new[] { "key 1d up", "key 2a up", "key 1 up" }.Order(StringComparer.Ordinal), sink.Delivered.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Without_keep_failed_ups_a_failed_up_is_forgotten_as_before()
    {
        var sink = new SwitchSink();
        var input = new InputController(sink);
        input.Key(0x1D, true);
        sink.Works = false;
        input.Key(0x1D, false);
        sink.Works = true;
        input.ReleaseAll();
        Assert.Equal(["key 1d down"], sink.Delivered);
    }
}
