using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PrivateChat.Contracts.Remote;

namespace PrivateChat.Api.Tests;

public class RemoteFramesTests
{
    private static readonly JsonSerializerOptions WireJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static TheoryData<string, string> SharedVectors(string direction)
    {
        using var doc = JsonDocument.Parse(File.ReadAllBytes(VectorsPath()));
        var cases = new TheoryData<string, string>();
        foreach (var vector in doc.RootElement.GetProperty(direction).EnumerateArray())
            cases.Add(vector.GetProperty("name").GetString()!, vector.GetRawText());
        return cases;
    }

    // 构建时复制到输出目录的那份优先；没有时往上找源码树里的。
    private static string VectorsPath()
    {
        var copied = Path.Combine(AppContext.BaseDirectory, "protocol-vectors", "remote-frames.json");
        if (File.Exists(copied)) return copied;
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "tests", "protocol-vectors", "remote-frames.json");
            if (File.Exists(path)) return path;
        }
        throw new FileNotFoundException($"Missing protocol-vectors/remote-frames.json in or above {AppContext.BaseDirectory}");
    }

    [Theory]
    [MemberData(nameof(SharedVectors), "agentToController")]
    public void Agent_vector_encodes_and_decodes(string name, string json)
    {
        var vector = JsonNode.Parse(json)!;
        var frame = vector["frame"]!;
        var wire = Convert.FromHexString((string)vector["hex"]!);
        var encoded = EncodeAgent(frame);
        // 旧版未发送的扩展字段解码为零；新版编码器总是写出完整帧。
        if ((int?)vector["legacyLength"] is { } length)
        {
            Assert.All(encoded[length..], b => Assert.Equal((byte)0, b));
            encoded = encoded[..length];
        }
        Assert.Equal(wire, encoded);
        AssertFields(name, frame, JsonSerializer.SerializeToNode(ReadAgent(wire), WireJson)!);
    }

    [Theory]
    [MemberData(nameof(SharedVectors), "controllerToAgent")]
    public void Controller_vector_encodes_and_decodes(string name, string json)
    {
        var vector = JsonNode.Parse(json)!;
        var frame = vector["frame"]!;
        var wire = Convert.FromHexString((string)vector["hex"]!);
        var decoded = Assert.IsAssignableFrom<ControlFrame>(RemoteFrames.ParseControl(wire));
        var controlType = decoded.GetType();
        var fields = JsonSerializer.SerializeToNode(decoded, controlType, WireJson)!.AsObject();
        fields["type"] = JsonNamingPolicy.CamelCase.ConvertName(controlType.Name);
        // 网页发送修饰键字节；Agent 只保留扫描码和按下状态，因此要在线格式上校验修饰键。
        if (decoded is ControlFrame.Key)
        {
            Assert.Equal(5, wire.Length);
            Assert.Equal((byte)frame["modifiers"]!, wire[4]);
            frame.AsObject().Remove("modifiers");
        }
        AssertFields(name, frame, fields);

        var input = (ControlFrame)frame.Deserialize(controlType, WireJson)!;
        var expected = (string?)vector["agentReencodedHex"] is { } hex ? Convert.FromHexString(hex) : wire;
        Assert.Equal(expected, EncodeControl(input));
    }

    private static void AssertFields(string name, JsonNode expected, JsonNode actual) =>
        Assert.True(JsonNode.DeepEquals(expected, actual), $"{name}\nExpected {expected}\nActual {actual}");

    private static byte[] EncodeAgent(JsonNode f)
    {
        int Number(string key) => (int)f[key]!;
        uint Timestamp(string key) => (uint)f[key]!;
        byte[] Payload() => f["data"]!.AsArray().Select(b => (byte)b!).ToArray();
        RemoteDesktopFlags Flag(string key, RemoteDesktopFlags flag) => (bool)f[key]! ? flag : RemoteDesktopFlags.None;

        return (string?)f["type"] switch
        {
            "config" => RemoteFrames.VideoConfig(new((RemoteVideoCodec)Number("codec"), Number("width"), Number("height"),
                Number("fps"), Number("monitor"), (RemoteFeatures)Number("features"))),
            "video" => RemoteFrames.VideoFrame(Timestamp("timestamp"), (bool)f["key"]!, Payload()),
            "monitors" => RemoteFrames.Monitors(f["monitors"]!.AsArray().Select(m =>
                new MonitorInfo((int)m!["index"]!, (int)m["width"]!, (int)m["height"]!, (bool)m["primary"]!)).ToArray()),
            "clipboard" => RemoteFrames.Clipboard((string)f["text"]!),
            "stats" => RemoteFrames.Stats(new(Number("fps"), Number("kbps"), Number("cpu"), Number("rtt"),
                Number("target"), Number("max"), (int)((decimal)f["captureMs"]! * 10), (int)((decimal)f["encodeMs"]! * 10),
                (RemoteStatsFlags)Number("flags"))),
            "status" => RemoteFrames.Status((RemoteStatusCode)Number("code"), (string)f["message"]!),
            "audio" => RemoteFrames.Audio(Timestamp("timestamp"), (RemoteAudioCodec)Number("codec"), Number("channels"), Payload()),
            "ping" => RemoteFrames.Ping(Timestamp("sequence")),
            "transport" => RemoteFrames.Transport((RemoteTransportState)Number("state"), Number("generation"), (string)f["detail"]!),
            "desktop" => RemoteFrames.Desktop(new(Number("epoch"), (RemoteDesktopKind)Number("kind"),
                Flag("see", RemoteDesktopFlags.See) | Flag("operate", RemoteDesktopFlags.Operate) | Flag("sas", RemoteDesktopFlags.Sas)
                | Flag("fresh", RemoteDesktopFlags.Fresh) | Flag("uac", RemoteDesktopFlags.UacPrompt),
                (RemoteDesktopReason)Number("reason"), Timestamp("fromTimestamp"))),
            "cursorShape" => RemoteFrames.CursorShape(new(Timestamp("id"), Number("hotX"), Number("hotY"), Number("width"), Number("height"),
                f["png"]!.AsArray().Select(b => (byte)b!).ToArray())),
            "cursorPosition" => RemoteFrames.CursorPosition(new(Timestamp("id"), Number("x"), Number("y"), Number("frameWidth"), Number("frameHeight"),
                ((bool)f["visible"]! ? RemoteCursorFlags.Visible : RemoteCursorFlags.None) | ((bool)f["inVideo"]! ? RemoteCursorFlags.InVideo : RemoteCursorFlags.None))),
            _ => throw new InvalidDataException($"Unknown Agent frame: {f}"),
        };
    }

    // 大部分 Agent 帧只有网页负责解析。按小端线格式读出字段，与同一份金样本比较。
    private static object ReadAgent(byte[] wire)
    {
        using var reader = new BinaryReader(new MemoryStream(wire));
        byte U8() => reader.ReadByte();
        ushort U16() => reader.ReadUInt16();
        uint U32() => reader.ReadUInt32();
        byte[] Rest() => reader.ReadBytes((int)(reader.BaseStream.Length - reader.BaseStream.Position));
        int[] Payload() => Array.ConvertAll(Rest(), b => (int)b);
        string Text() => Encoding.UTF8.GetString(Rest());

        switch ((RemoteFrameType)U8())
        {
            case RemoteFrameType.VideoConfig:
                return new { type = "config", codec = U8(), width = U16(), height = U16(), fps = U8(), monitor = U8(),
                    features = wire.Length >= 9 ? U8() : 0 };
            case RemoteFrameType.VideoFrame:
                return new { type = "video", timestamp = U32(), key = reader.ReadBoolean(), data = Payload() };
            case RemoteFrameType.Monitors:
                var monitors = Enumerable.Range(0, U8()).Select(_ =>
                    new { index = U8(), width = U16(), height = U16(), primary = reader.ReadBoolean() }).ToArray();
                return new { type = "monitors", monitors };
            case RemoteFrameType.Clipboard:
                return new { type = "clipboard", text = Text() };
            case RemoteFrameType.Stats:
                return new { type = "stats", fps = U8(), kbps = U16(), cpu = U8(), rtt = U16(),
                    target = wire.Length >= 11 ? U16() : 0, max = wire.Length >= 11 ? U16() : 0,
                    captureMs = wire.Length >= 13 ? U16() / 10m : 0, encodeMs = wire.Length >= 15 ? U16() / 10m : 0,
                    flags = wire.Length >= 16 ? U8() : 0 };
            case RemoteFrameType.Status:
                return new { type = "status", code = U8(), message = Text() };
            case RemoteFrameType.Audio:
                return new { type = "audio", timestamp = U32(), codec = U8(), channels = U8(), data = Payload() };
            case RemoteFrameType.Ping:
                return new { type = "ping", sequence = U32() };
            case RemoteFrameType.Transport:
                return new { type = "transport", state = U8(), generation = U8(), detail = Text() };
            case RemoteFrameType.Desktop:
                var d = Assert.IsType<DesktopFrame>(RemoteFrames.ParseDesktop(wire));
                return new { type = "desktop", d.Epoch, d.Kind, see = d.Flags.HasFlag(RemoteDesktopFlags.See),
                    operate = d.Flags.HasFlag(RemoteDesktopFlags.Operate), sas = d.Flags.HasFlag(RemoteDesktopFlags.Sas),
                    fresh = d.Flags.HasFlag(RemoteDesktopFlags.Fresh), uac = d.Flags.HasFlag(RemoteDesktopFlags.UacPrompt),
                    d.Reason, d.FromTimestamp };
            case RemoteFrameType.Cursor when wire[1] == (byte)RemoteCursorKind.Shape:
                var s = Assert.IsType<CursorShapeFrame>(RemoteFrames.ParseCursorShape(wire));
                return new { type = "cursorShape", id = s.Id, hotX = s.HotX, hotY = s.HotY, width = s.Width, height = s.Height,
                    png = Array.ConvertAll(s.Png, b => (int)b) };
            case RemoteFrameType.Cursor:
                var p = Assert.IsType<CursorPositionFrame>(RemoteFrames.ParseCursorPosition(wire));
                return new { type = "cursorPosition", id = p.Id, x = p.X, y = p.Y, frameWidth = p.FrameWidth, frameHeight = p.FrameHeight,
                    visible = p.Flags.HasFlag(RemoteCursorFlags.Visible), inVideo = p.Flags.HasFlag(RemoteCursorFlags.InVideo) };
            default: throw new InvalidDataException($"Unknown Agent opcode {wire[0]:X2}");
        }
    }

    // 只有浏览器发送的几种控制命令在 RemoteFrames 里没有编码器。
    private static byte[] EncodeControl(ControlFrame frame) => frame switch
    {
        ControlFrame.MouseMove f => RemoteFrames.MouseMove(f.X, f.Y),
        ControlFrame.MouseButton f => [(byte)RemoteFrameType.MouseButton, (byte)f.Button, Convert.ToByte(f.Down)],
        ControlFrame.Wheel f => WheelBytes(f),
        ControlFrame.Key f => RemoteFrames.Key(f.ScanCode, f.Down),
        ControlFrame.SelectMonitor f => [(byte)RemoteFrameType.SelectMonitor, (byte)f.Index],
        ControlFrame.SetQuality f => [(byte)RemoteFrameType.SetQuality, (byte)f.Preset],
        ControlFrame.RequestKeyFrame => [(byte)RemoteFrameType.RequestKeyFrame],
        ControlFrame.SpecialKey f => [(byte)RemoteFrameType.SpecialKey, (byte)f.Id],
        ControlFrame.Text f => [(byte)RemoteFrameType.Text, .. Encoding.UTF8.GetBytes(f.Value)],
        ControlFrame.Clipboard f => RemoteFrames.Clipboard(f.Value),
        ControlFrame.FrameAck f => RemoteFrames.FrameAck(f.TimestampMs),
        ControlFrame.ReleaseAll => [(byte)RemoteFrameType.ReleaseAll],
        ControlFrame.SetAudio f => RemoteFrames.SetAudio(f.On),
        ControlFrame.Pong f => RemoteFrames.Pong(f.Sequence),
        ControlFrame.SetTransport f => RemoteFrames.SetTransport(f.Transport),
        ControlFrame.ReceiverReport f => RemoteFrames.ReceiverReport(f.LossPermille, f.ReceivedKbps, f.JitterBufferMs, f.Fps, f.RttMs),
        ControlFrame.MaxFps f => RemoteFrames.MaxFps(f.Fps),
        ControlFrame.SetVideo f => RemoteFrames.SetVideo(f.Mode, f.MaxWidth, f.MaxHeight, f.Fps, f.MaxKbps),
        ControlFrame.ViewerHello f => RemoteFrames.ViewerHello(f.Features),
        ControlFrame.DesktopSeen f => RemoteFrames.DesktopSeen(f.Epoch),
        _ => throw new InvalidDataException($"Unknown control frame: {frame}"),
    };

    private static byte[] WheelBytes(ControlFrame.Wheel f)
    {
        var bytes = new byte[5];
        bytes[0] = (byte)RemoteFrameType.Wheel;
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(1), f.Dx);
        BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(3), f.Dy);
        return bytes;
    }

    // 起始码有三字节、四字节两种；SPS(7) PPS(8) IDR(5)
    private static readonly byte[] KeyFrame =
    [
        0, 0, 0, 1, 0x67, 0x4D, 0x40, 0x1F, 0xAA,
        0, 0, 0, 1, 0x68, 0xEE, 0x3C, 0x80,
        0, 0, 1, 0x65, 0x88, 0x84, 0x00, 0x10,
    ];

    [Fact]
    public void Splits_annex_b_into_nal_units_with_either_start_code()
    {
        var units = H264.Split(KeyFrame);
        Assert.Equal([7, 8, 5], units.Select(u => u.Type(KeyFrame)));
        // 四字节起始码前的 0 不算进上一个 NAL；NAL 内部的 0 保留
        Assert.Equal(5, units[0].Length);
        Assert.Equal(0x10, KeyFrame[units[2].Offset + units[2].Length - 1]);
        Assert.True(H264.IsKeyFrame(KeyFrame));
        Assert.Equal("avc1.4D401F", H264.CodecString(KeyFrame));
        Assert.Equal(KeyFrame[..17], H264.ParameterSets(KeyFrame));
        Assert.False(H264.IsKeyFrame([0, 0, 1, 0x41, 0x9A]));
        Assert.Null(H264.ParameterSets([0, 0, 1, 0x41, 0x9A]));
    }

    [Fact]
    public void Control_frames_round_trip_and_garbage_is_ignored()
    {
        var move = Assert.IsType<ControlFrame.MouseMove>(RemoteFrames.ParseControl(RemoteFrames.MouseMove(0.25f, 1f)));
        Assert.Equal((0.25f, 1f), (move.X, move.Y));
        var key = Assert.IsType<ControlFrame.Key>(RemoteFrames.ParseControl(RemoteFrames.Key(0xE04B, true)));
        Assert.Equal((0xE04B, true), (key.ScanCode, key.Down));
        Assert.Equal(1234u, Assert.IsType<ControlFrame.FrameAck>(RemoteFrames.ParseControl(RemoteFrames.FrameAck(1234))).TimestampMs);
        Assert.Equal("你好", Assert.IsType<ControlFrame.Clipboard>(RemoteFrames.ParseControl(RemoteFrames.Clipboard("你好"))).Value);
        Assert.IsType<ControlFrame.RequestKeyFrame>(RemoteFrames.ParseControl([(byte)RemoteFrameType.RequestKeyFrame]));
        Assert.True(Assert.IsType<ControlFrame.SetAudio>(RemoteFrames.ParseControl(RemoteFrames.SetAudio(true))).On);
        Assert.False(Assert.IsType<ControlFrame.SetAudio>(RemoteFrames.ParseControl(RemoteFrames.SetAudio(false))).On);
        Assert.Equal(0x01020304u, Assert.IsType<ControlFrame.Pong>(RemoteFrames.ParseControl(RemoteFrames.Pong(0x01020304))).Sequence);
        Assert.Equal([0x1C, 4, 3, 2, 1], RemoteFrames.Pong(0x01020304));

        Assert.Null(RemoteFrames.ParseControl([]));
        Assert.Null(RemoteFrames.ParseControl([(byte)RemoteFrameType.MouseMove, 1, 2])); // 太短
        Assert.Null(RemoteFrames.ParseControl([(byte)RemoteFrameType.MouseButton, 9, 1])); // 没有这个键
        Assert.Null(RemoteFrames.ParseControl([(byte)RemoteFrameType.SpecialKey, 99]));
        Assert.Null(RemoteFrames.ParseControl([(byte)RemoteFrameType.VideoFrame, 0, 0, 0, 0, 1])); // 方向不对
        Assert.Null(RemoteFrames.ParseControl([(byte)RemoteFrameType.Pong, 1, 2])); // 太短
        Assert.Null(RemoteFrames.ParseControl(RemoteFrames.Ping(1))); // 探测包是被控端发的
    }

    [Fact]
    public void Agent_frames_have_the_documented_layout()
    {
        // 最后一个字节：支持的可选功能（0.7.0 加的；老网页只读前 8 个字节）
        Assert.Equal([0x01, 1, 0x80, 0x07, 0x38, 0x04, 20, 1, 0], RemoteFrames.VideoConfig(new VideoConfigFrame(RemoteVideoCodec.H264, 1920, 1080, 20, 1)));
        Assert.Equal(3, RemoteFrames.VideoConfig(new VideoConfigFrame(RemoteVideoCodec.H264, 1920, 1080, 20, 1, RemoteFeatures.Audio | RemoteFeatures.AdaptiveBitrate))[8]);
        // 位 3：认得 SetVideo（0.8.6 起）
        Assert.Equal(11, RemoteFrames.VideoConfig(new VideoConfigFrame(RemoteVideoCodec.H264, 1920, 1080, 30, 1, RemoteFeatures.Audio | RemoteFeatures.AdaptiveBitrate | RemoteFeatures.VideoSettings))[8]);
        var frame = RemoteFrames.VideoFrame(0x01020304, true, [9, 9]);
        Assert.Equal([0x02, 4, 3, 2, 1, 1, 9, 9], frame);
        Assert.Equal([0x04, 1, 0, 0x00, 0x05, 0xD0, 0x02, 1], RemoteFrames.Monitors([new MonitorInfo(0, 1280, 720, true)]));
        // 第 7–10 字节：目标码率、档位上限（0.7.0 加的）；再后面 5 个：每帧采集、编码用时（0.1 ms）和标志（0.8.6 加的，老网页只读前 11 个）
        Assert.Equal([0x06, 20, 0xE8, 0x03, 100, 85, 0, 0x58, 0x02, 0xC4, 0x09, 0, 0, 0, 0, 0], RemoteFrames.Stats(new StatsFrame(20, 1000, 140, 85, 600, 2500)));
        Assert.Equal([0x06, 20, 0xE8, 0x03, 100, 85, 0, 0x58, 0x02, 0x40, 0x1F, 0x7B, 0, 0xC8, 0x01, 6],
            RemoteFrames.Stats(new StatsFrame(20, 1000, 140, 85, 600, 8000, 123, 456, RemoteStatsFlags.LoweredForCpu | RemoteStatsFlags.CpuBound)));
        // 超出范围的数夹住，不回绕
        Assert.Equal([0, 0, 0xFF, 0xFF], RemoteFrames.Stats(new StatsFrame(0, 0, 0, 0, CaptureMs10: -5, EncodeMs10: 70_000))[11..15]);
        Assert.Equal([0x08, 4, 3, 2, 1, 1, 2, 7, 7], RemoteFrames.Audio(0x01020304, RemoteAudioCodec.Opus, 2, [7, 7]));
        Assert.Equal([0x09, 0x2A, 0, 0, 0], RemoteFrames.Ping(42));
        Assert.Equal([0x07, 1, (byte)'x'], RemoteFrames.Status(RemoteStatusCode.SecureDesktop, "x"));
        // 剪贴板超长：截断在字符边界上
        var huge = RemoteFrames.Clipboard(new string('好', RemoteFrames.MaxTextBytes));
        Assert.True(huge.Length - 1 <= RemoteFrames.MaxTextBytes);
        Assert.Equal(0, (huge.Length - 1) % 3);
    }

    [Fact]
    public void Only_input_frames_are_blocked_in_view_mode()
    {
        Assert.True(RemoteFrames.IsInput(RemoteFrameType.Key));
        Assert.True(RemoteFrames.IsInput(RemoteFrameType.Clipboard));
        Assert.True(RemoteFrames.IsInput(RemoteFrameType.Text));
        Assert.False(RemoteFrames.IsInput(RemoteFrameType.RequestKeyFrame));
        Assert.False(RemoteFrames.IsInput(RemoteFrameType.SetQuality));
        Assert.False(RemoteFrames.IsInput(RemoteFrameType.FrameAck));
        Assert.False(RemoteFrames.IsInput(RemoteFrameType.SelectMonitor));
        // 只看模式下也可以听声音、也要回探测包
        Assert.False(RemoteFrames.IsInput(RemoteFrameType.SetAudio));
        Assert.False(RemoteFrames.IsInput(RemoteFrameType.Pong));
        // 只看模式下也可以换线路、也要报接收情况
        Assert.False(RemoteFrames.IsInput(RemoteFrameType.SetTransport));
        Assert.False(RemoteFrames.IsInput(RemoteFrameType.ReceiverReport));
        // 只看模式下控制端也会跟不上
        Assert.False(RemoteFrames.IsInput(RemoteFrameType.MaxFps));
        // 只看模式下也可以换画质（中继只按 IsInput 过滤，照样转给被控端）
        Assert.False(RemoteFrames.IsInput(RemoteFrameType.SetVideo));
    }

    [Fact]
    public void SetVideo_carries_the_quality_menu()
    {
        // 档位、最大宽高（u16）、帧率（u8）、码率上限（u16 kbps）
        var bytes = RemoteFrames.SetVideo(RemoteVideoMode.Custom, 1280, 800, 15, 2000);
        Assert.Equal([0x20, 4, 0x00, 0x05, 0x20, 0x03, 15, 0xD0, 0x07], bytes);
        Assert.Equal(new ControlFrame.SetVideo(RemoteVideoMode.Custom, 1280, 800, 15, 2000), RemoteFrames.ParseControl(bytes));
        // 原始分辨率是 0×0，帧率、码率 0 = 这一档默认的（被控端再按档位补上）
        Assert.Equal(new ControlFrame.SetVideo(RemoteVideoMode.Original, 0, 0, 0, 0), RemoteFrames.ParseControl(RemoteFrames.SetVideo(RemoteVideoMode.Original, 0, 0, 0, 0)));
        Assert.Equal(new ControlFrame.SetVideo(RemoteVideoMode.Auto, 1920, 1200, 30, 8000), RemoteFrames.ParseControl([0x20, 0, 0x80, 0x07, 0xB0, 0x04, 30, 0x40, 0x1F]));
        // 超出范围的数夹住，不回绕
        Assert.Equal(new ControlFrame.SetVideo(RemoteVideoMode.Clear, 65535, 0, 255, 65535), RemoteFrames.ParseControl(RemoteFrames.SetVideo(RemoteVideoMode.Clear, 99_999, -1, 999, 99_999)));

        Assert.Null(RemoteFrames.ParseControl([0x20, 5, 0x00, 0x05, 0x20, 0x03, 15, 0xD0, 0x07])); // 没有这一档
        Assert.Null(RemoteFrames.ParseControl(bytes.AsSpan(0, 8))); // 太短
        Assert.Null(RemoteFrames.ParseControl([0x20]));
    }

    [Fact]
    public void MaxFps_tells_the_agent_how_many_frames_per_second_the_controller_can_take()
    {
        Assert.Equal([0x1F, 21], RemoteFrames.MaxFps(21));
        Assert.Equal(new ControlFrame.MaxFps(21), RemoteFrames.ParseControl(RemoteFrames.MaxFps(21)));
        // 0 是"不限了"
        Assert.Equal(new ControlFrame.MaxFps(0), RemoteFrames.ParseControl(RemoteFrames.MaxFps(0)));
        // 超出范围的数夹住，不回绕
        Assert.Equal([0x1F, 255], RemoteFrames.MaxFps(999));
        Assert.Equal([0x1F, 0], RemoteFrames.MaxFps(-3));
        Assert.Null(RemoteFrames.ParseControl([(byte)RemoteFrameType.MaxFps])); // 太短
    }

    [Fact]
    public void Transport_frames_have_the_documented_layout()
    {
        // 被控端 → 控制端：状态、第几次发布、说明
        Assert.Equal([0x0A, 1, 3], RemoteFrames.Transport(RemoteTransportState.Realtime, 3));
        Assert.Equal([0x0A, 2, 0, (byte)'x'], RemoteFrames.Transport(RemoteTransportState.RealtimeFailed, 0, "x"));
        Assert.Equal(7, RemoteFrames.Transport(RemoteTransportState.Realtime, 263)[2]); // 只有一个字节，转一圈回来

        // 控制端 → 被控端
        Assert.Equal([0x1D, 1], RemoteFrames.SetTransport(RemoteTransport.Realtime));
        Assert.Equal(RemoteTransport.Realtime, Assert.IsType<ControlFrame.SetTransport>(RemoteFrames.ParseControl(RemoteFrames.SetTransport(RemoteTransport.Realtime))).Transport);
        Assert.Equal(RemoteTransport.Relay, Assert.IsType<ControlFrame.SetTransport>(RemoteFrames.ParseControl(RemoteFrames.SetTransport(RemoteTransport.Relay))).Transport);
        Assert.Null(RemoteFrames.ParseControl([(byte)RemoteFrameType.SetTransport])); // 太短
        Assert.Null(RemoteFrames.ParseControl([(byte)RemoteFrameType.SetTransport, 9])); // 没有这条线路

        var bytes = RemoteFrames.ReceiverReport(25, 1800, 40, 17, 12);
        Assert.Equal([0x1E, 25, 0, 0x08, 0x07, 40, 0, 17, 12, 0], bytes);
        Assert.Equal(new ControlFrame.ReceiverReport(25, 1800, 40, 17, 12), RemoteFrames.ParseControl(bytes));
        // 超出范围的数夹住，不回绕
        Assert.Equal(new ControlFrame.ReceiverReport(1000, 65535, 65535, 255, 65535), RemoteFrames.ParseControl(RemoteFrames.ReceiverReport(5000, 99999, 99999, 999, 99999)));
        Assert.Null(RemoteFrames.ParseControl(bytes.AsSpan(0, 9))); // 太短
        Assert.Null(RemoteFrames.ParseControl(RemoteFrames.Transport(RemoteTransportState.Realtime, 1))); // 这是被控端发的
    }

    [Fact]
    public void Desktop_frames_have_the_documented_layout()
    {
        // 被控端 → 控制端：段号（u16）、界面、标志（1 能看、2 能操作、4 能按 Ctrl+Alt+Del、8 有新画面了）、原因、新画面的时间戳（u32），都是小端
        var frame = new DesktopFrame(0x1234, RemoteDesktopKind.SecurePrompt, RemoteDesktopFlags.See | RemoteDesktopFlags.Fresh, RemoteDesktopReason.NotYet, 0x01020304);
        var bytes = RemoteFrames.Desktop(frame);
        Assert.Equal([0x0B, 0x34, 0x12, 1, 9, 1, 4, 3, 2, 1], bytes);
        Assert.Equal(frame, RemoteFrames.ParseDesktop(bytes));
        // 段号只有 16 位
        Assert.Equal(0xFFFF, RemoteFrames.ParseDesktop(RemoteFrames.Desktop(frame with { Epoch = 0xFFFF }))!.Epoch);
        Assert.Equal(1, RemoteFrames.ParseDesktop(RemoteFrames.Desktop(frame with { Epoch = 0x10001 }))!.Epoch);
        // 以后加的界面、原因原样带过去（网页不认识的用默认的提示）
        Assert.Equal((RemoteDesktopKind)9, RemoteFrames.ParseDesktop(RemoteFrames.Desktop(frame with { Kind = (RemoteDesktopKind)9 }))!.Kind);
        Assert.Null(RemoteFrames.ParseDesktop(bytes.AsSpan(0, 9))); // 太短
        // 方向不对：被控端不收它
        Assert.Null(RemoteFrames.ParseControl(bytes));
        Assert.False(RemoteFrames.IsInput(RemoteFrameType.Desktop));
    }

    [Fact]
    public void Viewer_hello_and_desktop_seen_are_parsed_and_are_not_input()
    {
        Assert.Equal([0x21, 1], RemoteFrames.ViewerHello(RemoteViewerFeatures.FollowsDesktop));
        Assert.Equal([0x21, 3], RemoteFrames.ViewerHello(RemoteViewerFeatures.FollowsDesktop | RemoteViewerFeatures.AcksDesktop)); // 和网页的一致
        Assert.Equal(new ControlFrame.ViewerHello(RemoteViewerFeatures.FollowsDesktop), RemoteFrames.ParseControl(RemoteFrames.ViewerHello(RemoteViewerFeatures.FollowsDesktop)));
        // 以后加的位原样留着（被控端只看认识的）
        Assert.Equal(new ControlFrame.ViewerHello((RemoteViewerFeatures)0x81), RemoteFrames.ParseControl([0x21, 0x81]));
        Assert.Null(RemoteFrames.ParseControl([0x21]));

        Assert.Equal([0x22, 0xCD, 0xAB], RemoteFrames.DesktopSeen(0xABCD));
        Assert.Equal(new ControlFrame.DesktopSeen(0xABCD), RemoteFrames.ParseControl(RemoteFrames.DesktopSeen(0xABCD)));
        Assert.Null(RemoteFrames.ParseControl([0x22, 1]));

        // 只看模式下中继照样转（不是键鼠）
        Assert.False(RemoteFrames.IsInput(RemoteFrameType.ViewerHello));
        Assert.False(RemoteFrames.IsInput(RemoteFrameType.DesktopSeen));
    }
}
