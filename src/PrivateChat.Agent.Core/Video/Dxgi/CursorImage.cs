using System.Buffers.Binary;
using System.IO.Compression;

namespace PrivateChat.Agent.Video;

/// <summary>
/// 发给控制端的指针图（本地画指针，Cursor 形状帧）：<see cref="CursorShape"/> 转成 RGBA（非预乘）再编成 PNG，浏览器拿它当 CSS cursor。
/// - 混合的像素原样（颜色 + 不透明度）；不画的像素全透明；
/// - 和屏幕异或的像素（单色光标的反色部分、带掩码彩色光标 A = 0xFF 的部分，典型的是文字输入的 I 形光标）浏览器画不出来：
///   换成不透明的黑色，再在它四周（8 邻域里本来透明的像素）描一圈白边，放在什么底色上都看得见；
/// - 超过 <see cref="MaxSize"/> 的按比例缩小（预乘后按面积平均），热点跟着缩（浏览器的 CSS cursor 最大 128×128）。
/// Id 是缩好以后的宽高、热点和像素的 FNV-1a（不会是 0）：同一个形状总是同一个数，两边都按它缓存。纯计算（单元测试里也编进来）。
/// </summary>
public sealed class CursorImage
{
    public const int MaxSize = 128;

    private CursorImage(uint id, int width, int height, int hotX, int hotY, byte[] rgba, byte[] png)
    {
        Id = id;
        Width = width;
        Height = height;
        HotX = hotX;
        HotY = hotY;
        Rgba = rgba;
        Png = png;
    }

    public uint Id { get; }
    public int Width { get; }
    public int Height { get; }
    public int HotX { get; }
    public int HotY { get; }
    /// <summary>每像素 R、G、B、A（非预乘），按行排。</summary>
    public byte[] Rgba { get; }
    public byte[] Png { get; }

    public static CursorImage From(CursorShape shape, int maxSize = MaxSize)
    {
        var (width, height) = (shape.Width, shape.Height);
        var rgba = ToRgba(shape);
        var (hotX, hotY) = (Math.Clamp(shape.HotX, 0, width - 1), Math.Clamp(shape.HotY, 0, height - 1));
        if (width > maxSize || height > maxSize)
        {
            var scale = (double)maxSize / Math.Max(width, height);
            var w = Math.Clamp((int)Math.Round(width * scale), 1, maxSize);
            var h = Math.Clamp((int)Math.Round(height * scale), 1, maxSize);
            rgba = Downscale(rgba, width, height, w, h);
            hotX = Math.Clamp((int)Math.Round(hotX * (double)w / width), 0, w - 1);
            hotY = Math.Clamp((int)Math.Round(hotY * (double)h / height), 0, h - 1);
            (width, height) = (w, h);
        }
        return new CursorImage(Hash(width, height, hotX, hotY, rgba), width, height, hotX, hotY, rgba, PngEncoder.Rgba(width, height, rgba));
    }

