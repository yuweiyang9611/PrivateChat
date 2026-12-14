using PrivateChat.Agent.Audio;
using PrivateChat.Agent.Session;

namespace PrivateChat.Api.Tests;

/// <summary>
/// 被控端的码率控制（NetworkEstimator）、画质规划（QualityPlanner）、响度拉平（AudioLeveler）：Agent.Core 中的纯计算。
/// 线路用一个最简单的模型：固定带宽、固定单程延迟，数据先进先出；确认在画面到达后原路返回。
/// </summary>
public class RemoteRateControlTests
{
    private sealed class Link(int kbps, int oneWayMs, int decodeMs = 0, Func<int>? decodeJitter = null, Func<int>? ackDelay = null)
    {
        private double _free;
        private double _decoded;
        private long _nextAck;
        private readonly Queue<(uint Ts, long At)> _acks = new();
        private readonly Queue<(long PongAt, long SentAt)> _pongs = new();
        public int Kbps { get; set; } = kbps;
        public List<int> Delays { get; } = [];

        public void Send(uint ts, int bytes, long now)
        {
            _free = Math.Max(_free, now) + bytes * 8.0 / Kbps;
            var arrive = (long)_free + oneWayMs;
            Delays.Add((int)(arrive - now));
            // 控制端解码要一会儿，一帧一帧排着解；解出来才确认
            _decoded = Math.Max(_decoded, arrive) + decodeMs + (decodeJitter?.Invoke() ?? 0);
            // 回程单独抖动。WebSocket 保序，后面的确认最多和前面的同时到。
            _nextAck = Math.Max(_nextAck, (long)_decoded + oneWayMs + (ackDelay?.Invoke() ?? 0));
            _acks.Enqueue((ts, _nextAck));
        }

        public void Ping(long now) => _pongs.Enqueue(((long)Math.Max(_free, now) + 2 * oneWayMs, now));

        public void Deliver(NetworkEstimator net, long now)
        {
            while (_acks.TryPeek(out var ack) && ack.At <= now)
            {
                _acks.Dequeue();
                net.OnAck(ack.Ts, ack.At);
            }
            while (_pongs.TryPeek(out var pong) && pong.PongAt <= now)
            {
                _pongs.Dequeue();
                net.OnProbe((int)(pong.PongAt - pong.SentAt), pong.PongAt);
            }
        }
    }

    /// <summary>
    /// 画面一直在变（默认每 50 ms 一帧，frameMs 可改）：帧的大小跟着预算走，但不小于 floorBytes（编码器把质量压到最低也有这么大）。
    /// 返回发出去的帧数。
    /// 和被控端的采集循环一样：按帧间隔排时间，每个时间点问一次"能不能发"，不能发就等下一个时间点（不是过几毫秒再问）。
    /// 确认按到达的那一毫秒处理，所以按 1 ms 走。
    /// </summary>
    private static int Run(NetworkEstimator net, Link link, int fromMs, int toMs, int floorBytes, int? fixedBytes = null, int frameMs = 50)
    {
        var sent = 0;
        double nextDue = fromMs;
        for (long now = fromMs; now < toMs; now++)
        {
            link.Deliver(net, now);
            if (now % 500 == 0) link.Ping(now);
            if (now < nextDue) continue;
            nextDue = Math.Max(nextDue + frameMs, now);
            net.Tick(now);
            if (!net.CanSend(now, frameMs)) continue;
            var bytes = fixedBytes ?? Math.Max(floorBytes, net.ChangeBudget(now, sustained: true, frameMs: frameMs));
            net.OnSent((uint)now + 1, bytes, now);
            link.Send((uint)now + 1, bytes, now);
            sent++;
        }
        return sent;
    }

