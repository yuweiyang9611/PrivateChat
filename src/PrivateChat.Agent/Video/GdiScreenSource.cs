using System.Drawing;
using System.Runtime.InteropServices;

namespace PrivateChat.Agent.Video;

/// <summary>
/// GDI 截屏：BitBlt / StretchBlt（HALFTONE 缩放）屏幕 DC 到一张 32 位 DIB，再画上鼠标指针。
/// 进程是 Per-Monitor V2 DPI 感知（Program 里设置），坐标都是物理像素。
/// 比桌面复制（<see cref="DxgiScreenSource"/>）慢得多（一帧 17–33 ms），但在远程桌面会话、多显卡、显示器热插拔下都能用：
/// 桌面复制没经探测验证、或者用着出了错时退回这里（见 <see cref="ScreenCaptures"/>）。
/// UAC 提示和锁屏在安全桌面上，截不到（截到黑屏），见 docs/DESIGN.md 4.8 的已知限制。
/// </summary>
public sealed class GdiScreenSource : IFrameSource
{
    public const string GdiName = "GDI";

    private int _epoch = -1;
    public int ContentEpoch { get; private set; } = -1;

    public void DesktopChanged(int epoch, PrivateChat.Contracts.Remote.RemoteDesktopKind kind)
    {
        _epoch = epoch;
        ContentEpoch = -1;
        FreeBitmap();
    }

    private IntPtr _memDc;
    private IntPtr _bitmap;
    private IntPtr _oldBitmap;
    private IntPtr _bits;
    private int _width;
    private int _height;
    private byte[] _buffer = [];

    /// <summary>Screen.AllScreens 的顺序就是显示器编号（网页上选显示器发的就是它）；DeviceName 给桌面复制找显卡输出。每帧都调，要便宜。</summary>
    public static IReadOnlyList<ScreenInfo> List()
        => [.. Screen.AllScreens.Select((s, i) => new ScreenInfo(i, s.Bounds, s.Primary, s.DeviceName))];

    public IReadOnlyList<ScreenInfo> Screens() => List();

    public bool IsRealScreen => true;

    public string Name => GdiName;

    // 本地画指针：不画进画面，只报（见 LocalCursorPolicy）
    private bool _localPointer;
    private PointerSnapshot _pointer;
    private IntPtr _shapeHandle;
    private CursorShape? _shape;
    private long _shapeReadAt;
    /// <summary>同一个光标句柄隔这么久重新读一次形状（句柄可能被放掉后又分给了别的光标）。</summary>
    private const int ShapeRefreshMs = 1000;

    /// <summary>GetCursorInfo 在调用线程的桌面是输入桌面时才给得出来；给不出来时 <see cref="Pointer"/> 停在上一次。</summary>
    public bool ReportsPointer => true;

    public PointerSnapshot Pointer => _pointer;

    public void SetLocalPointer(bool local) => _localPointer = local;

    /// <summary>
    /// 现在的指针：位置（物理像素，进程是 Per-Monitor V2）按比例换算到 width × height 的画面上，形状从光标句柄读（GetIconInfo + GetDIBits，
    /// 和 DrawCursor 画进画面的是同一个、原始大小）。指针不在这块显示器上、藏着时报藏着；问不到（桌面换了）时不变。
    /// </summary>
    public void PollPointer(ScreenInfo screen, int width, int height)
    {
        try
        {
            var info = new Native.CURSORINFO { cbSize = Marshal.SizeOf<Native.CURSORINFO>() };
            if (!Native.GetCursorInfo(ref info)) return;
            var bounds = screen.Bounds;
            if ((info.flags & Native.CURSOR_SHOWING) == 0 || info.hCursor == IntPtr.Zero || !bounds.Contains(info.ptScreenPos.X, info.ptScreenPos.Y))
            {
                _pointer = new(null, false, 0, 0, width, height);
                return;
            }
            var now = Environment.TickCount64;
            if (info.hCursor != _shapeHandle || now - _shapeReadAt >= ShapeRefreshMs)
            {
                var shape = ReadShape(info.hCursor);
                // 同一个句柄、读出来一样：留着原来那个对象（它转好的图不用再转）
                if (info.hCursor != _shapeHandle || shape is null || _shape is null || !shape.SameAs(_shape)) _shape = shape;
                (_shapeHandle, _shapeReadAt) = (info.hCursor, now);
            }
            var (x, y) = PointerSnapshot.Scale(info.ptScreenPos.X - bounds.X, info.ptScreenPos.Y - bounds.Y, bounds.Width, bounds.Height, width, height);
            _pointer = new(_shape, _shape is not null, x, y, width, height);
        }
        catch (Exception)
        {
            // 指针只是好看：读不出来就停在上一次
        }
    }

