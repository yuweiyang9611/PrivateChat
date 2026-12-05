/// <reference types="node" />
import { Buffer } from 'node:buffer'
import { readFileSync } from 'node:fs'
import { resolve } from 'node:path'
import { describe, expect, it } from 'vitest'
import {
  codecFromAnnexB, CursorFlags, CursorKind, CUSTOM_DEFAULT, CUSTOM_FPS, CUSTOM_KBPS, CUSTOM_RESOLUTIONS, denormalizePoint, DesktopKind, desktopKindName, DesktopReason, desktopReasonName, encode, Features, FrameType,
  legacyQualityOf, MAX_TEXT_BYTES, modifiersOf, normalizePoint, normalizeVideoSettings, parseAgentFrame, Quality, scanCodeOf, SpecialKey, StatsFlags, Transport, TransportState,
  utf8Length, VIDEO_MODE_KEYS, VIDEO_PRESETS, VideoMode, ViewerFeatures, WheelAccumulator,
} from './protocol'
import type { AgentFrame, QualityPreset, SpecialKeyId, TransportKind, VideoModeId } from './protocol'

const buf = (bytes: number[]) => new Uint8Array(bytes).buffer

type JsonFrame<T> = { [K in keyof T]: T[K] extends Uint8Array ? number[] : T[K] }
interface Vector<T> { name: string; hex: string; frame: T; legacyLength?: number }
const vectors: {
  agentToController: Vector<JsonFrame<AgentFrame>>[]
  controllerToAgent: Vector<ReturnType<typeof readControl>>[]
} = JSON.parse(readFileSync(resolve(__dirname, '../../../../tests/protocol-vectors/remote-frames.json'), 'utf8'))

// 网页实际只收 Agent 帧。用线格式写出另一端会发的字节，连同旧版短帧一起校验。
function agentBytes(f: JsonFrame<AgentFrame>): number[] {
  const u16 = (n: number) => [n & 255, (n >>> 8) & 255]
  const u32 = (n: number) => [...u16(n), ...u16(n >>> 16)]
  const utf8 = (s: string) => new TextEncoder().encode(s)
  switch (f.type) {
    case 'config': return [FrameType.VideoConfig, f.codec, ...u16(f.width), ...u16(f.height), f.fps, f.monitor, f.features]
    case 'video': return [FrameType.VideoFrame, ...u32(f.timestamp), Number(f.key), ...f.data]
    case 'monitors': return [FrameType.Monitors, f.monitors.length,
      ...f.monitors.flatMap(m => [m.index, ...u16(m.width), ...u16(m.height), Number(m.primary)])]
    case 'clipboard': return [FrameType.Clipboard, ...utf8(f.text)]
    case 'stats': return [FrameType.Stats, f.fps, ...u16(f.kbps), f.cpu, ...u16(f.rtt), ...u16(f.target), ...u16(f.max),
      ...u16(Math.round(f.captureMs * 10)), ...u16(Math.round(f.encodeMs * 10)), f.flags]
    case 'status': return [FrameType.Status, f.code, ...utf8(f.message)]
    case 'audio': return [FrameType.Audio, ...u32(f.timestamp), f.codec, f.channels, ...f.data]
    case 'ping': return [FrameType.Ping, ...u32(f.sequence)]
    case 'transport': return [FrameType.Transport, f.state, f.generation, ...utf8(f.detail)]
    case 'desktop': {
      const flags = Number(f.see) | Number(f.operate) << 1 | Number(f.sas) << 2 | Number(f.fresh) << 3 | Number(!!f.uac) << 4
      return [FrameType.Desktop, ...u16(f.epoch), f.kind, flags, f.reason, ...u32(f.fromTimestamp)]
    }
    case 'cursorShape': return [FrameType.Cursor, 1, ...u32(f.id), ...u16(f.hotX), ...u16(f.hotY), ...u16(f.width), ...u16(f.height), ...f.png]
    case 'cursorPosition': return [FrameType.Cursor, 2, ...u32(f.id), ...u16(f.x & 0xffff), ...u16(f.y & 0xffff), ...u16(f.frameWidth),
      ...u16(f.frameHeight), Number(f.visible) | Number(f.inVideo) << 1]
  }
}

