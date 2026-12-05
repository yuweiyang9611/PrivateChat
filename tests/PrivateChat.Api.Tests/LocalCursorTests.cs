using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using PrivateChat.Agent.Video;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Api.Tests;

/// <summary>
/// 本地画指针：Cursor 帧的线格式；三种指针格式（单色、彩色、带掩码的彩色）和 GDI 光标转成 RGBA / PNG（反色的部分换成黑色加白边、热点、太大的缩小）；
/// 什么时候用（两边都说了才用）；被控端发什么、什么时候发。
/// </summary>
public class LocalCursorTests
{
    // ---- 线格式 ----

    [Fact]
    public void Shape_frame_round_trips()
    {
        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 1, 2, 3 };
        var wire = RemoteFrames.CursorShape(new CursorShapeFrame(0xDEADBEEF, 5, 7, 32, 48, png));
        Assert.Equal([0x03, 0x01, 0xEF, 0xBE, 0xAD, 0xDE, 5, 0, 7, 0, 32, 0, 48, 0], wire[..14]);
        Assert.Equal(png, wire[14..]);
        var parsed = Assert.IsType<CursorShapeFrame>(RemoteFrames.ParseCursorShape(wire));
        Assert.Equal((0xDEADBEEFu, 5, 7, 32, 48), (parsed.Id, parsed.HotX, parsed.HotY, parsed.Width, parsed.Height));
        Assert.Equal(png, parsed.Png);
        Assert.Null(RemoteFrames.ParseCursorPosition(wire));
        Assert.Null(RemoteFrames.ParseCursorShape(wire[..13]));
    }

    [Fact]
    public void Position_frame_round_trips_and_clamps()
    {
        var frame = new CursorPositionFrame(42, -3, 1079, 1920, 1080, RemoteCursorFlags.Visible);
        var wire = RemoteFrames.CursorPosition(frame);
        Assert.Equal(15, wire.Length);
        Assert.Equal([0x03, 0x02, 42, 0, 0, 0, 0xFD, 0xFF, 0x37, 0x04, 0x80, 0x07, 0x38, 0x04, 1], wire);
        Assert.Equal(frame, RemoteFrames.ParseCursorPosition(wire));
        Assert.Null(RemoteFrames.ParseCursorShape(wire));
        // 超出 i16 的坐标夹住，不绕回
        var far = RemoteFrames.ParseCursorPosition(RemoteFrames.CursorPosition(frame with { X = 100_000, Y = -100_000 }))!;
        Assert.Equal((short.MaxValue, short.MinValue), (far.X, far.Y));
        // 不认识的标志位原样留着
        wire[14] = 0x83;
        Assert.Equal((RemoteCursorFlags)0x83, RemoteFrames.ParseCursorPosition(wire)!.Flags);
    }

    [Fact]
    public void Feature_bits_match_the_web_page()
    {
        Assert.Equal(4, (int)RemoteViewerFeatures.LocalCursor);
        Assert.Equal(32, (int)RemoteFeatures.LocalCursor);
        Assert.Equal(0x03, (int)RemoteFrameType.Cursor);
        Assert.Equal(new ControlFrame.ViewerHello(RemoteViewerFeatures.FollowsDesktop | RemoteViewerFeatures.AcksDesktop | RemoteViewerFeatures.LocalCursor),
            RemoteFrames.ParseControl([0x21, 7]));
    }

    // ---- 指针转成图 ----

    /// <summary>单色指针：AND、XOR 各 rows 行，每行 1 字节（宽不超过 8）。</summary>
    private static CursorShape Mono(int width, byte[] and, byte[] xor, int hotX = 0, int hotY = 0)
        => CursorShape.FromDxgi(CursorShape.TypeMonochrome, width, and.Length * 2, 1, hotX, hotY, [.. and, .. xor])!;

    private static CursorShape Bgra(int type, int width, int height, int hotX, int hotY, Func<int, int, (byte B, byte G, byte R, byte A)> pixel)
    {
        var buffer = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var (b, g, r, a) = pixel(x, y);
                var o = (y * width + x) * 4;
                (buffer[o], buffer[o + 1], buffer[o + 2], buffer[o + 3]) = (b, g, r, a);
            }
        return CursorShape.FromDxgi(type, width, height, width * 4, hotX, hotY, buffer)!;
    }

    private static (byte R, byte G, byte B, byte A) At(CursorImage image, int x, int y)
    {
        var o = (y * image.Width + x) * 4;
        return (image.Rgba[o], image.Rgba[o + 1], image.Rgba[o + 2], image.Rgba[o + 3]);
    }

    private static readonly (byte, byte, byte, byte) Clear = (0, 0, 0, 0), Black = (0, 0, 0, 255), White = (255, 255, 255, 255);

    [Fact]
    public void Monochrome_cursor_keeps_black_white_and_transparent_pixels()
    {
        // 一行 4 个像素：AND 1001、XOR 0011 → 透明、黑、白、反色
        var image = Mono(4, [0x90], [0x30]).Image;
        Assert.Equal((4, 1), (image.Width, image.Height));
        Assert.Equal(Clear, At(image, 0, 0));
        Assert.Equal(Black, At(image, 1, 0));
        Assert.Equal(White, At(image, 2, 0)); // 本来就是白的（不是描的边）
        Assert.Equal(Black, At(image, 3, 0)); // 反色换成黑色
    }

    [Fact]
    public void Inverting_pixels_become_black_with_a_white_outline()
    {
        // 5×3，只有正中 (2, 1) 是反色（I 形光标那种），别的都透明
        var image = Mono(5, [0xF8, 0xF8, 0xF8], [0x00, 0x20, 0x00], hotX: 2, hotY: 1).Image;
        Assert.Equal(Black, At(image, 2, 1));
        foreach (var (x, y) in new[] { (1, 0), (2, 0), (3, 0), (1, 1), (3, 1), (1, 2), (2, 2), (3, 2) })
            Assert.Equal(White, At(image, x, y));
        foreach (var y in new[] { 0, 1, 2 })
        {
            Assert.Equal(Clear, At(image, 0, y));
            Assert.Equal(Clear, At(image, 4, y));
        }
        Assert.Equal((2, 1), (image.HotX, image.HotY));
    }

    [Fact]
    public void Color_cursor_keeps_straight_alpha()
    {
        var image = Bgra(CursorShape.TypeColor, 2, 1, 1, 0, (x, _) => x == 0 ? ((byte)10, (byte)20, (byte)30, (byte)128) : ((byte)50, (byte)60, (byte)70, (byte)0)).Image;
        Assert.Equal(((byte)30, (byte)20, (byte)10, (byte)128), At(image, 0, 0));
        Assert.Equal(Clear, At(image, 1, 0));
        Assert.Equal((1, 0), (image.HotX, image.HotY));
    }

    [Fact]
    public void Masked_color_cursor_replaces_xors_and_hides_black()
    {
        // A = 0：不透明的这个颜色；A = 0xFF、黑色：不画（但挨着反色的那一个描成白边）；A = 0xFF、白色：反色 → 黑色
        var image = Bgra(CursorShape.TypeMaskedColor, 4, 1, 0, 0, x => x switch
        {
            0 => ((byte)1, (byte)2, (byte)3, (byte)0),
            1 => ((byte)0, (byte)0, (byte)0, (byte)0xFF),
            2 => ((byte)255, (byte)255, (byte)255, (byte)0xFF),
            _ => ((byte)0, (byte)0, (byte)0, (byte)0xFF),
        }).Image;
        Assert.Equal(((byte)3, (byte)2, (byte)1, (byte)255), At(image, 0, 0));
        Assert.Equal(White, At(image, 1, 0));
        Assert.Equal(Black, At(image, 2, 0));
        Assert.Equal(White, At(image, 3, 0));
    }

    private static CursorShape Bgra(int type, int width, int height, int hotX, int hotY, Func<int, (byte B, byte G, byte R, byte A)> pixel)
        => Bgra(type, width, height, hotX, hotY, (x, _) => pixel(x));

    [Fact]
    public void Big_cursors_are_scaled_down_with_the_hotspot()
    {
        var red = Bgra(CursorShape.TypeColor, 256, 256, 100, 200, (_, _) => ((byte)0, (byte)0, (byte)255, (byte)255)).Image;
        Assert.Equal((128, 128, 50, 100), (red.Width, red.Height, red.HotX, red.HotY));
        Assert.Equal(((byte)255, (byte)0, (byte)0, (byte)255), At(red, 64, 64));

        var wide = Bgra(CursorShape.TypeColor, 300, 150, 299, 149, (_, _) => ((byte)0, (byte)0, (byte)0, (byte)255)).Image;
        Assert.Equal((128, 64), (wide.Width, wide.Height));
        Assert.Equal((127, 63), (wide.HotX, wide.HotY)); // 夹在图里

        // 半透明边：透明像素的颜色不渗进来（预乘后平均）
        var half = Bgra(CursorShape.TypeColor, 256, 2, 0, 0, (x, _) => x % 2 == 0 ? ((byte)0, (byte)0, (byte)255, (byte)255) : ((byte)255, (byte)0, (byte)0, (byte)0)).Image;
        Assert.Equal(((byte)255, (byte)0, (byte)0, (byte)128), At(half, 0, 0));
    }

    [Fact]
    public void Id_depends_on_pixels_and_hotspot_only()
    {
        var a = Mono(5, [0xF8, 0xF8, 0xF8], [0x00, 0x20, 0x00], 2, 1).Image;
        var b = Mono(5, [0xF8, 0xF8, 0xF8], [0x00, 0x20, 0x00], 2, 1).Image;
        var moved = Mono(5, [0xF8, 0xF8, 0xF8], [0x00, 0x20, 0x00], 1, 1).Image;
        var other = Mono(5, [0xF8, 0xF8, 0xF8], [0x00, 0x10, 0x00], 2, 1).Image;
        Assert.Equal(a.Id, b.Id);
        Assert.NotEqual(a.Id, moved.Id);
        Assert.NotEqual(a.Id, other.Id);
        Assert.NotEqual(0u, a.Id);
        Assert.True(Mono(5, [0xF8, 0xF8, 0xF8], [0x00, 0x20, 0x00], 2, 1).SameAs(Mono(5, [0xF8, 0xF8, 0xF8], [0x00, 0x20, 0x00], 2, 1)));
        Assert.False(Mono(5, [0xF8, 0xF8, 0xF8], [0x00, 0x20, 0x00], 2, 1).SameAs(Mono(5, [0xF8, 0xF8, 0xF8], [0x00, 0x20, 0x00], 1, 1)));
    }

    [Fact]
    public void Png_decodes_back_to_the_same_rgba()
    {
        foreach (var image in new[]
        {
            Mono(5, [0xF8, 0xF8, 0xF8], [0x00, 0x20, 0x00], 2, 1).Image,
            Bgra(CursorShape.TypeColor, 17, 9, 3, 4, (x, y) => ((byte)(x * 13), (byte)(y * 27), (byte)(x * y), (byte)(x * 15))).Image,
            TestPatternSource.Arrow.Image,
        })
        {
            var (width, height, rgba) = DecodePng(image.Png);
            Assert.Equal((image.Width, image.Height), (width, height));
            Assert.Equal(image.Rgba, rgba);
        }
    }

    [Fact]
    public void Gdi_monochrome_cursor_is_the_same_as_the_dxgi_one()
    {
        // GetDIBits 读出来的 1 位位图每行按 4 字节对齐
        byte[] mask = [0xF8, 0, 0, 0, 0xF8, 0, 0, 0, 0xF8, 0, 0, 0, 0x00, 0, 0, 0, 0x20, 0, 0, 0, 0x00, 0, 0, 0];
        var gdi = CursorShape.FromGdi(5, 3, 2, 1, mask, 4, [])!;
        var dxgi = Mono(5, [0xF8, 0xF8, 0xF8], [0x00, 0x20, 0x00], 2, 1);
        Assert.True(gdi.SameAs(dxgi));
        Assert.Equal(dxgi.Image.Id, gdi.Image.Id);
    }

    [Fact]
    public void Gdi_color_cursor_uses_alpha_or_falls_back_to_the_mask()
    {
        // 带不透明度：按彩色（掩码不看）
        byte[] alpha = [10, 20, 30, 200, 0, 0, 0, 0];
        var withAlpha = CursorShape.FromGdi(2, 1, 1, 0, [0xC0, 0, 0, 0], 4, alpha)!.Image;
        Assert.Equal(((byte)30, (byte)20, (byte)10, (byte)200), At(withAlpha, 0, 0));
        Assert.Equal(Clear, At(withAlpha, 1, 0));

        // 不透明度全是 0 的老式彩色光标：AND = 0 不透明、AND = 1 黑色不画、AND = 1 白色反色
        byte[] color = [1, 2, 3, 0, 0, 0, 0, 0, 255, 255, 255, 0];
        var masked = CursorShape.FromGdi(3, 1, 0, 0, [0x60, 0, 0, 0], 4, color)!.Image;
        Assert.Equal(((byte)3, (byte)2, (byte)1, (byte)255), At(masked, 0, 0));
        Assert.Equal(White, At(masked, 1, 0)); // 挨着反色：白边
        Assert.Equal(Black, At(masked, 2, 0));

        Assert.Null(CursorShape.FromGdi(0, 1, 0, 0, [0], 4, []));
        Assert.Null(CursorShape.FromGdi(2, 2, 0, 0, [0, 0, 0, 0], 4, [1, 2, 3])); // 彩色位图不够大
    }

    // ---- 什么时候用 ----

    [Fact]
    public void Local_cursor_is_used_only_when_the_viewer_asked_and_the_desktop_allows()
    {
        const RemoteViewerFeatures old = RemoteViewerFeatures.FollowsDesktop | RemoteViewerFeatures.AcksDesktop;
        Assert.Equal(LocalCursorMode.Off, LocalCursorPolicy.Decide(RemoteViewerFeatures.None, true, true));
        Assert.Equal(LocalCursorMode.Off, LocalCursorPolicy.Decide(old, true, true));
        Assert.Equal(LocalCursorMode.Off, LocalCursorPolicy.Decide(old, false, false));
        Assert.Equal(LocalCursorMode.Local, LocalCursorPolicy.Decide(old | RemoteViewerFeatures.LocalCursor, true, true));
        Assert.Equal(LocalCursorMode.Local, LocalCursorPolicy.Decide(RemoteViewerFeatures.LocalCursor, true, true));
        Assert.Equal(LocalCursorMode.InVideo, LocalCursorPolicy.Decide(RemoteViewerFeatures.LocalCursor, normalDesktop: false, sourceReportsPointer: true));
        Assert.Equal(LocalCursorMode.InVideo, LocalCursorPolicy.Decide(RemoteViewerFeatures.LocalCursor, normalDesktop: true, sourceReportsPointer: false));
    }

    [Fact]
    public void Hotspot_scales_like_the_drawn_pointer()
    {
        Assert.Equal((640, 360), PointerSnapshot.Scale(960, 540, 1920, 1080, 1280, 720));
        Assert.Equal((0, 0), PointerSnapshot.Scale(5, 5, 0, 0, 1280, 720));
        Assert.Equal((1279, 0), PointerSnapshot.Scale(1919, 0, 1920, 1080, 1280, 720));
    }

    [Fact]
    public void Test_pattern_reports_its_fake_pointer_without_drawing_it()
    {
        using var source = new TestPatternSource();
        IFrameSource frames = source;
        Assert.True(frames.ReportsPointer);
        var screen = frames.Screens()[0];
        frames.Capture(screen, 1280, 720);
        Assert.Equal(new PointerSnapshot(TestPatternSource.Arrow, true, 320, 180, 1280, 720), frames.Pointer);
        Assert.Equal((12, 19, 0, 0), (TestPatternSource.Arrow.Image.Width, TestPatternSource.Arrow.Image.Height, TestPatternSource.Arrow.Image.HotX, TestPatternSource.Arrow.Image.HotY));
        frames.PollPointer(screen, 640, 360);
        Assert.Equal((160, 90, 640, 360), (frames.Pointer.X, frames.Pointer.Y, frames.Pointer.FrameWidth, frames.Pointer.FrameHeight));
    }

    // ---- 被控端发什么 ----

    private sealed class Wire
    {
        public readonly List<byte[]> Frames = [];
        public bool Fail;
        public bool Send(byte[] frame)
        {
            if (Fail) return false;
            Frames.Add(frame);
            return true;
        }
        public List<byte[]> Take()
        {
            var taken = Frames.ToList();
            Frames.Clear();
            return taken;
        }
    }

    private static readonly CursorShape Arrow = TestPatternSource.Arrow;
    private static readonly CursorShape Beam = Mono(5, [0xF8, 0xF8, 0xF8], [0x00, 0x20, 0x00], 2, 1);

    private static PointerSnapshot Pointer(CursorShape? shape, int x, int y, bool visible = true) => new(shape, visible, x, y, 1280, 720);

    private static CursorPositionFrame Position(byte[] frame) => Assert.IsType<CursorPositionFrame>(RemoteFrames.ParseCursorPosition(frame));

    [Fact]
    public void Sender_sends_a_shape_once_then_only_changed_positions()
    {
        var wire = new Wire();
        var sender = new LocalCursorSender();
        sender.Update(LocalCursorMode.Local, Pointer(Arrow, 100, 50), 1000, wire.Send);
        var first = wire.Take();
        Assert.Equal(2, first.Count);
        var shape = Assert.IsType<CursorShapeFrame>(RemoteFrames.ParseCursorShape(first[0]));
        Assert.Equal((Arrow.Image.Id, 12, 19, 0, 0), (shape.Id, shape.Width, shape.Height, shape.HotX, shape.HotY));
        Assert.Equal(Arrow.Image.Png, shape.Png);
        Assert.Equal(new CursorPositionFrame(Arrow.Image.Id, 100, 50, 1280, 720, RemoteCursorFlags.Visible), Position(first[1]));

        // 没变：不发
        sender.Update(LocalCursorMode.Local, Pointer(Arrow, 100, 50), 1100, wire.Send);
        Assert.Empty(wire.Take());

        // 移动：离上一次发过了 30 ms 就马上发；30 ms 以内的先不发，到了发那时最新的
        sender.Update(LocalCursorMode.Local, Pointer(Arrow, 101, 50), 1110, wire.Send);
        Assert.Equal(101, Position(Assert.Single(wire.Take())).X);
        sender.Update(LocalCursorMode.Local, Pointer(Arrow, 105, 52), 1125, wire.Send);
        sender.Update(LocalCursorMode.Local, Pointer(Arrow, 107, 53), 1139, wire.Send);
        Assert.Empty(wire.Take());
        sender.Update(LocalCursorMode.Local, Pointer(Arrow, 107, 53), 1140, wire.Send);
        var moved = Position(Assert.Single(wire.Take()));
        Assert.Equal((107, 53), (moved.X, moved.Y));

        // 换了形状：马上发（先形状、后位置），不等 30 ms
        sender.Update(LocalCursorMode.Local, Pointer(Beam, 107, 53), 1145, wire.Send);
        var beam = wire.Take();
        Assert.Equal(2, beam.Count);
        Assert.Equal(Beam.Image.Id, RemoteFrames.ParseCursorShape(beam[0])!.Id);
        Assert.Equal(Beam.Image.Id, Position(beam[1]).Id);

        // 换回见过的形状：只发位置
        sender.Update(LocalCursorMode.Local, Pointer(Arrow, 107, 53), 1150, wire.Send);
        Assert.Equal(Arrow.Image.Id, Position(Assert.Single(wire.Take())).Id);
        Assert.Equal((2, 5), (sender.ShapesSent, sender.PositionsSent));
    }

    [Fact]
    public void Sender_reports_hidden_and_in_video_states_immediately()
    {
        var wire = new Wire();
        var sender = new LocalCursorSender();
        sender.Update(LocalCursorMode.Local, Pointer(Arrow, 10, 10), 0, wire.Send);
        wire.Take();
        sender.Update(LocalCursorMode.Local, Pointer(Arrow, 10, 10, visible: false), 5, wire.Send);
        Assert.Equal(new CursorPositionFrame(0, 0, 0, 1280, 720, RemoteCursorFlags.None), Position(Assert.Single(wire.Take())));
        sender.Update(LocalCursorMode.Local, Pointer(null, 0, 0), 100, wire.Send); // 不知道形状也按藏着算
        Assert.Empty(wire.Take());
        sender.Update(LocalCursorMode.InVideo, Pointer(Arrow, 10, 10), 101, wire.Send);
        Assert.Equal(new CursorPositionFrame(0, 0, 0, 1280, 720, RemoteCursorFlags.InVideo), Position(Assert.Single(wire.Take())));
        sender.Update(LocalCursorMode.InVideo, Pointer(Arrow, 20, 20), 500, wire.Send);
        Assert.Empty(wire.Take());
        // 回到本地画：形状已经发过，只发位置
        sender.Update(LocalCursorMode.Local, Pointer(Arrow, 20, 20), 501, wire.Send);
        Assert.Equal(RemoteCursorFlags.Visible, Position(Assert.Single(wire.Take())).Flags);
    }

    [Fact]
    public void Sender_starts_over_after_reset_off_or_a_failed_send()
    {
        var wire = new Wire();
        var sender = new LocalCursorSender();
        sender.Update(LocalCursorMode.Local, Pointer(Arrow, 1, 1), 0, wire.Send);
        Assert.Equal(2, wire.Take().Count);

        // 换了控制端 / 换了一段界面 / 重发了画面配置：形状、位置都重发
        sender.Reset();
        sender.Update(LocalCursorMode.Local, Pointer(Arrow, 1, 1), 10, wire.Send);
        Assert.Equal(2, wire.Take().Count);

        // 老网页（Off）：什么都不发；之后又说了 LocalCursor：从头发
        sender.Update(LocalCursorMode.Off, Pointer(Arrow, 1, 1), 20, wire.Send);
        Assert.Empty(wire.Take());
        sender.Update(LocalCursorMode.Local, Pointer(Arrow, 1, 1), 30, wire.Send);
        Assert.Equal(2, wire.Take().Count);

        // 发送队列满：形状没发出去就当没发，下次再来
        sender.Reset();
        wire.Fail = true;
        sender.Update(LocalCursorMode.Local, Pointer(Beam, 2, 2), 40, wire.Send);
        wire.Fail = false;
        Assert.Empty(wire.Take());
        sender.Update(LocalCursorMode.Local, Pointer(Beam, 2, 2), 41, wire.Send);
        var again = wire.Take();
        Assert.Equal(2, again.Count);
        Assert.NotNull(RemoteFrames.ParseCursorShape(again[0]));

        // 位置没发出去：下次照样发（不受 30 ms 限制挡住）
        wire.Fail = true;
        sender.Update(LocalCursorMode.Local, Pointer(Beam, 9, 9), 100, wire.Send);
        wire.Fail = false;
        sender.Update(LocalCursorMode.Local, Pointer(Beam, 9, 9), 101, wire.Send);
        var retried = Position(Assert.Single(wire.Frames));
        Assert.Equal((9, 9), (retried.X, retried.Y));
    }

    // ---- PNG（测试自己解，不用编码器那份） ----

    private static (int Width, int Height, byte[] Rgba) DecodePng(byte[] png)
    {
        Assert.Equal([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A], png[..8]);
        int width = 0, height = 0, pos = 8;
        using var idat = new MemoryStream();
        var ended = false;
        while (!ended)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(pos));
            var type = Encoding.ASCII.GetString(png, pos + 4, 4);
            var data = png.AsSpan(pos + 8, length);
            Assert.Equal(Crc32(png.AsSpan(pos + 4, 4 + length)), BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(pos + 8 + length)));
            switch (type)
            {
                case "IHDR":
                    (width, height) = (BinaryPrimitives.ReadInt32BigEndian(data), BinaryPrimitives.ReadInt32BigEndian(data[4..]));
                    Assert.Equal([8, 6, 0, 0, 0], data[8..13].ToArray()); // 8 位 RGBA、不隔行
                    break;
                case "IDAT":
                    idat.Write(data);
                    break;
                case "IEND":
                    ended = true;
                    break;
            }
            pos += 12 + length;
        }
        Assert.Equal(png.Length, pos);
        idat.Position = 0;
        using var zlib = new ZLibStream(idat, CompressionMode.Decompress);
        using var raw = new MemoryStream();
        zlib.CopyTo(raw);
        var bytes = raw.ToArray();
        var stride = width * 4;
        Assert.Equal(height * (1 + stride), bytes.Length);
        var rgba = new byte[height * stride];
        for (var y = 0; y < height; y++)
        {
            Assert.Equal((byte)0, bytes[y * (1 + stride)]); // 不滤波
            bytes.AsSpan(y * (1 + stride) + 1, stride).CopyTo(rgba.AsSpan(y * stride));
        }
        return (width, height, rgba);
    }

    private static uint Crc32(ReadOnlySpan<byte> bytes)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in bytes)
        {
            crc ^= b;
            for (var k = 0; k < 8; k++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }
        return ~crc;
    }
}