    /// <summary>光标句柄 → 形状（<see cref="CursorShape.FromGdi"/>）；读不出来 null。</summary>
    private static CursorShape? ReadShape(IntPtr cursor)
    {
        if (!Native.GetIconInfo(cursor, out var icon)) return null;
        try
        {
            if (icon.hbmMask == IntPtr.Zero || Native.GetObject(icon.hbmMask, Marshal.SizeOf<Native.BITMAP>(), out var bitmap) == 0) return null;
            var width = bitmap.bmWidth;
            var maskHeight = bitmap.bmHeight;
            var height = icon.hbmColor == IntPtr.Zero ? maskHeight / 2 : maskHeight;
            if (width <= 0 || height <= 0 || width > 1024 || maskHeight > 2048) return null;
            var pitch = (width + 31) / 32 * 4;
            var mask = new byte[pitch * maskHeight];
            byte[] color = icon.hbmColor == IntPtr.Zero ? [] : new byte[width * height * 4];
            var dc = Native.GetDC(IntPtr.Zero);
            try
            {
                if (!ReadBits(dc, icon.hbmMask, width, maskHeight, 1, mask)) return null;
                if (color.Length > 0 && !ReadBits(dc, icon.hbmColor, width, height, 32, color)) return null;
            }
            finally
            {
                Native.ReleaseDC(IntPtr.Zero, dc);
            }
            return CursorShape.FromGdi(width, height, icon.xHotspot, icon.yHotspot, mask, pitch, color);
        }
        finally
        {
            if (icon.hbmMask != IntPtr.Zero) Native.DeleteObject(icon.hbmMask);
            if (icon.hbmColor != IntPtr.Zero) Native.DeleteObject(icon.hbmColor);
        }
    }

    /// <summary>把位图读成自上而下的 DIB（1 位或 32 位）。BITMAPINFO 后面留够颜色表的地方（1 位的要写两项）。</summary>
    private static unsafe bool ReadBits(IntPtr dc, IntPtr bitmap, int width, int height, int bits, byte[] buffer)
    {
        var info = stackalloc byte[Marshal.SizeOf<Native.BITMAPINFOHEADER>() + 256 * 4];
        new Span<byte>(info, Marshal.SizeOf<Native.BITMAPINFOHEADER>() + 256 * 4).Clear();
        var header = (Native.BITMAPINFOHEADER*)info;
        header->biSize = Marshal.SizeOf<Native.BITMAPINFOHEADER>();
        header->biWidth = width;
        header->biHeight = -height; // 自上而下
        header->biPlanes = 1;
        header->biBitCount = (short)bits;
        fixed (byte* pixels = buffer)
            return Native.GetDIBits(dc, bitmap, 0, (uint)height, pixels, info, 0) == height;
    }

    public CapturedFrame Capture(ScreenInfo screen, int width, int height)
    {
        EnsureBitmap(width, height);
        var b = screen.Bounds;
        var screenDc = Native.GetDC(IntPtr.Zero);
        try
        {
            bool copied;
            if (width == b.Width && height == b.Height)
            {
                copied = Native.BitBlt(_memDc, 0, 0, width, height, screenDc, b.X, b.Y, Native.SRCCOPY);
            }
            else
            {
                Native.SetStretchBltMode(_memDc, Native.HALFTONE);
                Native.SetBrushOrgEx(_memDc, 0, 0, IntPtr.Zero);
                copied = Native.StretchBlt(_memDc, 0, 0, width, height, screenDc, b.X, b.Y, b.Width, b.Height, Native.SRCCOPY);
            }
            if (_epoch >= 0 && !copied)
            {
                ContentEpoch = -1;
                var size = width * height * 4;
                if (_buffer.Length < size) _buffer = new byte[size];
                else Array.Clear(_buffer, 0, size);
                return new CapturedFrame(_buffer, width, height, width * 4);
            }
            ContentEpoch = _epoch;
            if (!_localPointer) DrawCursor(_memDc, b, width, height);
            else PollPointer(screen, width, height);
        }
        finally
        {
            Native.ReleaseDC(IntPtr.Zero, screenDc);
        }
        Native.GdiFlush();

        var stride = width * 4;
        if (_buffer.Length < stride * height) _buffer = new byte[stride * height];
        Marshal.Copy(_bits, _buffer, 0, stride * height);
        return new CapturedFrame(_buffer, width, height, stride);
    }

    /// <summary>
    /// 把现在的鼠标指针画到 hdc 上（hdc 是 bounds 这块显示器缩放到 width × height 的画面）：位置按比例缩放，指针原始大小（DrawIconEx DI_NORMAL）。
    /// 指针不在这块显示器上、或者隐藏着时不画。桌面复制自己画指针时（<see cref="CursorOverlay"/>）照着这个的样子。
    /// </summary>
    public static void DrawCursor(IntPtr hdc, Rectangle bounds, int width, int height)
    {
        var info = new Native.CURSORINFO { cbSize = Marshal.SizeOf<Native.CURSORINFO>() };
        if (!Native.GetCursorInfo(ref info) || (info.flags & Native.CURSOR_SHOWING) == 0 || info.hCursor == IntPtr.Zero) return;
        if (!bounds.Contains(info.ptScreenPos.X, info.ptScreenPos.Y)) return;
        int hotX = 0, hotY = 0;
        if (Native.GetIconInfo(info.hCursor, out var icon))
        {
            hotX = icon.xHotspot;
            hotY = icon.yHotspot;
            if (icon.hbmMask != IntPtr.Zero) Native.DeleteObject(icon.hbmMask);
            if (icon.hbmColor != IntPtr.Zero) Native.DeleteObject(icon.hbmColor);
        }
        var x = (int)((info.ptScreenPos.X - bounds.X) * (double)width / bounds.Width) - hotX;
        var y = (int)((info.ptScreenPos.Y - bounds.Y) * (double)height / bounds.Height) - hotY;
        Native.DrawIconEx(hdc, x, y, info.hCursor, 0, 0, 0, IntPtr.Zero, Native.DI_NORMAL);
    }

