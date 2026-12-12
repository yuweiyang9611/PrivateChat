using System.Text.Json;
using System.Text.Json.Nodes;
using ImageMagick;
using PrivateChat.Api.Infrastructure.Media;

namespace PrivateChat.Api.Features.Blobs;

/// <summary>
/// derived_blobs.meta 里的处理记录：成功多 waitMs / ms，失败多 stage / kind / exitCode / ms / waitMs（原有的 mime、width、error 等字段原样保留，
/// 网页和别的服务只读 mime）。只放数字和固定代码：不记 ffmpeg 的输出原文、路径、文件名。
/// waitMs = 开始处理时离这一行创建过了多久（排队多久）；ms = 这一步处理花了多久。
/// </summary>
public static class MediaMeta
{
    public const string StageProbe = "probe", StageThumb = "thumb", StagePoster = "poster", StageTranscode = "transcode", StageAudio = "audio";
    public const string KindTimeout = "timeout", KindExit = "exit", KindMissing = "missing", KindDecode = "decode", KindIo = "io", KindOther = "other";

    public static string KindOf(Exception ex) => ex switch
    {
        FfmpegException { TimedOut: true } => KindTimeout,
        FfmpegException { Missing: true } => KindMissing,
        FfmpegException { ExitCode: not null } => KindExit,
        MagickException => KindDecode,
        IOException => KindIo,
        _ => KindOther,
    };

    public static string Ready(object meta, long ms, long waitMs)
    {
        var node = JsonSerializer.SerializeToNode(meta)!.AsObject();
        node["waitMs"] = Math.Max(0, waitMs);
        node["ms"] = Math.Max(0, ms);
        return node.ToJsonString();
    }

    public static string Failure(string error, string stage, string kind, int? exitCode, long ms, long waitMs)
    {
        var node = new JsonObject { ["error"] = error, ["stage"] = stage, ["kind"] = kind };
        if (exitCode is { } code) node["exitCode"] = code;
        node["ms"] = Math.Max(0, ms);
        node["waitMs"] = Math.Max(0, waitMs);
        return node.ToJsonString();
    }
}