    [Fact]
    public void Slow_link_brings_the_bitrate_down_and_delay_stays_bounded()
    {
        var net = new NetworkEstimator(100, 2500, 600);
        var link = new Link(300, 100);
        Run(net, link, 0, 5000, floorBytes: 3000);
        link.Delays.Clear();
        Run(net, link, 5000, 30_000, floorBytes: 3000);
        Assert.InRange(net.TargetKbps, 100, 450);
        // 稳定下来之后，一帧从发出到送达不超过一秒左右（旧逻辑在这种线路上会涨到十几秒）
        Assert.True(link.Delays.Max() < 1200, $"最大延迟 {link.Delays.Max()} ms");
        link.Delays.Sort();
        Assert.True(link.Delays[link.Delays.Count / 2] < 600, $"中位延迟 {link.Delays[link.Delays.Count / 2]} ms");
    }

    [Fact]
    public void High_latency_link_with_enough_bandwidth_keeps_full_frame_rate()
    {
        // 单程 300 ms（确认一来一回 600 ms）、带宽 4 Mbps；每帧 5 KB、每秒 20 帧 = 800 kbps。
        // 旧的"最多 4 帧没确认"在这里只有每秒 6 帧多
        var net = new NetworkEstimator(100, 2500, 1200);
        var link = new Link(4000, 300);
        Run(net, link, 0, 3000, 0, fixedBytes: 5000);
        var sent = Run(net, link, 3000, 13_000, 0, fixedBytes: 5000);
        Assert.True(sent >= 190, $"10 秒只发了 {sent} 帧");
        Assert.True(net.TargetKbps >= 1200, $"码率被错误地降到了 {net.TargetKbps}");
        Assert.InRange(net.MinRttMs, 600, 620);
    }

    [Fact]
    public void A_slow_decoder_is_not_mistaken_for_a_slow_network()
    {
        // 线路很快（单程 20 ms、5 Mbps），但控制端（比如旧手机）每帧要解 40 ms：每一帧的确认都晚 40 ms，这不是拥塞
        var net = new NetworkEstimator(100, 2500, 1200);
        var link = new Link(5000, 20, decodeMs: 40);
        Run(net, link, 0, 3000, 0, fixedBytes: 6000);
        var sent = Run(net, link, 3000, 13_000, 0, fixedBytes: 6000);
        Assert.True(net.TargetKbps >= 1200, $"码率被压到了 {net.TargetKbps}");
        Assert.True(sent >= 190, $"10 秒只发了 {sent} 帧");

        // 解码慢到跟不上帧率（每帧 80 ms，最多每秒 12 帧）：靠"没确认的帧数有上限"少发，而不是越堆越多
        net = new NetworkEstimator(100, 2500, 1200);
        link = new Link(5000, 20, decodeMs: 80);
        Run(net, link, 0, 3000, 0, fixedBytes: 6000);
        link.Delays.Clear();
        sent = Run(net, link, 3000, 13_000, 0, fixedBytes: 6000);
        Assert.InRange(sent, 100, 130);
        Assert.True(net.InFlight <= 8, $"还有 {net.InFlight} 帧没确认");
    }