// 控制帧的线上接收端是 C#。从金样本读取每个字段，独立于网页发送用的 encode。
function readControl(b: Buffer) {
  switch (b[0]) {
    case FrameType.MouseMove: return { type: 'mouseMove', x: b.readFloatLE(1), y: b.readFloatLE(5) } as const
    case FrameType.MouseButton: return { type: 'mouseButton', button: b[1]!, down: b[2] !== 0 } as const
    case FrameType.Wheel: return { type: 'wheel', dx: b.readInt16LE(1), dy: b.readInt16LE(3) } as const
    case FrameType.Key: return { type: 'key', scanCode: b.readUInt16LE(1), down: b[3] !== 0, modifiers: b.readUInt8(4) } as const
    case FrameType.SelectMonitor: return { type: 'selectMonitor', index: b[1]! } as const
    case FrameType.SetQuality: return { type: 'setQuality', preset: b[1] as QualityPreset } as const
    case FrameType.RequestKeyFrame: return { type: 'requestKeyFrame' } as const
    case FrameType.SpecialKey: return { type: 'specialKey', id: b[1] as SpecialKeyId } as const
    case FrameType.Text: return { type: 'text', value: b.toString('utf8', 1) } as const
    case FrameType.Clipboard: return { type: 'clipboard', value: b.toString('utf8', 1) } as const
    case FrameType.FrameAck: return { type: 'frameAck', timestampMs: b.readUInt32LE(1) } as const
    case FrameType.ReleaseAll: return { type: 'releaseAll' } as const
    case FrameType.SetAudio: return { type: 'setAudio', on: b[1] !== 0 } as const
    case FrameType.Pong: return { type: 'pong', sequence: b.readUInt32LE(1) } as const
    case FrameType.SetTransport: return { type: 'setTransport', transport: b[1] as TransportKind } as const
    case FrameType.ReceiverReport: return {
      type: 'receiverReport', lossPermille: b.readUInt16LE(1), receivedKbps: b.readUInt16LE(3),
      jitterBufferMs: b.readUInt16LE(5), fps: b[7]!, rttMs: b.readUInt16LE(8),
    } as const
    case FrameType.MaxFps: return { type: 'maxFps', fps: b[1]! } as const
    case FrameType.SetVideo: return {
      type: 'setVideo', mode: b[1] as VideoModeId, maxWidth: b.readUInt16LE(2),
      maxHeight: b.readUInt16LE(4), fps: b[6]!, maxKbps: b.readUInt16LE(7),
    } as const
    case FrameType.ViewerHello: return { type: 'viewerHello', features: b[1]! } as const
    case FrameType.DesktopSeen: return { type: 'desktopSeen', epoch: b.readUInt16LE(1) } as const
    default: throw new Error(`Unknown control frame opcode ${b[0]}`)
  }
}

function sendControl(f: ReturnType<typeof readControl>) {
  switch (f.type) {
    case 'mouseMove': return encode.mouseMove(f.x, f.y)
    case 'mouseButton': return encode.mouseButton(f.button, f.down)
    case 'wheel': return encode.wheel(f.dx, f.dy)
    case 'key': return encode.key(f.scanCode, f.down, f.modifiers)
    case 'selectMonitor': return encode.selectMonitor(f.index)
    case 'setQuality': return encode.setQuality(f.preset)
    case 'requestKeyFrame': return encode.requestKeyFrame()
    case 'specialKey': return encode.specialKey(f.id)
    case 'text': return encode.text(f.value)
    case 'clipboard': return encode.clipboard(f.value)
    case 'frameAck': return encode.frameAck(f.timestampMs)
    case 'releaseAll': return encode.releaseAll()
    case 'setAudio': return encode.setAudio(f.on)
    case 'pong': return encode.pong(f.sequence)
    case 'setTransport': return encode.setTransport(f.transport)
    case 'receiverReport': return encode.receiverReport(f)
    case 'maxFps': return encode.maxFps(f.fps)
    case 'setVideo': return encode.setVideo(f)
    case 'viewerHello': return encode.viewerHello(f.features)
    case 'desktopSeen': return encode.desktopSeen(f.epoch)
  }
}

