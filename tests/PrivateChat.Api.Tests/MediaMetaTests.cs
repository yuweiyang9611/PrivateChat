using System.Text.Json;
using ImageMagick;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PrivateChat.Api.Features.Blobs;
using PrivateChat.Api.Infrastructure;
using PrivateChat.Api.Infrastructure.Media;

namespace PrivateChat.Api.Tests;

public class MediaMetaTests
{
    [Fact]
    public void Success_meta_keeps_existing_fields_and_adds_timings()
    {
        var json = MediaMeta.Ready(new { mime = "audio/mp4", duration = (double?)null }, ms: 1234, waitMs: 56);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal("audio/mp4", root.GetProperty("mime").GetString()); // BlobServing 只靠 mime
        Assert.Equal(JsonValueKind.Null, root.GetProperty("duration").ValueKind);
        Assert.Equal(1234, root.GetProperty("ms").GetInt64());
        Assert.Equal(56, root.GetProperty("waitMs").GetInt64());
    }

    [Fact]
    public void Failure_meta_has_stage_kind_exit_code_and_no_free_text()
    {
        var json = MediaMeta.Failure("FfmpegException", MediaMeta.StageTranscode, MediaMeta.KindExit, 69, ms: 900, waitMs: -5);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal("FfmpegException", root.GetProperty("error").GetString());
        Assert.Equal("transcode", root.GetProperty("stage").GetString());
        Assert.Equal("exit", root.GetProperty("kind").GetString());
        Assert.Equal(69, root.GetProperty("exitCode").GetInt32());
        Assert.Equal(900, root.GetProperty("ms").GetInt64());
        Assert.Equal(0, root.GetProperty("waitMs").GetInt64()); // 钟差造成的负数不记
        Assert.Equal(6, root.EnumerateObject().Count());

        using var noCode = JsonDocument.Parse(MediaMeta.Failure("probe failed", MediaMeta.StageProbe, MediaMeta.KindDecode, null, 1, 2));
        Assert.False(noCode.RootElement.TryGetProperty("exitCode", out _));
    }

    [Fact]
    public void Kinds_are_classified_from_the_exception()
    {
        Assert.Equal("timeout", MediaMeta.KindOf(new FfmpegException("x", timedOut: true)));
        Assert.Equal("missing", MediaMeta.KindOf(new FfmpegException("x", missing: true)));
        Assert.Equal("exit", MediaMeta.KindOf(new FfmpegException("x", exitCode: 1)));
        Assert.Equal("decode", MediaMeta.KindOf(new MagickCorruptImageErrorException("x")));
        Assert.Equal("io", MediaMeta.KindOf(new IOException("x")));
        Assert.Equal("other", MediaMeta.KindOf(new InvalidOperationException("x")));
    }

    [Fact]
    public async Task Missing_executable_becomes_a_missing_ffmpeg_exception()
    {
        var ffmpeg = new Ffmpeg(Options.Create(new AppOptions()), NullLogger<Ffmpeg>.Instance);
        var ex = await Assert.ThrowsAsync<FfmpegException>(() => ffmpeg.RunAsync("pc-no-such-executable", [], TimeSpan.FromSeconds(5), default));
        Assert.True(ex.Missing);
        Assert.Equal("missing", MediaMeta.KindOf(ex));
    }
}