    [Theory]
    // 每秒 30 帧（33 ms 一帧）。控制端每帧要解 25 ms：跟得上
    [InlineData(25)]
    // 每帧要解 40 ms：最多每秒 25 帧，跟不上 30 帧（在每秒 20 帧的时候这样的设备是跟得上的）
    [InlineData(40)]
    // 每帧要解 80 ms：最多每秒 12 帧
    [InlineData(80)]
    public void At_30_fps_a_slow_decoder_gets_fewer_frames_not_a_blurry_picture(int decodeMs)
    {
        foreach (var fixedBytes in new int?[] { 6000, null })
        {
            // 两种帧：固定大小；跟着预算走（画面一直在变时编码器就是这样出帧的。这种情况下码率一降、帧就变小、
            // "送达速率"跟着变小、码率再降，一路滑到底——固定大小的帧看不出这个）
            var what = fixedBytes is null ? "帧大小跟着预算走" : "固定大小的帧";
            var net = new NetworkEstimator(100, 2500, 1200);
            var link = new Link(5000, 20, decodeMs: decodeMs);
            // 头三秒按 30 帧发。控制端跟不上的话确认会越来越晚，这时被控端只看到"晚"，以为网络堵了，码率会降几次
            Run(net, link, 0, 3000, 0, fixedBytes: fixedBytes, frameMs: 33);
            var fps = 30;
            if (decodeMs > 33)
            {
                // 网页一两秒内看出自己跟不上，请这边每秒最多发它解得过来的八五成（MaxFps，见网页的 FrameRateGovernor）
                fps = (int)(1000.0 / decodeMs * 0.85);
                net.ReceiverWasBehind(3000);
            }
            var frameMs = (int)Math.Round(1000.0 / fps);
            Run(net, link, 3000, 20_000, 0, fixedBytes: fixedBytes, frameMs: frameMs);
            var sent = Run(net, link, 20_000, 30_000, 0, fixedBytes: fixedBytes, frameMs: frameMs);
            // 线路本身很快：码率不该因为控制端解码慢被压下去（头几秒冤枉降的也补回来了）
            Assert.True(net.TargetKbps >= 1000, $"{what}，解码 {decodeMs} ms/帧：码率被压到了 {net.TargetKbps}");
            // 控制端要多少帧就发多少帧（这里的循环按整毫秒排，33 ms 一帧是 30.3 帧/秒）
            Assert.InRange(sent, fps * 10 * 85 / 100, 10_000 / frameMs + 2);
            // 也不在控制端那里堆着：一帧从发出到确认，就是线路往返 + 解一帧，再多一点
            Assert.True(net.LastRttMs <= 40 + decodeMs + 60, $"{what}，解码 {decodeMs} ms/帧：一帧要 {net.LastRttMs} ms 才确认");
        }
    }

    [Theory]
    [InlineData(50)]
    [InlineData(33)]
    public void A_controller_that_is_sometimes_slow_does_not_drag_the_bitrate_down(int frameMs)
    {
        // 线路很快；控制端大多数帧 5–25 ms 就解完，但每十几帧会有一帧卡上 100 ms（旧手机、页面偶尔忙一下）。
        // 平均一帧 20 ms 出头，它跟得上，只是确认偶尔晚一阵（实测把控制端 CPU 降速 3 倍时，延迟的九成分位就是一百多毫秒）。
        // 以前按"连着两次确认晚"判断拥塞：30 帧时两次确认只隔 33 ms，卡一下就连成两次，码率被一次次压下去。
        // 哪几帧卡是随机的：十个种子各跑一遍，看码率最低点的中位数，不靠某一个种子碰巧好。
        // 以前的规则：20 帧时 272、30 帧时 140（都过不了这里的 300）；现在要晚上 100 ms 才算：340、618
        var lowests = Enumerable.Range(1, 10).Select(seed => LowestWithOccasionalHiccups(seed, frameMs)).Order().ToArray();
        var median = lowests[lowests.Length / 2];
        Assert.True(median >= 300, $"每 {frameMs} ms 一帧：码率最低点十次的中位数 {median}（{string.Join(", ", lowests)}）");
    }

    /// <summary>控制端偶尔卡一下（见上）时，27 秒里目标码率最低到多少</summary>
    private static int LowestWithOccasionalHiccups(int seed, int frameMs)
    {
        var random = new Random(seed);
        var net = new NetworkEstimator(100, 2500, 1200);
        var link = new Link(5000, 20, decodeMs: 5, decodeJitter: () => random.Next(100) < 7 ? 100 : random.Next(0, 21));
        Run(net, link, 0, 3000, 0, frameMs: frameMs);
        var lowest = int.MaxValue;
        for (var t = 3000; t < 30_000; t += 1000)
        {
            Run(net, link, t, t + 1000, 0, frameMs: frameMs);
            lowest = Math.Min(lowest, net.TargetKbps);
        }
        return lowest;
    }