describe('共享二进制协议向量', () => {
  it.each(vectors.agentToController)('Agent → 控制端 / $name', ({ hex, frame, legacyLength }) => {
    const encoded = agentBytes(frame)
    expect(Buffer.from(encoded.slice(0, legacyLength)).toString('hex')).toBe(hex)
    const parsed = parseAgentFrame(Uint8Array.from(Buffer.from(hex, 'hex')).buffer)
    const actual = parsed?.type === 'audio' || parsed?.type === 'video' ? { ...parsed, data: [...parsed.data] }
      : parsed?.type === 'cursorShape' ? { ...parsed, png: [...parsed.png] } : parsed
    expect(actual).toStrictEqual(frame)
  })

  it.each(vectors.controllerToAgent)('控制端 → Agent / $name', ({ hex, frame }) => {
    expect(Buffer.from(sendControl(frame)).toString('hex')).toBe(hex)
    expect(readControl(Buffer.from(hex, 'hex'))).toStrictEqual(frame)
  })

  it('每种帧和每种控制命令都有向量', () => {
    const agentOpcodes = Object.values(FrameType).filter(opcode => opcode < FrameType.MouseMove)
    expect(new Set(vectors.agentToController.map(v => Buffer.from(v.hex, 'hex')[0]))).toEqual(new Set(agentOpcodes))
    expect(new Set(vectors.controllerToAgent.map(v => v.frame.type))).toEqual(new Set(Object.keys(encode)))
  })
})

