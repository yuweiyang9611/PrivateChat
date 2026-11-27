using PrivateChat.Agent.Video;

namespace PrivateChat.Api.Tests;

public class CaptureSubmissionsTests
{
    private sealed class BufferedEncoder(bool hardwareWithoutTime = false) : IVideoEncoder
    {
        private EncodedFrame? _pending;
        public EncodedFrame? Encode(ReadOnlySpan<byte> pixels, TimeSpan time)
        {
            var output = _pending;
            _pending = new(pixels.ToArray(), true, hardwareWithoutTime ? null : time.Ticks);
            return output;
        }
        public int Width => 2;
        public int Height => 2;
        public int Fps => 20;
        public string Name => "测试";
        public bool IsHardware => hardwareWithoutTime;
        public bool QualityMode => false;
        public void RequestKeyFrame() { }
        public void SetBitrate(int kbps) { }
        public void SetQuality(int quality) { }
        public void Dispose() { }
    }

    [Fact]
    public void Hardware_without_output_sample_times_requests_the_software_fallback()
    {
        using var encoder = new BufferedEncoder(true);
        var captures = new CaptureSubmissions();
        Assert.Null(captures.Encode(encoder, [0], 100, 1, false, out _, out _));
        Assert.Throws<EncoderFailedException>(() => captures.Encode(encoder, [1], 150, 1, true, out _, out _));
    }

    [Fact]
    public void Buffered_placeholder_never_announces_content_and_prior_epoch_is_discarded()
    {
        using var encoder = new BufferedEncoder();
        var captures = new CaptureSubmissions();
        Assert.Null(captures.Encode(encoder, [0], 100, 2, false, out _, out _));
        Assert.NotNull(captures.Encode(encoder, [1], 150, 2, true, out var ts, out var fresh));
        Assert.Equal(100u, ts);
        Assert.False(fresh);
        Assert.NotNull(captures.Encode(encoder, [2], 200, 2, true, out ts, out fresh));
        Assert.Equal(150u, ts);
        Assert.True(fresh);
        Assert.Null(captures.Encode(encoder, [3], 250, 3, true, out _, out _));
    }
}