    [Fact]
    public void Being_told_the_controller_was_behind_does_not_hide_a_real_slow_link()
    {
        // 网络真的慢（300 kbps）：控制端那边说了一次"跟不上"，码率补回去以后，过一会儿照样要降下来
        var net = new NetworkEstimator(100, 2500, 600);
        var link = new Link(300, 100);
        Run(net, link, 0, 5000, floorBytes: 3000, frameMs: 33);
        net.ReceiverWasBehind(5000);
        link.Delays.Clear();
        Run(net, link, 5000, 30_000, floorBytes: 3000, frameMs: 33);
        Assert.InRange(net.TargetKbps, 100, 450);
        // 补回去的那一阵延迟会冲高，但不能冲到几秒
        Assert.True(link.Delays.Max() < 1500, $"最大延迟 {link.Delays.Max()} ms");
        link.Delays.Sort();
        Assert.True(link.Delays[link.Delays.Count / 2] < 600, $"中位延迟 {link.Delays[link.Delays.Count / 2]} ms");
    }

    [Fact]
    public void At_30_fps_a_slow_link_still_brings_the_bitrate_down()
    {
        var net = new NetworkEstimator(100, 2500, 600);
        var link = new Link(300, 100);
        Run(net, link, 0, 5000, floorBytes: 3000, frameMs: 33);
        link.Delays.Clear();
        Run(net, link, 5000, 30_000, floorBytes: 3000, frameMs: 33);
        Assert.InRange(net.TargetKbps, 100, 450);
        Assert.True(link.Delays.Max() < 1200, $"最大延迟 {link.Delays.Max()} ms");
        link.Delays.Sort();
        Assert.True(link.Delays[link.Delays.Count / 2] < 600, $"中位延迟 {link.Delays[link.Delays.Count / 2]} ms");
    }

    [Fact]
    public void At_30_fps_a_high_latency_link_with_enough_bandwidth_keeps_full_frame_rate()
    {
        var net = new NetworkEstimator(100, 2500, 1200);
        var link = new Link(4000, 300);
        Run(net, link, 0, 3000, 0, fixedBytes: 4000, frameMs: 33);
        var sent = Run(net, link, 3000, 13_000, 0, fixedBytes: 4000, frameMs: 33);
        Assert.True(sent >= 285, $"10 秒只发了 {sent} 帧");
        Assert.True(net.TargetKbps >= 1200, $"码率被错误地降到了 {net.TargetKbps}");
    }

    [Fact]
    public void Bitrate_climbs_back_when_the_link_gets_faster()
    {
        var net = new NetworkEstimator(100, 2500, 600);
        var link = new Link(300, 50);
        Run(net, link, 0, 10_000, floorBytes: 3000);
        var slow = net.TargetKbps;
        link.Kbps = 5000;
        Run(net, link, 10_000, 40_000, floorBytes: 3000);
        Assert.InRange(slow, 100, 450);
        Assert.True(net.TargetKbps > 1200, $"线路变快后 30 秒，码率才 {net.TargetKbps}");
    }

    [Fact]
    public void Delay_spikes_on_an_almost_idle_link_do_not_bring_the_bitrate_down()
    {
        // 跨境线路：单程 240 ms，时不时卡几百毫秒；画面基本不动（每帧 300 字节、每秒 20 帧 ≈ 50 kbps，不到目标的四十分之一）。
        // 晚是线路自己的起伏，不是发多了：以前这里会一路降到最低档，画面动起来时又糊又小
        var random = new Random(7);
        var net = new NetworkEstimator(100, 2500, 2000);
        var link = new Link(4000, 240, decodeJitter: () => random.Next(100) < 8 ? random.Next(300, 900) : 0);
        Run(net, link, 0, 60_000, 0, fixedBytes: 300);
        Assert.Equal(2000, net.TargetKbps);
        Assert.Equal(0, net.Decreases);
        Assert.True(net.IdleHolds > 0, "应该有几次该降、但线路空着所以没降");

        // 同一条线路上画面一直在动、发得满：照样会降（这时晚可能真是发多了）
        random = new Random(7);
        net = new NetworkEstimator(100, 2500, 2000);
        link = new Link(1000, 240, decodeJitter: () => random.Next(100) < 8 ? random.Next(300, 900) : 0);
        Run(net, link, 0, 30_000, floorBytes: 3000);
        Assert.True(net.Decreases > 0, "画面在动、线路只有 1 Mbps：应该降过");
        Assert.True(net.TargetKbps < 2000, $"码率还在 {net.TargetKbps}");
    }