describe('Agent 帧解析（与 C# RemoteFrames 的布局一致）', () => {
  it('视频配置、视频帧、显示器、统计、状态', () => {
    // 0.7.0 起多一个字节：支持哪些可选功能
    expect(parseAgentFrame(buf([0x01, 1, 0x80, 0x07, 0x38, 0x04, 20, 1, 3]))).toEqual({ type: 'config', codec: 1, width: 1920, height: 1080, fps: 20, monitor: 1, features: Features.Audio | Features.AdaptiveBitrate })
    const video = parseAgentFrame(buf([0x02, 4, 3, 2, 1, 1, 9, 9]))
    expect(video).toMatchObject({ type: 'video', timestamp: 0x01020304, key: true })
    expect(Array.from((video as { data: Uint8Array }).data)).toEqual([9, 9])
    expect(parseAgentFrame(buf([0x04, 1, 0, 0x00, 0x05, 0xd0, 0x02, 1]))).toEqual({ type: 'monitors', monitors: [{ index: 0, width: 1280, height: 720, primary: true }] })
    expect(parseAgentFrame(buf([0x06, 20, 0xe8, 0x03, 100, 85, 0, 0x58, 0x02, 0xc4, 0x09]))).toEqual({ type: 'stats', fps: 20, kbps: 1000, cpu: 100, rtt: 85, target: 600, max: 2500, captureMs: 0, encodeMs: 0, flags: 0 })
    expect(parseAgentFrame(buf([0x07, 1, 0x78]))).toEqual({ type: 'status', code: 1, message: 'x' })
    expect(parseAgentFrame(new Uint8Array([0x05, ...new TextEncoder().encode('你好')]).buffer)).toEqual({ type: 'clipboard', text: '你好' })
  })

  it('声音包、探测包', () => {
    const audio = parseAgentFrame(buf([0x08, 4, 3, 2, 1, 1, 2, 7, 7, 7]))
    expect(audio).toMatchObject({ type: 'audio', timestamp: 0x01020304, codec: 1, channels: 2 })
    expect(Array.from((audio as { data: Uint8Array }).data)).toEqual([7, 7, 7])
    expect(parseAgentFrame(buf([0x09, 0x2a, 0, 0, 0]))).toEqual({ type: 'ping', sequence: 42 })
    expect(parseAgentFrame(buf([0x08, 0, 0, 0, 0, 1, 2]))).toBeNull() // 没有数据
    expect(parseAgentFrame(buf([0x09, 1, 2]))).toBeNull()
  })

  it('线路状态：状态、第几次发布、说明', () => {
    expect(parseAgentFrame(buf([0x0a, 1, 3]))).toEqual({ type: 'transport', state: TransportState.Realtime, generation: 3, detail: '' })
    expect(parseAgentFrame(new Uint8Array([0x0a, 2, 0, ...new TextEncoder().encode('连不上')]).buffer)).toEqual({ type: 'transport', state: TransportState.RealtimeFailed, generation: 0, detail: '连不上' })
    expect(parseAgentFrame(buf([0x0a, 1]))).toBeNull()
  })

  it('对方电脑在哪种界面上（Desktop）：段号、界面、标志、原因、新画面的时间戳，小端；不认识的界面、原因原样留着', () => {
    // 段号 0x1234、UAC、能看 + 有新画面、原因 NotYet、时间戳 0x01020304（和 C# 的测试是同一串字节）
    expect(parseAgentFrame(buf([0x0b, 0x34, 0x12, 1, 9, 1, 4, 3, 2, 1]))).toEqual({
      type: 'desktop', epoch: 0x1234, kind: DesktopKind.SecurePrompt, see: true, operate: false, sas: false, fresh: true, uac: false,
      reason: DesktopReason.NotYet, fromTimestamp: 0x01020304,
    })
    // 位 4：认出了是 UAC 提示
    expect(parseAgentFrame(buf([0x0b, 0x34, 0x12, 1, 0x19, 1, 4, 3, 2, 1]))).toMatchObject({ kind: DesktopKind.SecurePrompt, see: true, fresh: true, uac: true })
    expect(parseAgentFrame(buf([0x0b, 0xff, 0xff, 0, 6, 0, 0, 0, 0, 0]))).toMatchObject({ epoch: 0xffff, kind: DesktopKind.Normal, see: false, operate: true, sas: true, reason: 0 })
    // 以后加的界面、原因：数原样留着，名字就是数本身
    const later = parseAgentFrame(buf([0x0b, 1, 0, 42, 0, 99, 0, 0, 0, 0]))
    expect(later).toMatchObject({ kind: 42, reason: 99 })
    expect(desktopKindName(42)).toBe('42')
    expect(desktopReasonName(99)).toBe('99')
    expect(desktopKindName(DesktopKind.LockScreen)).toBe('LockScreen')
    expect(desktopReasonName(DesktopReason.NotYet)).toBe('NotYet')
    // 多出来的字节不管；太短的不解
    expect(parseAgentFrame(buf([0x0b, 1, 0, 1, 1, 1, 0, 0, 0, 0, 7, 7]))).toMatchObject({ kind: 1, see: true })
    expect(parseAgentFrame(buf([0x0b, 1, 0, 1, 1, 1, 0, 0, 0]))).toBeNull()
  })

  it('老版本被控端（0.6 及以前）发来的帧照样能解：没有的字段按 0 算', () => {
    expect(parseAgentFrame(buf([0x01, 1, 0x80, 0x07, 0x38, 0x04, 20, 1]))).toEqual({ type: 'config', codec: 1, width: 1920, height: 1080, fps: 20, monitor: 1, features: 0 })
    expect(parseAgentFrame(buf([0x06, 20, 0xe8, 0x03, 100, 85, 0]))).toEqual({ type: 'stats', fps: 20, kbps: 1000, cpu: 100, rtt: 85, target: 0, max: 0, captureMs: 0, encodeMs: 0, flags: 0 })
  })

  it('0.8.6 的统计帧 16 字节：每帧采集 / 编码耗时（0.1 ms 为单位）和标志位', () => {
    // 采集 12.5 ms（125 = 0x7d）、编码 45.3 ms（453 = 0x01c5）；自动画质因为电脑忙不过来降了分辨率，这一阵也跟不上
    const stats = parseAgentFrame(buf([0x06, 21, 0x40, 0x1f, 30, 9, 0, 0xa0, 0x0f, 0x40, 0x1f, 0x7d, 0x00, 0xc5, 0x01, StatsFlags.LoweredForCpu | StatsFlags.CpuBound]))
    expect(stats).toEqual({ type: 'stats', fps: 21, kbps: 8000, cpu: 30, rtt: 9, target: 4000, max: 8000, captureMs: 12.5, encodeMs: 45.3, flags: 6 })
    // 老版本（0.7 ~ 0.8.5）的 11 字节：新加的字段按 0 算
    expect(parseAgentFrame(buf([0x06, 21, 0x40, 0x1f, 30, 9, 0, 0xa0, 0x0f, 0x40, 0x1f]))).toMatchObject({ target: 4000, max: 8000, captureMs: 0, encodeMs: 0, flags: 0 })
    // 再往后加了字段的新版本：多出来的不管
    expect(parseAgentFrame(buf([0x06, 21, 0x40, 0x1f, 30, 9, 0, 0xa0, 0x0f, 0x40, 0x1f, 0x7d, 0x00, 0xc5, 0x01, 1, 0xff, 0xff]))).toMatchObject({ captureMs: 12.5, encodeMs: 45.3, flags: StatsFlags.LoweredForNetwork })
  })

  it('截断的、方向不对的帧不解析', () => {
    expect(parseAgentFrame(buf([]))).toBeNull()
    expect(parseAgentFrame(buf([0x01, 1, 0x80]))).toBeNull()
    expect(parseAgentFrame(buf([0x04, 2, 0, 0, 5, 0xd0, 2, 1]))).toBeNull()
    expect(parseAgentFrame(buf([FrameType.MouseMove, 0, 0, 0, 0, 0, 0, 0, 0]))).toBeNull()
  })
})

