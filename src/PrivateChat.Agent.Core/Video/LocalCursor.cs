using PrivateChat.Contracts.Remote;

namespace PrivateChat.Agent.Video;

/// <summary>
/// 指针现在什么样、在哪（本地画指针用，来源报的）。X / Y：热点在画面上的位置（画面是 FrameWidth × FrameHeight，来源最近一次交出的那么大）。
/// Shape 为 null：还不知道形状（刚开始复制、指针还没进过这块显示器）；这时按藏着算（以前也画不出来）。
/// </summary>
public readonly record struct PointerSnapshot(CursorShape? Shape, bool Visible, int X, int Y, int FrameWidth, int FrameHeight)
{
    /// <summary>
    /// 热点在源画面（sourceWidth × sourceHeight）上的 (x, y) → 画面（width × height）上的位置：按比例换算，
    /// 和以前画进画面时一样（<see cref="CursorOverlay.Place"/>、GDI 的 DrawCursor 都是热点按比例、指针原始大小）。
    /// </summary>
    public static (int X, int Y) Scale(int x, int y, int sourceWidth, int sourceHeight, int width, int height)
        => sourceWidth <= 0 || sourceHeight <= 0 ? (0, 0)
            : ((int)(x * (double)width / sourceWidth), (int)(y * (double)height / sourceHeight));
}

/// <summary>这一刻指针怎么给控制端。Off：它不认得 Cursor 帧（老网页），画进画面、什么都不发；InVideo：画进画面，并告诉它别自己画；Local：不画进画面，发形状和位置。</summary>
public enum LocalCursorMode { Off, InVideo, Local }

/// <summary>本地画指针什么时候用。</summary>
public static class LocalCursorPolicy
{
    /// <summary>
    /// 被控端总在 VideoConfig 里带着 <see cref="RemoteFeatures.LocalCursor"/>；这个控制端（这次连上以来）在 ViewerHello 里也说了 LocalCursor 才用，
    /// 没说（老网页、还没说）就是 Off，和以前一样画进画面。说了的：平常的桌面上、来源报得了指针时是 Local；
    /// Windows 安全界面、锁屏、登录界面上（服务模式下截屏换成了 GDI，桌面也跟着换了，指针的形状不一定拿得准）、来源报不了指针时是 InVideo（照旧画进画面）。
    /// </summary>
    public static LocalCursorMode Decide(RemoteViewerFeatures viewer, bool normalDesktop, bool sourceReportsPointer)
    {
        if ((viewer & RemoteViewerFeatures.LocalCursor) == 0) return LocalCursorMode.Off;
        return normalDesktop && sourceReportsPointer ? LocalCursorMode.Local : LocalCursorMode.InVideo;
    }
}

/// <summary>
/// 本地画指针时往控制端发什么（只在采集线程上用）：
/// - 形状：这个控制端（上次 <see cref="Reset"/> 以来）没收到过这个 Id 才发，先于用它的位置帧；
/// - 位置：和上次发的不一样才发；单纯移动最多每 <see cref="MinIntervalMs"/> 毫秒一次（中间的不攒，下次直接发那时最新的），
///   换了形状、藏起来 / 显示、改成画进画面、画面换了大小马上发；
/// - 发不出去（发送队列满）：当没发，下次再试。
/// 换了控制端、换了一段界面、重发了画面配置（换显示器、改分辨率）时 <see cref="Reset"/>：形状和位置都重新发。
/// </summary>
public sealed class LocalCursorSender
{
    public const int MinIntervalMs = 30;

    private readonly HashSet<uint> _shapes = [];
    private CursorPositionFrame? _last;
    private long _lastAt;

    /// <summary>发出去的形状帧、位置帧（这次远程一共，日志用）。</summary>
    public int ShapesSent { get; private set; }
    public int PositionsSent { get; private set; }

    public void Reset()
    {
        _shapes.Clear();
        _last = null;
    }

    public void Update(LocalCursorMode mode, in PointerSnapshot pointer, long now, Func<byte[], bool> send)
    {
        if (mode == LocalCursorMode.Off)
        {
            // 控制端不认得 Cursor 帧：什么都不发。它（或者下一个）说了以后从头发
            Reset();
            return;
        }
        CursorPositionFrame next;
        if (mode == LocalCursorMode.InVideo)
            next = new(0, 0, 0, pointer.FrameWidth, pointer.FrameHeight, RemoteCursorFlags.InVideo);
        else if (pointer is { Visible: true, Shape: { } shape })
        {
            var image = shape.Image;
            if (!_shapes.Contains(image.Id))
            {
                if (!send(RemoteFrames.CursorShape(new(image.Id, image.HotX, image.HotY, image.Width, image.Height, image.Png)))) return;
                _shapes.Add(image.Id);
                ShapesSent++;
            }
            next = new(image.Id, pointer.X, pointer.Y, pointer.FrameWidth, pointer.FrameHeight, RemoteCursorFlags.Visible);
        }
        else next = new(0, 0, 0, pointer.FrameWidth, pointer.FrameHeight, RemoteCursorFlags.None);

        if (next == _last) return;
        var moveOnly = _last is { } last && last.Id == next.Id && last.Flags == next.Flags
            && last.FrameWidth == next.FrameWidth && last.FrameHeight == next.FrameHeight;
        if (moveOnly && now - _lastAt < MinIntervalMs) return;
        if (!send(RemoteFrames.CursorPosition(next))) return;
        _last = next;
        _lastAt = now;
        PositionsSent++;
    }
}