    [Fact]
    public void Idle_ack_jitter_does_not_block_the_next_successful_probe()
    {
        var net = new NetworkEstimator(100, 2500, 600);
        net.OnSent(1, 200, 0);
        net.OnAck(1, 500);
        net.OnSent(2, 200, 600);
        net.OnSent(3, 200, 700);
        net.OnAck(2, 1500);
        net.OnAck(3, 1600);
        Assert.Equal(1, net.IdleHolds);
        // 画面刚开始动，8 KB 的这一帧只比 500 ms 的线路基准多花了 20 ms。
        net.OnSent(4, 8000, 1650);
        net.OnAck(4, 2170);
        net.Tick(2200);
        Assert.Equal(780, net.TargetKbps);
    }

    [Theory]
    [InlineData(200, 480)] // 只确认了 400 字节，不足以据此估计带宽，保守地降两成
    [InlineData(4000, 300)] // 确认了 8 KB，测到 160 kbps，第一次也最多降一半
    public void Slow_start_limits_the_drop_when_a_burst_follows_delayed_acks(int frameBytes, int expected)
    {
        var net = new NetworkEstimator(100, 2500, 600);
        net.OnSent(1, 200, 0);
        net.OnAck(1, 500);
        net.OnSent(2, frameBytes, 600);
        net.OnSent(3, frameBytes, 700);
        net.OnSent(4, 24_000, 800); // 让发送窗口忙起来，但这帧尚未确认
        net.OnAck(2, 1500);
        net.OnAck(3, 1600);
        Assert.Equal(1, net.Decreases);
        Assert.Equal(expected, net.TargetKbps);
    }

    [Fact]
    public void Reconnecting_forgets_the_old_path_but_keeps_session_counters_and_video_limit()
    {
        var net = new NetworkEstimator(100, 2500, 600);
        net.OnSent(1, 200, 0);
        net.OnAck(1, 500);
        net.OnSent(2, 4000, 600);
        net.OnSent(3, 4000, 700);
        net.OnSent(4, 24_000, 1000);
        net.OnAck(2, 1500);
        net.OnAck(3, 1600);
        net.SetMax(500);
        net.ResetPath();
        Assert.Equal((500, 500, 0, 0, 0), (net.TargetKbps, net.MaxKbps, net.InFlight, net.LastRttMs, net.MinRttMs));
        Assert.Equal(1, net.Decreases);

        // 不到一秒前旧线路发过的大帧不能让这次空闲抖动算成拥塞。
        net.OnSent(5, 100, 1600);
        net.OnAck(5, 1610);
        net.OnSent(6, 100, 1620);
        net.OnSent(7, 100, 1640);
        net.OnAck(6, 1710);
        net.OnAck(7, 1810);
        Assert.Equal((1, 1), (net.IdleHolds, net.Decreases));
        net.SetMax(2500);
        net.OnSent(8, 5000, 1850);
        net.OnAck(8, 1870);
        net.Tick(2900);
        Assert.Equal(650, net.TargetKbps);
    }

    [Theory]
    [InlineData(33)]
    [InlineData(50)]
    public void High_rtt_with_delayed_acks_still_responds_to_real_congestion_and_recovers(int frameMs)
    {
        var net = new NetworkEstimator(100, 2500, 600);
        var random = new Random(14);
        var link = new Link(300, 250, ackDelay: () => random.Next(100) < 8 ? random.Next(300, 600) : 0);
        Run(net, link, 0, 10_000, floorBytes: 3000, frameMs: frameMs);
        link.Delays.Clear();
        Run(net, link, 10_000, 30_000, floorBytes: 3000, frameMs: frameMs);
        Assert.InRange(net.TargetKbps, 100, 450);
        Assert.True(link.Delays.Max() < 1500, $"排队加上单程延迟达到 {link.Delays.Max()} ms");
        link.Kbps = 5000;
        Run(net, link, 30_000, 65_000, floorBytes: 3000, frameMs: frameMs);
        Assert.True(net.TargetKbps > 900, $"带宽恢复后只有 {net.TargetKbps} kbps");
    }