    private void EnsureBitmap(int width, int height)
    {
        if (_bitmap != IntPtr.Zero && width == _width && height == _height) return;
        FreeBitmap();
        var screenDc = Native.GetDC(IntPtr.Zero);
        try
        {
            _memDc = Native.CreateCompatibleDC(screenDc);
            var header = new Native.BITMAPINFOHEADER
            {
                biSize = Marshal.SizeOf<Native.BITMAPINFOHEADER>(),
                biWidth = width,
                biHeight = -height, // 自上而下
                biPlanes = 1,
                biBitCount = 32,
            };
            _bitmap = Native.CreateDIBSection(screenDc, ref header, 0, out _bits, IntPtr.Zero, 0);
            if (_bitmap == IntPtr.Zero) throw new InvalidOperationException($"CreateDIBSection {width}x{height} 失败");
            _oldBitmap = Native.SelectObject(_memDc, _bitmap);
            _width = width;
            _height = height;
        }
        finally
        {
            Native.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private void FreeBitmap()
    {
        if (_memDc != IntPtr.Zero)
        {
            if (_oldBitmap != IntPtr.Zero) Native.SelectObject(_memDc, _oldBitmap);
            Native.DeleteDC(_memDc);
        }
        if (_bitmap != IntPtr.Zero) Native.DeleteObject(_bitmap);
        _memDc = _bitmap = _oldBitmap = _bits = IntPtr.Zero;
    }

    public void Dispose() => FreeBitmap();

    private static class Native
    {
        public const int SRCCOPY = 0x00CC0020;
        public const int HALFTONE = 4;
        public const int CURSOR_SHOWING = 1;
        public const int DI_NORMAL = 3;

        [StructLayout(LayoutKind.Sequential)]
        public struct POINT { public int X; public int Y; }

        [StructLayout(LayoutKind.Sequential)]
        public struct CURSORINFO { public int cbSize; public int flags; public IntPtr hCursor; public POINT ptScreenPos; }

        [StructLayout(LayoutKind.Sequential)]
        public struct ICONINFO { public bool fIcon; public int xHotspot; public int yHotspot; public IntPtr hbmMask; public IntPtr hbmColor; }

        [StructLayout(LayoutKind.Sequential)]
        public struct BITMAP
        {
            public int bmType; public int bmWidth; public int bmHeight; public int bmWidthBytes;
            public short bmPlanes; public short bmBitsPixel; public IntPtr bmBits;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct BITMAPINFOHEADER
        {
            public int biSize; public int biWidth; public int biHeight; public short biPlanes; public short biBitCount;
            public int biCompression; public int biSizeImage; public int biXPelsPerMeter; public int biYPelsPerMeter;
            public int biClrUsed; public int biClrImportant;
        }

        [DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr hwnd);
        [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);
        [DllImport("user32.dll")] public static extern bool GetCursorInfo(ref CURSORINFO info);
        [DllImport("user32.dll")] public static extern bool GetIconInfo(IntPtr icon, out ICONINFO info);
        [DllImport("user32.dll")] public static extern bool DrawIconEx(IntPtr hdc, int x, int y, IntPtr icon, int cx, int cy, int step, IntPtr brush, int flags);
        [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleDC(IntPtr hdc);
        [DllImport("gdi32.dll")] public static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFOHEADER header, int usage, out IntPtr bits, IntPtr section, int offset);
        [DllImport("gdi32.dll")] public static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
        [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr obj);
        [DllImport("gdi32.dll")] public static extern bool DeleteDC(IntPtr hdc);
        [DllImport("gdi32.dll")] public static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, int rop);
        [DllImport("gdi32.dll")] public static extern bool StretchBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, int sw, int sh, int rop);
        [DllImport("gdi32.dll")] public static extern int SetStretchBltMode(IntPtr hdc, int mode);
        [DllImport("gdi32.dll")] public static extern bool SetBrushOrgEx(IntPtr hdc, int x, int y, IntPtr old);
        [DllImport("gdi32.dll")] public static extern bool GdiFlush();
        [DllImport("gdi32.dll", EntryPoint = "GetObjectW")] public static extern int GetObject(IntPtr obj, int size, out BITMAP bitmap);
        [DllImport("gdi32.dll")] public static extern unsafe int GetDIBits(IntPtr hdc, IntPtr bitmap, uint start, uint lines, byte* bits, byte* info, uint usage);
    }
}
