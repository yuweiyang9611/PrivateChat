using PrivateChat.Agent.Audio;
using PrivateChat.Agent.Platform;
using PrivateChat.Contracts.Remote;
using Line = PrivateChat.Agent.Session.SessionRealtimeCoordinator.Line;

namespace PrivateChat.Agent.Session;

internal sealed class SessionAudioPipeline(SessionMediaContext media, Func<IAudioSource> createSource,
    Func<IDesktopProbe?, (int Epoch, RemoteDesktopKind? Secure)> audioDesktop, Func<RemoteDesktopKind, bool>? confirm,
    SessionAudioPipeline.PublishPacket publish)
{
    internal delegate bool PublishPacket(Line? line, uint timestamp, ReadOnlySpan<byte> packet, int epoch);

    /// <summary>只有一个 TOC 字节的 Opus 包（CELT 全频带、20 ms、双声道、没有数据）：解出来是静音，用来保活声音轨道。</summary>
    private static readonly byte[] OpusSilence = [0xFC];
    private volatile bool _enabled;

    public void Reset() => _enabled = false;

    public void SetEnabled(bool enabled)
    {
        if (_enabled != enabled) AgentLog.Info(enabled ? "控制端要听这台电脑的声音，开始采集" : "控制端关了声音");
        _enabled = enabled;
    }

    public void Run()
    {
        long lastLineAudioAt = -10_000;
        // 快速线路上的声音轨道也要保活：没开声音、或者电脑上很久没声音时，隔一阵发一个静音包
        void KeepLineAudioAlive()
        {
            var now = media.Clock.ElapsedMilliseconds;
            if (media.Realtime.Current is not { } line || now - lastLineAudioAt < SessionRealtimeCoordinator.LineKeepAliveMs) return;
            lastLineAudioAt = now;
            line.Publisher.SendAudio((uint)now, OpusSilence);
        }

        IAudioSource? source = null;
        OpusPacketizer? opus = null;
        var leveler = new AudioLeveler();
        var pcm = new short[AudioFormat.SampleRate * AudioFormat.Channels]; // 最多攒 1 秒
        var packet = new byte[OpusPacketizer.MaxPacketBytes];
        const int frameValues = AudioFormat.FrameSamples * AudioFormat.Channels;
        var filled = 0;
        var silentPackets = 0;
        var audioEpoch = -1;
        var probe = media.CreateProbe();
        long timestamp = 0;
        long retryAudioAt = 0;
        var failures = 0;
        var complained = false;
        // 服务模式下声音和画面走同一道门（AudioDesktop：门里现在能看、还是同一段、同一种界面；别的账户登录还没答应时门是关着的），
        // 门一变就丢掉攒着的、重新开始
        try
        {
            while (!media.Stopped.IsCancellationRequested)
            {
                KeepLineAudioAlive();
                var listening = _enabled && media.Connected();
                var (epoch, secureSound) = listening ? audioDesktop(probe) : (-1, null);
                if (confirm is not null && epoch != audioEpoch)
                {
                    source?.Dispose();
                    source = null;
                    filled = 0;
                    opus = null;
                    leveler = new AudioLeveler();
                    audioEpoch = epoch;
                }
                if (epoch < 0)
                {
                    source?.Dispose();
                    source = null;
                    filled = 0;
                    Thread.Sleep(100);
                    continue;
                }
                if (source is null && media.Clock.ElapsedMilliseconds < retryAudioAt)
                {
                    Thread.Sleep(100);
                    continue;
                }
                try
                {
                    if (source is null)
                    {
                        source = createSource();
                        AgentLog.Info($"声音采集已打开{(source is WasapiLoopback w ? "：" + w.Description : "")}");
                        failures = 0;
                    }
                    filled += source.Read(pcm.AsSpan(filled * AudioFormat.Channels));
                }
                catch (Exception ex)
                {
                    // 没有播放设备、设备被拔掉、默认设备换了：过一会儿重新打开；一直不行就告诉控制端一次
                    // 不长睡，保证快速线路的 2 秒静音保活照常发出
                    source?.Dispose();
                    source = null;
                    filled = 0;
                    if (++failures == 1)
                    {
                        AgentLog.Warn($"声音采集出错，稍后重试：{ex.Message}");
                        media.Telemetry?.OnError($"声音采集出错：{ex.Message}");
                    }
                    if (failures == 3 && !complained)
                    {
                        complained = true;
                        media.Send(RemoteFrames.Status(RemoteStatusCode.Unsupported, "对方电脑上没有可用的播放设备，传不了声音"));
                    }
                    retryAudioAt = media.Clock.ElapsedMilliseconds + (failures < 3 ? 500 : 3000);
                    Thread.Sleep(100);
                    continue;
                }

                while (filled >= AudioFormat.FrameSamples)
                {
                    var frame = pcm.AsSpan(0, frameValues);
                    var peak = AudioLeveler.Peak(frame);
                    // 没有声音（或只有量化噪声）超过 200 ms 就不发了：安静的时候不占流量
                    silentPackets = peak <= 2 ? silentPackets + 1 : 0;
                    if (silentPackets <= 10 && (confirm is null || confirm(secureSound ?? RemoteDesktopKind.Normal)))
                    {
                        var now = media.Clock.ElapsedMilliseconds;
                        // 时间戳按包数往前走（每包 20 ms）；停过一阵之后从当前时间重新起算，控制端据此知道中间断过
                        timestamp = timestamp == 0 || now - timestamp > 500 ? now : timestamp + AudioFormat.FrameMs;
                        leveler.Process(frame, peak);
                        opus ??= new OpusPacketizer(64000);
                        // 控制端确认接上快速线路之后声音只走它；之前只走中继（两边同时放会听到两遍）
                        var line = media.Realtime.Current is { Confirmed: true } confirmed ? confirmed : null;
                        IRateController net = line is not null ? line.Rate : media.Relay;
                        // 网络慢的时候声音也省一点
                        opus.Bitrate = net.TargetKbps >= 800 ? 64000 : 32000;
                        var written = opus.Encode(frame, packet);
                        if ((confirm is null || audioDesktop(probe).Epoch == epoch) && publish(line, (uint)timestamp, packet.AsSpan(0, written), epoch))
                        {
                            if (line is not null) lastLineAudioAt = now;
                            var bytes = line is null ? written + 7 : written;
                            net.OnSentUntracked(bytes, now);
                            media.Counters.CountBytes(bytes);
                        }
                    }
                    filled -= AudioFormat.FrameSamples;
                    Array.Copy(pcm, frameValues, pcm, 0, filled * AudioFormat.Channels);
                }
                Thread.Sleep(10);
            }
        }
        catch (Exception ex)
        {
            // 声音出问题不影响画面和键鼠
            AgentLog.Error("声音线程出错", ex);
            media.Telemetry?.OnError($"声音线程出错：{ex.Message}");
        }
        finally
        {
            source?.Dispose();
        }
    }
}