    [Fact]
    public void Sustained_small_frames_let_auto_resolution_recover_after_a_slow_link()
    {
        var net = new NetworkEstimator(100, 2500, 600);
        var link = new Link(300, 250);
        var auto = new AutoResolution();
        auto.Reset(1920, 1080, VideoSettings.Auto);
        // 画面一直在动，编码器严格按 50 ms 的每帧预算出帧，没有任何一帧能单独触发 60 ms 探测。
        for (var t = 0; t < 80_000; t += 1000)
        {
            if (t == 30_000)
            {
                Assert.Equal((960, 540), auto.Size);
                link.Kbps = 5000;
            }
            Run(net, link, t, t + 1000, floorBytes: 0);
            auto.OnNetwork(net.TargetKbps, moving: true, frameIntervalMs: 50, nowMs: t + 1000);
        }
        Assert.Equal((1920, 1080), auto.Size);
    }

    [Fact]
    public void A_still_screen_does_not_raise_the_bitrate()
    {
        // 只有鼠标在动（每帧几百字节）：没有证据说明线路能传更多，不往上试
        var net = new NetworkEstimator(100, 2500, 600);
        var link = new Link(5000, 20);
        Run(net, link, 0, 20_000, 0, fixedBytes: 300);
        Assert.Equal(600, net.TargetKbps);
    }

    [Fact]
    public void Budget_is_charged_at_the_target_rate_and_cleared_when_everything_is_acknowledged()
    {
        var net = new NetworkEstimator(100, 2500, 800);
        Assert.True(net.CanSend(0, 50));
        // 800 kbps 下 350 ms 的突发额度 = 35 KB；100 ms 的补清晰额度里欠着账就没有了
        Assert.Equal(35_000, net.ChangeBudget(0, sustained: false, frameMs: 50));
        Assert.Equal(5_000, net.ChangeBudget(0, sustained: true, frameMs: 50));
        Assert.Equal(20_000, net.Credit(0));
        net.OnSent(1, 30_000, 0); // 按 800 kbps 要 300 ms 才"发完"
        Assert.False(net.CanSend(50, 50));
        Assert.Equal(0, net.Credit(50));
        Assert.True(net.CanSend(210, 50)); // 只欠 90 ms 了
        Assert.False(net.Idle(210));
        // 线路其实很快，30 ms 就确认了：路上是空的，不用再等
        net.OnAck(1, 30);
        Assert.True(net.CanSend(31, 50));
        Assert.True(net.Idle(31));
        Assert.Equal(0, net.InFlight);
    }

    [Fact]
    public void Frames_nobody_acknowledges_stop_the_sender_and_then_trigger_a_restart()
    {
        var net = new NetworkEstimator(100, 2500, 2500);
        net.OnProbe(40, 0);
        net.OnSent(1, 1000, 0);
        Assert.True(net.CanSend(300, 50));
        Assert.False(net.CanSend(1000, 50)); // 线路往返才 40 ms，这一帧一秒都没确认：先不发了
        Assert.False(net.Stalled(9000));
        Assert.True(net.Stalled(10_100)); // 十秒：当它丢了，调用方清空后从关键帧重新开始
        net.ForgetInFlight();
        Assert.True(net.CanSend(10_100, 50));
        // 换了画质档位：上限变了，目标跟着收进去
        net.SetMax(600);
        Assert.Equal(600, net.TargetKbps);
    }

