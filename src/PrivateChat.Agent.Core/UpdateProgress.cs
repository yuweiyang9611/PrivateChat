using System.Text.Json.Serialization;

namespace PrivateChat.Agent;

public enum UpdateStage { CheckingCache, Connecting, Downloading, Verifying, CacheHit, Verified, Installing }

/// <summary>
/// BytesReceived 只计这次下载从网络读到的字节（断点续传时不含以前留下的部分），复用缓存时为 0；速度也只按它算。
/// Downloaded：安装包已经在本机的字节，含以前几次下好、这次接着下的部分（进度条和"已下载 x / y"用它）；
/// 老版本（经服务的管道传过来时）没有这一项，按 BytesReceived 算（<see cref="DownloadedBytes"/>）。
/// 计时均为毫秒。ElapsedMs：Connecting 时是这一次连接已经等了多久，之后是从开始下载到现在。
/// </summary>
public sealed record UpdateProgress(UpdateStage Stage, long BytesReceived, long TotalBytes,
    long? BytesPerSecond = null, long? FirstByteMs = null, long? TransferMs = null, long? VerifyMs = null, long? ElapsedMs = null,
    long? Downloaded = null)
{
    /// <summary>给人看的"已下载"：含续传前已有的部分。</summary>
    [JsonIgnore]
    public long DownloadedBytes => Downloaded ?? BytesReceived;
}

public sealed class UpdateIntegrityException(string message) : IOException(message) { }

/// <summary>
/// 下载线程计字节，采样定时器每半秒读一次。在等待下一块数据时也能更新速度。
/// 一次下载里断了会接着重连（<see cref="Attempt"/>）：网络字节和速度跨重连累计，本机已有的字节按每次重连时 .part 的长度重新算。
/// </summary>
internal sealed class UpdateTransferMeter(long totalBytes, long storedBytes = 0)
{
    public const int IntervalMs = 500;
    private readonly Lock _gate = new();
    private long _bytes;
    private long _stored = storedBytes;
    private long? _firstByteMs;
    private long _sampleAt;
    private long _sampleBytes;
    private long? _speed;
    private bool _waiting = true;
    private long _attemptAt;

    /// <summary>这次下载一共从网络收到的字节。</summary>
    public long NetworkBytes { get { lock (_gate) return _bytes; } }

    /// <summary>安装包已经在本机的字节（.part 的长度）。</summary>
    public long StoredBytes { get { lock (_gate) return _stored; } }

    /// <summary>开始一次连接：.part 里现在有 stored 字节（服务器不认续传、要从头写时是 0）。收到第一块数据以前算 Connecting。</summary>
    public void Attempt(long stored, long nowMs)
    {
        lock (_gate)
        {
            _stored = stored;
            _waiting = true;
            _attemptAt = nowMs;
        }
    }

    /// <summary>服务器改成整份重发：本机已有的从 0 算起（不算重新连接，速度照常）。</summary>
    public void StartOver()
    {
        lock (_gate) _stored = 0;
    }

    public void Received(int count, long nowMs)
    {
        if (count <= 0) return;
        lock (_gate)
        {
            if (_firstByteMs is null)
            {
                _firstByteMs = nowMs;
                _sampleAt = nowMs;
                _sampleBytes = count;
            }
            _bytes += count;
            _stored += count;
            _waiting = false;
        }
    }

    public UpdateProgress Sample(long nowMs)
    {
        lock (_gate)
        {
            if (_firstByteMs is not { } first)
                return new(UpdateStage.Connecting, 0, totalBytes, ElapsedMs: nowMs - _attemptAt, Downloaded: _stored);
            var interval = nowMs - _sampleAt;
            if (interval >= IntervalMs)
            {
                _speed = (_bytes - _sampleBytes) * 1000 / interval;
                _sampleAt = nowMs;
                _sampleBytes = _bytes;
            }
            // 断了正在重连：照样报已经收到的和速度（会慢慢落到 0），阶段回到 Connecting
            return _waiting
                ? new(UpdateStage.Connecting, _bytes, totalBytes, _speed, first, nowMs - first, ElapsedMs: nowMs - _attemptAt, Downloaded: _stored)
                : new(UpdateStage.Downloading, _bytes, totalBytes, _speed, first, nowMs - first, ElapsedMs: nowMs, Downloaded: _stored);
        }
    }
}
