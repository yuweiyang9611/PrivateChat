using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent.Video;

/// <summary>测试画面上加一条色带，不改底图来源复用的缓冲区。</summary>
internal sealed class DesktopPatternSource(IFrameSource pattern, int holdMs) : IFrameSource
{
    private byte[] _pixels = [];
    private RemoteDesktopKind _kind;
    private int _epoch;
    private long _freshAt;
    public int ContentEpoch { get; private set; } = -1;
    public IReadOnlyList<ScreenInfo> Screens() => pattern.Screens();
    public bool ReportsPointer => pattern.ReportsPointer;
    public PointerSnapshot Pointer => pattern.Pointer;
    public void SetLocalPointer(bool local) => pattern.SetLocalPointer(local);
    public void PollPointer(ScreenInfo screen, int width, int height) => pattern.PollPointer(screen, width, height);

    public void DesktopChanged(int epoch, RemoteDesktopKind kind)
    {
        (_epoch, _kind, _freshAt) = (epoch, kind, Environment.TickCount64 + holdMs);
        ContentEpoch = -1;
    }

    public CapturedFrame Capture(ScreenInfo screen, int width, int height)
    {
        var frame = pattern.Capture(screen, width, height);
        if (Environment.TickCount64 >= _freshAt) ContentEpoch = _epoch;
        if (_kind == RemoteDesktopKind.Normal && ContentEpoch == _epoch) return frame;
        var size = frame.Stride * height;
        if (_pixels.Length < size) _pixels = new byte[size];
        if (ContentEpoch != _epoch) Array.Clear(_pixels, 0, size);
        else
        {
            frame.Data.AsSpan(0, size).CopyTo(_pixels);
            var band = _pixels.AsSpan((height / 4) * frame.Stride, Math.Max(1, height / 8) * frame.Stride);
            System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(band).Fill(
                _kind == RemoteDesktopKind.LockScreen ? 0xff9933ccu : 0xffffff00u);
        }
        return new CapturedFrame(_pixels, width, height, frame.Stride);
    }

    public void Dispose() => pattern.Dispose();
}
