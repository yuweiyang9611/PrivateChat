using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;

namespace PrivateChat.Agent.Video;

/// <summary>记录硬件编码器运行失败以及特定分辨率初始化失败的原因。</summary>
public sealed class EncoderFailureRegistry
{
    /// <summary>托盘进程在多次会话间复用记录。服务为每次会话新建 SessionWorker 进程，其记录随进程退出而释放。</summary>
    public static EncoderFailureRegistry Process { get; } = new();

    private readonly ConcurrentDictionary<string, string> _encoders = new(StringComparer.Ordinal);
    internal EncoderSizeFailures Sizes { get; } = new();

    public void MarkFailed(string name, string reason) => _encoders[EncoderChoice.BaseName(name)] = reason;

    public bool TryGetEncoderFailure(string name, [MaybeNullWhen(false)] out string reason)
        => _encoders.TryGetValue(EncoderChoice.BaseName(name), out reason);

    public void MarkSizeFailed(string name, int width, int height, string reason)
        => Sizes.MarkFailed(EncoderChoice.BaseName(name), width, height, reason);

    public bool TryGetSizeFailure(string name, int width, int height, [MaybeNullWhen(false)] out string reason)
        => Sizes.TryGet(EncoderChoice.BaseName(name), width, height, out reason);

    public bool IsExcluded(string name, int width, int height, [MaybeNullWhen(false)] out string reason)
        => TryGetEncoderFailure(name, out reason) || TryGetSizeFailure(name, width, height, out reason);

    public void Reset()
    {
        _encoders.Clear();
        Sizes.Clear();
    }
}