    [Fact]
    public void Tiles_report_which_parts_of_the_frame_changed()
    {
        const int width = 200, height = 130; // 4 × 3 块，右边和下边的块不满 64
        Assert.Equal(12, FrameTiles.Count(width, height));
        var a = new byte[width * height * 4];
        var b = (byte[])a.Clone();
        var changed = new bool[12];
        Assert.Equal(12, FrameTiles.Diff(default, a, width, height, width * 4, changed)); // 没有上一帧：全变
        Assert.Equal(0, FrameTiles.Diff(a, b, width, height, width * 4, changed));
        b[(129 * width + 199) * 4 + 2] = 1; // 右下角最后一个像素
        b[(10 * width + 70) * 4] = 1;       // 第一行第二块
        Assert.Equal(2, FrameTiles.Diff(a, b, width, height, width * 4, changed));
        Assert.Equal([1, 11], Enumerable.Range(0, 12).Where(i => changed[i]));
    }

    private static (bool[] Mask, int Count) Area(QualityPlanner _, int tiles, int changed)
    {
        var mask = new bool[tiles];
        for (var i = 0; i < changed; i++) mask[i] = true;
        return (mask, changed);
    }

    [Fact]
    public void Big_changes_are_sent_blurry_and_small_ones_keep_the_picture_quality()
    {
        var planner = new QualityPlanner(1280, 800, ceiling: 70);
        var tiles = FrameTiles.Count(1280, 800);
        var (all, allCount) = Area(planner, tiles, tiles);
        var (few, fewCount) = Area(planner, tiles, 3);
        // 关键帧：预算小就糊，预算大就清楚，但不超过上限
        var tight = planner.Plan(all, allCount, key: true, sustained: false, changeBudget: 15_000, credit: 0);
        var roomy = planner.Plan(all, allCount, key: true, sustained: false, changeBudget: 500_000, credit: 0);
        Assert.InRange(tight, 0, 10);
        Assert.Equal(70, roomy);

        planner.Learn(tight, all, allCount, key: true, sustained: false, bytes: 30_000);
        Assert.Equal(tight, planner.Picture);
        Assert.False(planner.Sharp);
        // 画面还糊着的时候来了个小改动（打字）：不能因为"这点改动很便宜"就把质量拉到上限——
        // 质量是对整幅画面生效的，那样会把整屏重编一遍（实测一帧几十 KB），这一下操作的结果反而要等很久才看到
        Assert.Equal(tight, planner.Plan(few, fewCount, key: false, sustained: false, changeBudget: 60_000, credit: 400_000));
        // 画面一直在变（转圈的动画）等不到停下来：在补清晰的额度之内顺带补，额度不够就不补
        Assert.Equal(tight, planner.Plan(few, fewCount, key: false, sustained: true, changeBudget: 6_000, credit: 3_000));
        Assert.True(planner.Plan(few, fewCount, key: false, sustained: true, changeBudget: 6_000, credit: 400_000) > tight + 20);
    }

    [Fact]
    public void A_still_picture_is_refined_step_by_step_up_to_the_ceiling()
    {
        var planner = new QualityPlanner(1280, 800, ceiling: 70);
        var tiles = FrameTiles.Count(1280, 800);
        var (all, allCount) = Area(planner, tiles, tiles);
        planner.Learn(5, all, allCount, key: true, sustained: false, bytes: 32_000);

        // 额度太小迈不出一步：等着；线路空了很久就硬迈一小步（不然很慢的网永远补不清）
        Assert.Null(planner.Refine(credit: 500, force: false));
        Assert.Equal(11, planner.Refine(credit: 500, force: true));

        // 假装编码器：补清晰一步的大小 ≈ 整屏新内容（质量 50 时 86 KB）× 3.5% × 步长（封顶 55%），质量每高 1 乘 1.02
        static int Cost(int from, int to) => (int)(Math.Min(0.55, 0.035 * (to - from)) * 86_000 * Math.Pow(1.02, to - 50));
        var steps = new List<(int To, bool Forced)>();
        while (!planner.Sharp)
        {
            var before = planner.Picture;
            var to = planner.Refine(credit: 12_000, force: false);
            var forced = to is null;
            to ??= planner.Refine(credit: 12_000, force: true);
            Assert.True(to > before);
            var bytes = Cost(before, to!.Value);
            // 没被强迫的那些步，大小在额度附近
            if (!forced) Assert.True(bytes <= 12_000 * 1.3, $"{before} → {to} 用了 {bytes} 字节");
            planner.LearnRefine(to.Value, bytes);
            steps.Add((to.Value, forced));
            Assert.True(steps.Count < 40, "补不到头");
        }
        Assert.True(steps.Count >= 4, $"12 KB 的额度不该 {steps.Count} 步就补完");
        Assert.Contains(steps, s => !s.Forced);
        Assert.Equal(70, planner.Picture);
        Assert.True(planner.Sharp);
        Assert.Null(planner.Refine(credit: 1_000_000, force: true));

        // 补清晰之后只有一小块又变糊了：再补只算那一小块的开销，一步到位
        var (few, fewCount) = Area(planner, tiles, 4);
        planner.Learn(10, few, fewCount, key: false, sustained: false, bytes: 2_000);
        Assert.Equal(10, planner.Picture);
        Assert.Equal(70, planner.Refine(credit: 12_000, force: false));
    }