describe('控制端帧编码', () => {
  it('键鼠帧的字节与协议一致', () => {
    const move = encode.mouseMove(0.25, 1)
    const v = new DataView(move.buffer)
    expect([move[0], v.getFloat32(1, true), v.getFloat32(5, true)]).toEqual([0x10, 0.25, 1])
    expect(Array.from(encode.mouseButton(2, true))).toEqual([0x11, 2, 1])
    expect(Array.from(encode.wheel(-120, 99999))).toEqual([0x12, 0x88, 0xff, 0xff, 0x7f])
    expect(Array.from(encode.key(0xe04b, true, 3))).toEqual([0x13, 0x4b, 0xe0, 1, 3])
    expect(Array.from(encode.frameAck(0x01020304))).toEqual([0x19, 4, 3, 2, 1])
    expect(Array.from(encode.specialKey(SpecialKey.TaskManager))).toEqual([0x17, 4])
    expect(Array.from(encode.requestKeyFrame())).toEqual([0x16])
    expect(Array.from(encode.setAudio(true))).toEqual([0x1b, 1])
    expect(Array.from(encode.setAudio(false))).toEqual([0x1b, 0])
    expect(Array.from(encode.pong(0x01020304))).toEqual([0x1c, 4, 3, 2, 1])
    expect(new TextDecoder().decode(encode.text('中文').subarray(1))).toBe('中文')
  })

  it('换线路、报接收情况（与 C# 的字节一致；超出范围的数夹住）', () => {
    expect(Array.from(encode.setTransport(Transport.Realtime))).toEqual([0x1d, 1])
    expect(Array.from(encode.setTransport(Transport.Relay))).toEqual([0x1d, 0])
    expect(Array.from(encode.receiverReport({ lossPermille: 25, receivedKbps: 1800, jitterBufferMs: 40, fps: 17, rttMs: 12 }))).toEqual([0x1e, 25, 0, 0x08, 0x07, 40, 0, 17, 12, 0])
    expect(Array.from(encode.receiverReport({ lossPermille: 5000, receivedKbps: 99999, jitterBufferMs: -3, fps: 999, rttMs: NaN }))).toEqual([0x1e, 0xe8, 0x03, 0xff, 0xff, 0, 0, 255, 0, 0])
    expect(Array.from(encode.maxFps(21))).toEqual([0x1f, 21])
    expect(Array.from(encode.maxFps(0))).toEqual([0x1f, 0])
    expect(Array.from(encode.maxFps(999))).toEqual([0x1f, 255])
    expect(Array.from(encode.maxFps(-2))).toEqual([0x1f, 0])
  })

  it('跟着对方电脑的界面走：ViewerHello（能做什么）、DesktopSeen（段号 u16，小端；和 C# 的字节一致）', () => {
    expect(Array.from(encode.viewerHello(ViewerFeatures.FollowsDesktop))).toEqual([0x21, 1])
    expect(Array.from(encode.viewerHello(ViewerFeatures.FollowsDesktop | ViewerFeatures.AcksDesktop))).toEqual([0x21, 3])
    expect(Array.from(encode.desktopSeen(0xabcd))).toEqual([0x22, 0xcd, 0xab])
    expect(Array.from(encode.desktopSeen(0x10001))).toEqual([0x22, 1, 0]) // 只有 16 位
    expect(FrameType.ViewerHello).toBe(0x21)
    expect(FrameType.DesktopSeen).toBe(0x22)
    expect(FrameType.Desktop).toBe(0x0b)
  })

  it('画质（SetVideo）：9 字节，模式、最大宽高、帧率、码率上限，小端', () => {
    expect(Array.from(encode.setVideo(VIDEO_PRESETS.auto))).toEqual([0x20, 0, 0x80, 0x07, 0xb0, 0x04, 30, 0x40, 0x1f])
    expect(Array.from(encode.setVideo(VIDEO_PRESETS.smooth))).toEqual([0x20, 1, 0x00, 0x05, 0x20, 0x03, 30, 0xa0, 0x0f])
    expect(Array.from(encode.setVideo(VIDEO_PRESETS.clear))).toEqual([0x20, 2, 0x80, 0x07, 0xb0, 0x04, 30, 0x40, 0x1f])
    // 原画：0×0 = 原始分辨率
    expect(Array.from(encode.setVideo(VIDEO_PRESETS.original))).toEqual([0x20, 3, 0, 0, 0, 0, 30, 0x80, 0x3e])
    expect(Array.from(encode.setVideo({ mode: VideoMode.Custom, maxWidth: 960, maxHeight: 600, fps: 15, maxKbps: 2000 }))).toEqual([0x20, 4, 0xc0, 0x03, 0x58, 0x02, 15, 0xd0, 0x07])
    // 超出范围的数夹住
    expect(Array.from(encode.setVideo({ mode: VideoMode.Custom, maxWidth: 99999, maxHeight: -1, fps: 999, maxKbps: NaN }))).toEqual([0x20, 4, 0xff, 0xff, 0, 0, 255, 0, 0])
    expect(FrameType.SetVideo).toBe(0x20)
    expect(Features.VideoSettings).toBe(8)
    expect(VIDEO_MODE_KEYS[VideoMode.Original]).toBe('original')
  })

  it('老被控端只认识两档：自动、流畅 → 流畅；清晰、原画 → 清晰；自定义看分辨率', () => {
    expect(legacyQualityOf(VIDEO_PRESETS.auto)).toBe(Quality.Smooth)
    expect(legacyQualityOf(VIDEO_PRESETS.smooth)).toBe(Quality.Smooth)
    expect(legacyQualityOf(VIDEO_PRESETS.clear)).toBe(Quality.Sharp)
    expect(legacyQualityOf(VIDEO_PRESETS.original)).toBe(Quality.Sharp)
    const custom = (maxWidth: number, maxHeight: number) => ({ mode: VideoMode.Custom, maxWidth, maxHeight, fps: 30, maxKbps: 8000 })
    expect(legacyQualityOf(custom(0, 0))).toBe(Quality.Sharp)
    expect(legacyQualityOf(custom(1600, 1000))).toBe(Quality.Sharp)
    expect(legacyQualityOf(custom(1280, 800))).toBe(Quality.Smooth)
    expect(legacyQualityOf(custom(960, 600))).toBe(Quality.Smooth)
  })

  it('这台设备上记着的画质：坏的、旧的、不认识的都有个合理的结果', () => {
    const auto = { ...VIDEO_PRESETS.auto }
    const def = { ...CUSTOM_DEFAULT }
    // 没记过、存坏了
    for (const raw of [null, undefined, 42, 'auto', [], {}, { current: null }, { current: 'x' }, { current: { mode: 9 } }, { current: { mode: -1 } }, { current: { mode: 1.5 } }, { current: { mode: '1' } }])
      expect(normalizeVideoSettings(raw)).toEqual({ current: auto, custom: def })
    // 固定档只认模式编号，数按现在的表来（老版本记下的数不作数）
    expect(normalizeVideoSettings({ current: { mode: VideoMode.Smooth, maxWidth: 1, maxHeight: 1, fps: 60, maxKbps: 1 } })).toEqual({ current: { ...VIDEO_PRESETS.smooth }, custom: def })
    expect(normalizeVideoSettings({ current: { mode: VideoMode.Original } }).current).toEqual(VIDEO_PRESETS.original)
    // 自定义：值都在列表里才认
    const mine = { mode: VideoMode.Custom, maxWidth: 1280, maxHeight: 800, fps: 15, maxKbps: 2000 }
    expect(normalizeVideoSettings({ current: mine, custom: mine })).toEqual({ current: mine, custom: mine })
    expect(normalizeVideoSettings({ current: { ...mine, maxWidth: 0, maxHeight: 0 } }).current).toEqual({ ...mine, maxWidth: 0, maxHeight: 0 })
    // 只记了现在用的自定义（e2e 脚本就是这么写的）：自定义里显示的也是它
    expect(normalizeVideoSettings({ current: mine })).toEqual({ current: mine, custom: mine })
    // 用的是固定档，自定义里选过的照样记着
    expect(normalizeVideoSettings({ current: { mode: VideoMode.Clear }, custom: mine })).toEqual({ current: { ...VIDEO_PRESETS.clear }, custom: mine })
    // 不在列表里的值（60 帧、不在表里的分辨率、宽高只填了一个、超出的码率、字符串）：现在用的当自动，自定义用默认的
    for (const bad of [{ fps: 60 }, { maxWidth: 1366, maxHeight: 768 }, { maxWidth: 0, maxHeight: 800 }, { maxKbps: 50000 }, { fps: '15' }, { maxKbps: undefined }])
      expect(normalizeVideoSettings({ current: { ...mine, ...bad }, custom: { ...mine, ...bad } })).toEqual({ current: auto, custom: def })
    // 自定义里的模式号记错了也不要紧：取出来一律是自定义
    expect(normalizeVideoSettings({ current: auto, custom: { ...mine, mode: VideoMode.Smooth } }).custom).toEqual(mine)
    // 默认值本身在列表里
    expect(CUSTOM_RESOLUTIONS.some(([w, h]) => w === CUSTOM_DEFAULT.maxWidth && h === CUSTOM_DEFAULT.maxHeight) && CUSTOM_FPS.includes(CUSTOM_DEFAULT.fps) && CUSTOM_KBPS.includes(CUSTOM_DEFAULT.maxKbps)).toBe(true)
    // 拿到的是副本：改了不会改到表里的
    const got = normalizeVideoSettings(null)
    got.current.fps = 5
    got.custom.fps = 5
    expect(VIDEO_PRESETS.auto.fps).toBe(30)
    expect(CUSTOM_DEFAULT.fps).toBe(30)
  })

  it('超过 1 MB 的文字截断在字符边界上', () => {
    const huge = encode.clipboard('好'.repeat(MAX_TEXT_BYTES))
    expect(huge.length - 1).toBeLessThanOrEqual(MAX_TEXT_BYTES)
    expect((huge.length - 1) % 3).toBe(0)
    expect(new TextDecoder('utf-8', { fatal: true }).decode(huge.subarray(1)).length).toBe((huge.length - 1) / 3)
    expect(utf8Length('好a')).toBe(4)
  })

  it('物理键位映射到扫描码，扩展键带 0xE0', () => {
    expect(scanCodeOf('KeyA')).toBe(0x1e)
    expect(scanCodeOf('Enter')).toBe(0x1c)
    expect(scanCodeOf('NumpadEnter')).toBe(0xe01c)
    expect(scanCodeOf('ArrowLeft')).toBe(0xe04b)
    expect(scanCodeOf('MetaLeft')).toBe(0xe05b)
    expect(scanCodeOf('Lang1')).toBeUndefined()
    // SendInput 按扫描码注入时 NumLock 是不带扩展标志的 0x45；Pause 发不了
    expect(scanCodeOf('NumLock')).toBe(0x45)
    expect(scanCodeOf('Pause')).toBeUndefined()
    expect(modifiersOf({ shiftKey: true, ctrlKey: false, altKey: true, metaKey: false })).toBe(5)
    expect(modifiersOf({ shiftKey: true, ctrlKey: true, altKey: false, metaKey: false })).toBe(3)
    expect(modifiersOf({ shiftKey: false, ctrlKey: false, altKey: true, metaKey: true })).toBe(12)
  })
})

