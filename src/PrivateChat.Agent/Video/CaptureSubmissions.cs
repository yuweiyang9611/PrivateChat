namespace PrivateChat.Agent.Video;

/// <summary>编码可能晚几帧。只认同一个编码器、当前桌面这一次提交的时间，缓存有界。</summary>
internal sealed class CaptureSubmissions
{
    private readonly (long? Time, int Epoch, bool Content)[] _recent = new (long?, int, bool)[16];
    private int _next;
    private IVideoEncoder? _encoder;

    public EncodedFrame? Encode(IVideoEncoder encoder, ReadOnlySpan<byte> pixels, uint timestamp, int epoch,
        bool content, out uint outputTimestamp, out bool outputContent)
    {
        if (_encoder != encoder)
        {
            Array.Clear(_recent);
            _encoder = encoder;
        }
        var time = TimeSpan.FromMilliseconds(timestamp);
        _recent[_next] = (time.Ticks, epoch, content);
        _next = (_next + 1) % _recent.Length;
        var output = encoder.Encode(pixels, time);
        outputTimestamp = 0;
        outputContent = false;
        if (output is null) return null;
        if (output.Value.CaptureTicks is not { } ticks)
        {
            if (encoder.IsHardware) throw new EncoderFailedException("输出没有可以核对的采集时间");
            return null;
        }
        for (var i = 0; i < _recent.Length; i++)
        {
            if (_recent[i].Time != ticks || _recent[i].Epoch != epoch) continue;
            outputTimestamp = (uint)(ticks / TimeSpan.TicksPerMillisecond);
            outputContent = _recent[i].Content;
            _recent[i] = default;
            return output;
        }
        return null;
    }
}