    /// <summary>每个像素按画法转成 RGBA；异或的换成黑色，四周透明的像素描白边。</summary>
    internal static byte[] ToRgba(CursorShape shape)
    {
        var (width, height) = (shape.Width, shape.Height);
        var rgba = new byte[width * height * 4];
        var anyXor = false;
        for (var i = 0; i < width * height; i++)
        {
            var p = shape.Pixels[i];
            var o = i * 4;
            switch (shape.Ops[i])
            {
                case CursorShape.Blend:
                    (rgba[o], rgba[o + 1], rgba[o + 2], rgba[o + 3]) = ((byte)(p >> 16), (byte)(p >> 8), (byte)p, (byte)(p >> 24));
                    break;
                case CursorShape.Xor:
                    rgba[o + 3] = 255; // 黑色
                    anyXor = true;
                    break;
            }
        }
        if (!anyXor) return rgba;
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var i = y * width + x;
                if (shape.Ops[i] != CursorShape.None) continue;
                var outline = false;
                for (var dy = -1; dy <= 1 && !outline; dy++)
                    for (var dx = -1; dx <= 1 && !outline; dx++)
                    {
                        var (nx, ny) = (x + dx, y + dy);
                        outline = nx >= 0 && ny >= 0 && nx < width && ny < height && shape.Ops[ny * width + nx] == CursorShape.Xor;
                    }
                if (outline) rgba.AsSpan(i * 4, 4).Fill(255);
            }
        return rgba;
    }

    /// <summary>按面积平均缩小（先预乘，免得透明像素的颜色渗进来）。</summary>
    private static byte[] Downscale(byte[] rgba, int width, int height, int w, int h)
    {
        var result = new byte[w * h * 4];
        for (var y = 0; y < h; y++)
        {
            var y0 = y * height / h;
            var y1 = Math.Max(y0 + 1, (y + 1) * height / h);
            for (var x = 0; x < w; x++)
            {
                var x0 = x * width / w;
                var x1 = Math.Max(x0 + 1, (x + 1) * width / w);
                long r = 0, g = 0, b = 0, a = 0;
                for (var sy = y0; sy < y1; sy++)
                    for (var sx = x0; sx < x1; sx++)
                    {
                        var o = (sy * width + sx) * 4;
                        int alpha = rgba[o + 3];
                        r += rgba[o] * alpha;
                        g += rgba[o + 1] * alpha;
                        b += rgba[o + 2] * alpha;
                        a += alpha;
                    }
                var count = (y1 - y0) * (x1 - x0);
                var d = (y * w + x) * 4;
                if (a > 0)
                {
                    result[d] = (byte)((r + a / 2) / a);
                    result[d + 1] = (byte)((g + a / 2) / a);
                    result[d + 2] = (byte)((b + a / 2) / a);
                }
                result[d + 3] = (byte)((a + count / 2) / count);
            }
        }
        return result;
    }

    private static uint Hash(int width, int height, int hotX, int hotY, ReadOnlySpan<byte> rgba)
    {
        var hash = 2166136261u;
        Span<byte> head = stackalloc byte[8];
        BinaryPrimitives.WriteUInt16LittleEndian(head, (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(head[2..], (ushort)height);
        BinaryPrimitives.WriteUInt16LittleEndian(head[4..], (ushort)hotX);
        BinaryPrimitives.WriteUInt16LittleEndian(head[6..], (ushort)hotY);
        foreach (var b in head) hash = (hash ^ b) * 16777619u;
        foreach (var b in rgba) hash = (hash ^ b) * 16777619u;
        return hash == 0 ? 1 : hash;
    }
}

/// <summary>最小的 PNG 编码：8 位 RGBA、不隔行、每行不滤波（指针只有几十像素，够小了），zlib 压缩。</summary>
internal static class PngEncoder
{
    private static readonly uint[] CrcTable = BuildCrcTable();

    public static byte[] Rgba(int width, int height, ReadOnlySpan<byte> rgba)
    {
        using var output = new MemoryStream();
        output.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]);
        Span<byte> header = stackalloc byte[13];
        header.Clear(); // 压缩方式、滤波方式、隔行都是 0
        BinaryPrimitives.WriteUInt32BigEndian(header, (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(header[4..], (uint)height);
        header[8] = 8;  // 每通道 8 位
        header[9] = 6;  // RGBA
        Chunk(output, "IHDR", header);
        using (var raw = new MemoryStream())
        {
            using (var zlib = new ZLibStream(raw, CompressionLevel.Optimal, leaveOpen: true))
            {
                var stride = width * 4;
                for (var y = 0; y < height; y++)
                {
                    zlib.WriteByte(0); // 不滤波
                    zlib.Write(rgba.Slice(y * stride, stride));
                }
            }
            Chunk(output, "IDAT", raw.GetBuffer().AsSpan(0, (int)raw.Length));
        }
        Chunk(output, "IEND", []);
        return output.ToArray();
    }

    private static void Chunk(Stream output, string type, ReadOnlySpan<byte> data)
    {
        Span<byte> word = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(word, (uint)data.Length);
        output.Write(word);
        Span<byte> name = stackalloc byte[4];
        for (var i = 0; i < 4; i++) name[i] = (byte)type[i];
        output.Write(name);
        output.Write(data);
        var crc = Update(Update(0xFFFFFFFFu, name), data) ^ 0xFFFFFFFFu;
        BinaryPrimitives.WriteUInt32BigEndian(word, crc);
        output.Write(word);
    }

    internal static uint Crc(ReadOnlySpan<byte> bytes) => Update(0xFFFFFFFFu, bytes) ^ 0xFFFFFFFFu;

    private static uint Update(uint crc, ReadOnlySpan<byte> bytes)
    {
        foreach (var b in bytes) crc = CrcTable[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc;
    }

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (var n = 0u; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }
}