describe('坐标与滚轮', () => {
  it('object-fit: contain 的黑边不算画面', () => {
    // 1000×500 的框里显示 16:9 的画面：高度占满 500，宽 888.9，左右各 55.6 的黑边
    const box = { left: 0, top: 0, width: 1000, height: 500 }
    const mid = normalizePoint(500, 250, box, 1920, 1080)!
    expect(mid.x).toBeCloseTo(0.5, 6)
    expect(mid.y).toBeCloseTo(0.5, 6)
    expect(normalizePoint(10, 250, box, 1920, 1080)).toBeNull()
    const p = normalizePoint(55.5556 + 888.889, 500, box, 1920, 1080)!
    expect(p.x).toBeCloseTo(1, 3)
    expect(p.y).toBeCloseTo(1, 3)
    expect(normalizePoint(1, 1, { left: 0, top: 0, width: 0, height: 0 }, 1920, 1080)).toBeNull()
  })

  it('denormalizePoint 是 normalizePoint 反过来（左右黑边、上下黑边都一样）', () => {
    for (const box of [{ left: 10, top: 20, width: 1000, height: 500 }, { left: 0, top: 0, width: 400, height: 900 }]) {
      for (const [x, y] of [[0, 0], [0.25, 0.75], [1, 1], [0.5, 0.5]] as const) {
        const page = denormalizePoint(x, y, box, 1920, 1080)!
        const back = normalizePoint(page.x, page.y, box, 1920, 1080)!
        expect(back.x).toBeCloseTo(x, 6)
        expect(back.y).toBeCloseTo(y, 6)
      }
    }
    // 1000×500 里的 1920×1080：一个画面像素 = 500 / 1080 个 CSS 像素，左边 55.6 的黑边
    const mid = denormalizePoint(0, 0.5, { left: 0, top: 0, width: 1000, height: 500 }, 1920, 1080)!
    expect(mid.scale).toBeCloseTo(500 / 1080, 6)
    expect(mid.x).toBeCloseTo((1000 - 1920 * 500 / 1080) / 2, 4)
    expect(mid.y).toBeCloseTo(250, 6)
    expect(denormalizePoint(0.5, 0.5, { left: 0, top: 0, width: 0, height: 10 }, 1920, 1080)).toBeNull()
  })

  it('Cursor 帧：形状、位置、画在画面里；不认识的种类和太短的帧不要', () => {
    const shape = parseAgentFrame(buf([FrameType.Cursor, CursorKind.Shape, 1, 0, 0, 0x80, 4, 0, 5, 0, 32, 0, 48, 0, 0x89, 0x50, 0x4e, 0x47]))
    expect(shape).toEqual({ type: 'cursorShape', id: 0x80000001, hotX: 4, hotY: 5, width: 32, height: 48, png: new Uint8Array([0x89, 0x50, 0x4e, 0x47]) })
    const position = parseAgentFrame(buf([FrameType.Cursor, CursorKind.Position, 1, 0, 0, 0x80, 0xfe, 0xff, 0x10, 0, 0x80, 0x07, 0x38, 0x04, CursorFlags.Visible | 0x80]))
    expect(position).toEqual({ type: 'cursorPosition', id: 0x80000001, x: -2, y: 16, frameWidth: 1920, frameHeight: 1080, visible: true, inVideo: false })
    expect(parseAgentFrame(buf([FrameType.Cursor, CursorKind.Position, 0, 0, 0, 0, 0, 0, 0, 0, 0, 5, 0xd0, 2, CursorFlags.InVideo])))
      .toMatchObject({ visible: false, inVideo: true })
    expect(parseAgentFrame(buf([FrameType.Cursor, 9, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]))).toBeNull()
    expect(parseAgentFrame(buf([FrameType.Cursor, CursorKind.Position, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]))).toBeNull()
    expect(parseAgentFrame(buf([FrameType.Cursor, CursorKind.Shape, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]))).toBeNull()
    // 和被控端那份一样的功能位
    expect([ViewerFeatures.LocalCursor, Features.LocalCursor, FrameType.Cursor]).toEqual([4, 32, 0x03])
  })

  it('滚轮按 120 一格换算，向上为正，零碎的累积', () => {
    const w = new WheelAccumulator()
    expect(w.push({ deltaX: 0, deltaY: 100, deltaMode: 0 })).toEqual({ dx: 0, dy: -120 })
    expect(w.push({ deltaX: 0, deltaY: -3, deltaMode: 1 })).toEqual({ dx: 0, dy: 120 })
    expect(w.push({ deltaX: 0, deltaY: 0.4, deltaMode: 0 })).toBeNull()
    expect(w.push({ deltaX: 0.5, deltaY: 0.5, deltaMode: 0 })).toEqual({ dx: 0, dy: -1 })
  })

  it('从关键帧的 SPS 取 codec 字符串', () => {
    const key = new Uint8Array([0, 0, 0, 1, 0x09, 0xf0, 0, 0, 0, 1, 0x67, 0x4d, 0x40, 0x1f, 0xaa, 0, 0, 1, 0x65, 0x88])
    expect(codecFromAnnexB(key)).toBe('avc1.4D401F')
    expect(codecFromAnnexB(new Uint8Array([0, 0, 1, 0x41, 0x9a]))).toBeNull()
  })
})