    [Fact]
    public void Sustained_motion_follows_what_the_last_frames_actually_cost()
    {
        var planner = new QualityPlanner(1280, 800, ceiling: 70);
        var tiles = FrameTiles.Count(1280, 800);
        var (all, allCount) = Area(planner, tiles, tiles);
        planner.Learn(70, all, allCount, key: true, sustained: false, bytes: 120_000);
        // 滚动：第一帧按"整屏新内容"估（很糊），之后几帧实际很便宜，质量跟着往上走
        var first = planner.Plan(all, allCount, key: false, sustained: false, changeBudget: 40_000, credit: 0);
        planner.Learn(first, all, allCount, key: false, sustained: false, bytes: 30_000);
        var q = first;
        for (var i = 0; i < 12; i++)
        {
            q = planner.Plan(all, allCount, key: false, sustained: true, changeBudget: 15_000, credit: 0);
            planner.Learn(q, all, allCount, key: false, sustained: true, bytes: 4_000);
        }
        Assert.True(first < 40, $"第一帧质量 {first}");
        Assert.True(q > first + 15, $"便宜的滚动帧没有把质量带上来：{first} → {q}");
    }

    [Fact]
    public void Quiet_audio_is_brought_up_to_a_normal_level_without_clipping()
    {
        const int frame = 960; // 20 ms @ 48 kHz
        var leveler = new AudioLeveler();
        short[] Tone(int amplitude, int offset)
        {
            var pcm = new short[frame * 2];
            for (var i = 0; i < frame; i++)
                pcm[i * 2] = pcm[i * 2 + 1] = (short)(Math.Sin((offset + i) * 2 * Math.PI * 440 / 48000) * amplitude);
            return pcm;
        }

        // 对方电脑音量开得很低：峰值只有 300（约 -40 dB）。两秒之后应该被拉到接近正常响度（最多放大 30 dB）
        var peak = 0;
        for (var n = 0; n < 100; n++)
        {
            var pcm = Tone(300, n * frame);
            leveler.Process(pcm, AudioLeveler.Peak(pcm));
            peak = AudioLeveler.Peak(pcm);
        }
        Assert.InRange(peak, 8000, 9600); // 300 × 31.6 ≈ 9480

        // 突然变响：这一包就得把增益降下来，不能削波
        var loud = Tone(20_000, 0);
        leveler.Process(loud, AudioLeveler.Peak(loud));
        Assert.InRange(AudioLeveler.Peak(loud), 15_000, 20_000);

        // 本来就够响的：原样通过（只放大不缩小）
        var normal = new AudioLeveler();
        var untouched = Tone(20_000, 0);
        var copy = (short[])untouched.Clone();
        normal.Process(untouched, AudioLeveler.Peak(untouched));
        Assert.Equal(copy, untouched);
    }
}
