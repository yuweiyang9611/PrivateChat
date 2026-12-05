/**
 * 远程控制数据面帧格式（docs/DESIGN.md 附录 C；C# 那份在 src/PrivateChat.Contracts/RemoteControl.cs）。
 * WebSocket 二进制消息，一条一帧：第 1 字节类型，其余载荷，小端。
 */

export const FrameType = {
  VideoConfig: 0x01,
  VideoFrame: 0x02,
  Cursor: 0x03,
  Monitors: 0x04,
  Clipboard: 0x05,
  Stats: 0x06,
  Status: 0x07,
  Audio: 0x08,
  Ping: 0x09,
  Transport: 0x0a,
  Desktop: 0x0b,
  MouseMove: 0x10,
  MouseButton: 0x11,
  Wheel: 0x12,
  Key: 0x13,
  SelectMonitor: 0x14,
  SetQuality: 0x15,
  RequestKeyFrame: 0x16,
  SpecialKey: 0x17,
  Text: 0x18,
  FrameAck: 0x19,
  ReleaseAll: 0x1a,
  SetAudio: 0x1b,
  Pong: 0x1c,
  SetTransport: 0x1d,
  ReceiverReport: 0x1e,
  MaxFps: 0x1f,
  SetVideo: 0x20,
  ViewerHello: 0x21,
  DesktopSeen: 0x22,
} as const

/**
 * 对方电脑现在在哪种界面上（Desktop 帧，被控端装成系统服务后才发，而且只发给说过 ViewerHello 的页面）。
 * Normal 平常的桌面；SecurePrompt 管理员确认（UAC）或 Ctrl+Alt+Del；LockScreen 锁屏；SignIn 没人登录的登录界面；Unknown 认不出来。
 * 以后可能加新的值：不认识的数原样留着，按"认不出来"显示
 */
export const DesktopKind = { Normal: 0, SecurePrompt: 1, LockScreen: 2, SignIn: 3, Unknown: 4 } as const

/** 画面或操作为什么停了（Desktop 帧）。不认识的数原样留着，用默认的提示 */
export const DesktopReason = {
  None: 0, NotYet: 1, LocalOff: 2, ServerOff: 3, NeedsUacConsent: 4, UnattendedUacOff: 5,
  LockNeedsPin: 6, LocalUser: 7, SignIn: 8, Unknown: 9, CannotFollow: 10,
} as const

/** Desktop 帧里的标志：能看、能操作、能按 Ctrl+Alt+Del、这一段已经有新画面了 */
/** UacPrompt：这个"安全提示"认出了是 UAC 提示；没有这一位的是 Ctrl+Alt+Del 之类的 Windows 安全界面。 */
export const DesktopFlags = { See: 1, Operate: 2, Sas: 4, Fresh: 8, UacPrompt: 16 } as const

/**
 * 这个页面能做什么（ViewerHello）。FollowsDesktop：认得 Desktop 帧（知道对方在哪种界面上、为什么停了）。
 * AcksDesktop：画出了一段的新画面会回 DesktopSeen；被控端只给说过它的页面看、操作 Windows 安全界面。
 * LocalCursor：认得 Cursor 帧，鼠标指针由这个页面自己画（被控端也支持时，指针不再画进画面）。
 */
export const ViewerFeatures = { FollowsDesktop: 1, AcksDesktop: 2, LocalCursor: 4 } as const

/** Cursor 帧的第 2 个字节：形状还是位置 */
export const CursorKind = { Shape: 1, Position: 2 } as const

/**
 * Cursor 位置帧的标志。Visible：指针显示在 (x, y)，形状是 id 那个（没有这一位：对方电脑上指针藏着，或者不在这块显示器上）。
 * InVideo：指针现在画在画面里（Windows 安全界面等），这边不要自己画。
 */
export const CursorFlags = { Visible: 1, InVideo: 2 } as const

/** 界面、原因的名字（e2e 的 data- 属性用）；不认识的数就是数本身 */
export function desktopKindName(kind: number): string {
  return Object.entries(DesktopKind).find(([, v]) => v === kind)?.[0] ?? String(kind)
}

export function desktopReasonName(reason: number): string {
  return Object.entries(DesktopReason).find(([, v]) => v === reason)?.[0] ?? String(reason)
}

/** 对方电脑现在的界面（Desktop 帧解出来的）。epoch：第几段（u16，会绕回 0）；fromTimestamp：这一段第一帧新画面的时间戳 */
export interface DesktopState { epoch: number; kind: number; see: boolean; operate: boolean; sas: boolean; fresh: boolean; reason: number; fromTimestamp: number; uac?: boolean }

/** 被控端支持的可选功能（VideoConfig 的最后一个字节；老版本没有，按 0 算）。VideoSettings：认识 SetVideo（被控端 0.8.6 起） */
/** LocalCursor：会发 Cursor 帧（这边在 ViewerHello 里也说了 LocalCursor 时，指针改由这边画） */
export const Features = { Audio: 1, AdaptiveBitrate: 2, Realtime: 4, VideoSettings: 8, SecureAttention: 16, LocalCursor: 32 } as const

/** Stats 的标志位（被控端 0.8.6 起）。LoweredForNetwork / LoweredForCpu：自动画质因为网络慢 / 电脑忙不过来降了分辨率；CpuBound：这一阵采集加编码一帧要花掉一帧的大部分时间 */
export const StatsFlags = { LoweredForNetwork: 1, LoweredForCpu: 2, CpuBound: 4 } as const

/**
 * 画面和声音走哪条线路。Relay：经我们的服务器中继（WebSocket）；Realtime：经 Cloudflare Realtime（WebRTC）。
 * 键鼠、剪贴板这些控制帧始终走中继。
 */
export const Transport = { Relay: 0, Realtime: 1 } as const
export type TransportKind = (typeof Transport)[keyof typeof Transport]

/** 被控端报告的线路状态。Realtime：发布好了，可以拉流；RealtimeFailed：快速线路不通，已改回中继 */
export const TransportState = { Relay: 0, Realtime: 1, RealtimeFailed: 2 } as const

/** 快速线路下控制端每秒报一次的接收情况 */
export interface ReceiverReport { lossPermille: number; receivedKbps: number; jitterBufferMs: number; fps: number; rttMs: number }

/** 声音的编码：1 = Opus（48 kHz，一包 20 ms） */
export const AudioCodec = { Opus: 1 } as const

/** 老的两档画质（SetQuality）：0.8.5 及以前的被控端只认识这个；0.8.6 起收到过 SetVideo 就不理它了 */
export const Quality = { Smooth: 0, Sharp: 1 } as const
export type QualityPreset = (typeof Quality)[keyof typeof Quality]

/** 画质（SetVideo）：自动按网速和对方电脑的性能调分辨率；其余几档分辨率固定。码率都是上限，网络慢时照样往下调 */
export const VideoMode = { Auto: 0, Smooth: 1, Clear: 2, Original: 3, Custom: 4 } as const
export type VideoModeId = (typeof VideoMode)[keyof typeof VideoMode]
/** 按模式编号取名字（界面文案、testid 用） */
export const VIDEO_MODE_KEYS = ['auto', 'smooth', 'clear', 'original', 'custom'] as const
export type VideoModeKey = (typeof VIDEO_MODE_KEYS)[number]

/** maxWidth × maxHeight：画面按比例缩进这个框里（不放大），0×0 = 原始分辨率；fps 最高 30；maxKbps 码率上限 */
export interface VideoSettings { mode: VideoModeId; maxWidth: number; maxHeight: number; fps: number; maxKbps: number }

/** 各档的数（以网页这份为准：发给被控端的就是这些数） */
export const VIDEO_PRESETS: Readonly<Record<Exclude<VideoModeKey, 'custom'>, Readonly<VideoSettings>>> = {
  auto: { mode: VideoMode.Auto, maxWidth: 1920, maxHeight: 1200, fps: 30, maxKbps: 8000 },
  smooth: { mode: VideoMode.Smooth, maxWidth: 1280, maxHeight: 800, fps: 30, maxKbps: 4000 },
  clear: { mode: VideoMode.Clear, maxWidth: 1920, maxHeight: 1200, fps: 30, maxKbps: 8000 },
  original: { mode: VideoMode.Original, maxWidth: 0, maxHeight: 0, fps: 30, maxKbps: 16000 },
}
const PRESET_BY_MODE = [VIDEO_PRESETS.auto, VIDEO_PRESETS.smooth, VIDEO_PRESETS.clear, VIDEO_PRESETS.original]

/** 自定义里能选的：分辨率（[0, 0] = 原始）、帧率、码率上限（kbps） */
export const CUSTOM_RESOLUTIONS: ReadonlyArray<readonly [number, number]> = [[0, 0], [2560, 1600], [1920, 1200], [1600, 1000], [1280, 800], [960, 600]]
export const CUSTOM_FPS: readonly number[] = [30, 24, 20, 15, 10, 5]
export const CUSTOM_KBPS: readonly number[] = [1000, 2000, 4000, 8000, 12000, 16000, 20000]
export const CUSTOM_DEFAULT: Readonly<VideoSettings> = { mode: VideoMode.Custom, maxWidth: 1920, maxHeight: 1200, fps: 30, maxKbps: 8000 }

/** 老被控端（只认识 SetQuality）用哪一档最接近 */
export function legacyQualityOf(s: VideoSettings): QualityPreset {
  switch (s.mode) {
    case VideoMode.Auto:
    case VideoMode.Smooth:
      return Quality.Smooth
    case VideoMode.Clear:
    case VideoMode.Original:
      return Quality.Sharp
    default:
      return s.maxWidth === 0 || s.maxHeight === 0 || s.maxWidth > 1280 ? Quality.Sharp : Quality.Smooth
  }
}

/** 自定义的几个值都得是列表里的，否则 null */
function customOf(raw: unknown): VideoSettings | null {
  if (!raw || typeof raw !== 'object') return null
  const { maxWidth, maxHeight, fps, maxKbps } = raw as Record<string, unknown>
  if (!CUSTOM_RESOLUTIONS.some(([w, h]) => w === maxWidth && h === maxHeight)) return null
  if (typeof fps !== 'number' || !CUSTOM_FPS.includes(fps) || typeof maxKbps !== 'number' || !CUSTOM_KBPS.includes(maxKbps)) return null
  return { mode: VideoMode.Custom, maxWidth: maxWidth as number, maxHeight: maxHeight as number, fps, maxKbps }
}

/**
 * 这台设备上记着的画质（localStorage 里的 JSON，可能是旧的、坏的）→ 现在用哪一档、自定义里选过什么。
 * 几个固定档只认模式编号，数按现在的表来；不认识的一律当自动，自定义不对就用默认的
 */
export function normalizeVideoSettings(raw: unknown): { current: VideoSettings; custom: VideoSettings } {
  const o = raw && typeof raw === 'object' ? (raw as Record<string, unknown>) : {}
  const mode = o.current && typeof o.current === 'object' ? (o.current as Record<string, unknown>).mode : undefined
  const preset = typeof mode === 'number' ? PRESET_BY_MODE[mode] : undefined
  const current = preset ? { ...preset } : mode === VideoMode.Custom ? customOf(o.current) : null
  const custom = customOf(o.custom) ?? (current?.mode === VideoMode.Custom ? { ...current } : { ...CUSTOM_DEFAULT })
  return { current: current ?? { ...VIDEO_PRESETS.auto }, custom }
}

export const SpecialKey = { CtrlAltDel: 1, Win: 2, PrintScreen: 3, TaskManager: 4, AltTab: 5 } as const
export type SpecialKeyId = (typeof SpecialKey)[keyof typeof SpecialKey]

export const StatusCode = { Ok: 0, SecureDesktop: 1, CaptureFailed: 2, Unsupported: 3 } as const

export interface MonitorInfo { index: number; width: number; height: number; primary: boolean }

export type AgentFrame =
  | { type: 'config'; codec: number; width: number; height: number; fps: number; monitor: number; features: number }
  | { type: 'video'; timestamp: number; key: boolean; data: Uint8Array }
  | { type: 'monitors'; monitors: MonitorInfo[] }
  | { type: 'clipboard'; text: string }
  | { type: 'stats'; fps: number; kbps: number; cpu: number; rtt: number; target: number; max: number; captureMs: number; encodeMs: number; flags: number }
  | { type: 'audio'; timestamp: number; codec: number; channels: number; data: Uint8Array }
  | { type: 'ping'; sequence: number }
  | { type: 'status'; code: number; message: string }
  | { type: 'transport'; state: number; generation: number; detail: string }
  | ({ type: 'desktop' } & DesktopState)
  | CursorShapeFrame
  | CursorPositionFrame

/**
 * 指针的样子：id（同一个形状总是同一个数，不是 0）、热点、宽高（1 个形状像素 = 1 个画面像素，和以前画进画面时一样大）、
 * png（RGBA，宽高同上）。按 id 存着，这边（这次连上以来）没收到过的才发
 */
export interface CursorShapeFrame { type: 'cursorShape'; id: number; hotX: number; hotY: number; width: number; height: number; png: Uint8Array }

/**
 * 指针在哪：id 是现在的形状（0 = 不知道），x / y 是热点在画面上的位置（画面像素，那一幅画面是 frameWidth × frameHeight，
 * 和这边换算鼠标坐标用的是同一幅）。visible = false：藏着；inVideo：指针画在画面里，这边别画
 */
export interface CursorPositionFrame {
  type: 'cursorPosition'; id: number; x: number; y: number; frameWidth: number; frameHeight: number; visible: boolean; inVideo: boolean
}
export type CursorFrame = CursorShapeFrame | CursorPositionFrame

const utf8 = new TextDecoder()
const utf8Encoder = new TextEncoder()

/** 解析 Agent 发来的一帧；不认识或格式不对返回 null */
export function parseAgentFrame(buffer: ArrayBuffer): AgentFrame | null {
  const b = new Uint8Array(buffer)
  if (b.length === 0) return null
  const v = new DataView(buffer)
  switch (b[0]) {
    case FrameType.VideoConfig:
      if (b.length < 8) return null
      return { type: 'config', codec: b[1]!, width: v.getUint16(2, true), height: v.getUint16(4, true), fps: b[6]!, monitor: b[7]!, features: b.length >= 9 ? b[8]! : 0 }
    case FrameType.VideoFrame:
      if (b.length < 6) return null
      return { type: 'video', timestamp: v.getUint32(1, true), key: b[5] !== 0, data: b.subarray(6) }
    case FrameType.Monitors: {
      if (b.length < 2) return null
      const count = b[1]!
      if (b.length < 2 + count * 6) return null
      const monitors: MonitorInfo[] = []
      for (let i = 0; i < count; i++) {
        const o = 2 + i * 6
        monitors.push({ index: b[o]!, width: v.getUint16(o + 1, true), height: v.getUint16(o + 3, true), primary: b[o + 5] !== 0 })
      }
      return { type: 'monitors', monitors }
    }
    case FrameType.Clipboard:
      return { type: 'clipboard', text: utf8.decode(b.subarray(1)) }
    case FrameType.Stats:
      if (b.length < 7) return null
      // 目标码率、档位上限是 0.7.0 加的；每帧的采集 / 编码耗时（0.1 ms 为单位）和标志位是 0.8.6 加的：老版本没有，按 0 算
      return {
        type: 'stats', fps: b[1]!, kbps: v.getUint16(2, true), cpu: b[4]!, rtt: v.getUint16(5, true),
        target: b.length >= 11 ? v.getUint16(7, true) : 0, max: b.length >= 11 ? v.getUint16(9, true) : 0,
        captureMs: b.length >= 13 ? v.getUint16(11, true) / 10 : 0, encodeMs: b.length >= 15 ? v.getUint16(13, true) / 10 : 0,
        flags: b.length >= 16 ? b[15]! : 0,
      }
    case FrameType.Status:
      if (b.length < 2) return null
      return { type: 'status', code: b[1]!, message: utf8.decode(b.subarray(2)) }
    case FrameType.Audio:
      if (b.length < 8) return null
      return { type: 'audio', timestamp: v.getUint32(1, true), codec: b[5]!, channels: b[6]!, data: b.subarray(7) }
    case FrameType.Ping:
      if (b.length < 5) return null
      return { type: 'ping', sequence: v.getUint32(1, true) }
    case FrameType.Transport:
      if (b.length < 3) return null
      return { type: 'transport', state: b[1]!, generation: b[2]!, detail: utf8.decode(b.subarray(3)) }
    case FrameType.Desktop: {
      // epoch(u16)、kind(u8)、flags(u8)、reason(u8)、fromTimestamp(u32)，共 10 字节；不认识的界面、原因原样留着
      if (b.length < 10) return null
      const flags = b[4]!
      return {
        type: 'desktop', epoch: v.getUint16(1, true), kind: b[3]!, reason: b[5]!, fromTimestamp: v.getUint32(6, true),
        see: (flags & DesktopFlags.See) !== 0, operate: (flags & DesktopFlags.Operate) !== 0,
        sas: (flags & DesktopFlags.Sas) !== 0, fresh: (flags & DesktopFlags.Fresh) !== 0, uac: (flags & DesktopFlags.UacPrompt) !== 0,
      }
    }
    case FrameType.Cursor:
      // 形状：kind(1)、id(u32)、hotX、hotY、width、height(u16)、PNG；位置：kind(2)、id(u32)、x、y(i16)、frameWidth、frameHeight(u16)、flags(u8)
      if (b[1] === CursorKind.Shape && b.length >= 14) {
        return {
          type: 'cursorShape', id: v.getUint32(2, true), hotX: v.getUint16(6, true), hotY: v.getUint16(8, true),
          width: v.getUint16(10, true), height: v.getUint16(12, true), png: b.subarray(14),
        }
      }
      if (b[1] === CursorKind.Position && b.length >= 15) {
        return {
          type: 'cursorPosition', id: v.getUint32(2, true), x: v.getInt16(6, true), y: v.getInt16(8, true),
          frameWidth: v.getUint16(10, true), frameHeight: v.getUint16(12, true),
          visible: (b[14]! & CursorFlags.Visible) !== 0, inVideo: (b[14]! & CursorFlags.InVideo) !== 0,
        }
      }
      return null
    default:
      return null
  }
}

function frame(type: number, size: number, fill?: (v: DataView, b: Uint8Array) => void): Uint8Array {
  const b = new Uint8Array(1 + size)
  b[0] = type
  fill?.(new DataView(b.buffer), b)
  return b
}

/** 剪贴板、文字一帧最多这么多 UTF-8 字节（与 C# RemoteFrames.MaxTextBytes 一致，Agent 收到更长的会整帧丢掉） */
export const MAX_TEXT_BYTES = 1 << 20

export function utf8Length(value: string): number {
  return utf8Encoder.encode(value).length
}

/** 超长时截断在字符边界上（不切断多字节字符） */
function text(type: number, value: string): Uint8Array {
  const bytes = utf8Encoder.encode(value)
  let length = bytes.length
  if (length > MAX_TEXT_BYTES) {
    length = MAX_TEXT_BYTES
    while (length > 0 && (bytes[length]! & 0xc0) === 0x80) length--
  }
  const b = new Uint8Array(1 + length)
  b[0] = type
  b.set(bytes.subarray(0, length), 1)
  return b
}

/** 控制端 → Agent */
export const encode = {
  mouseMove: (x: number, y: number) => frame(FrameType.MouseMove, 8, (v) => {
    v.setFloat32(1, x, true)
    v.setFloat32(5, y, true)
  }),
  /** button：浏览器 MouseEvent.button（0 左、1 中、2 右、3 后退、4 前进），与协议一致 */
  mouseButton: (button: number, down: boolean) => frame(FrameType.MouseButton, 2, (_, b) => {
    b[1] = button
    b[2] = down ? 1 : 0
  }),
  wheel: (dx: number, dy: number) => frame(FrameType.Wheel, 4, (v) => {
    v.setInt16(1, clamp16(dx), true)
    v.setInt16(3, clamp16(dy), true)
  }),
  key: (scanCode: number, down: boolean, modifiers = 0) => frame(FrameType.Key, 4, (v, b) => {
    v.setUint16(1, scanCode, true)
    b[3] = down ? 1 : 0
    b[4] = modifiers
  }),
  selectMonitor: (index: number) => frame(FrameType.SelectMonitor, 1, (_, b) => { b[1] = index }),
  setQuality: (preset: QualityPreset) => frame(FrameType.SetQuality, 1, (_, b) => { b[1] = preset }),
  /** 画质（被控端 0.8.6 起）：模式、最大宽高（0×0 = 原始）、帧率（0 = 30）、码率上限（0 = 这一档默认的）。老版本被控端不认识，直接忽略 */
  setVideo: (s: VideoSettings) => frame(FrameType.SetVideo, 8, (v, b) => {
    b[1] = s.mode
    v.setUint16(2, clampTo(s.maxWidth, 0xffff), true)
    v.setUint16(4, clampTo(s.maxHeight, 0xffff), true)
    b[6] = clampTo(s.fps, 255)
    v.setUint16(7, clampTo(s.maxKbps, 0xffff), true)
  }),
  requestKeyFrame: () => frame(FrameType.RequestKeyFrame, 0),
  specialKey: (id: SpecialKeyId) => frame(FrameType.SpecialKey, 1, (_, b) => { b[1] = id }),
  text: (value: string) => text(FrameType.Text, value),
  clipboard: (value: string) => text(FrameType.Clipboard, value),
  frameAck: (timestamp: number) => frame(FrameType.FrameAck, 4, (v) => v.setUint32(1, timestamp >>> 0, true)),
  releaseAll: () => frame(FrameType.ReleaseAll, 0),
  setAudio: (on: boolean) => frame(FrameType.SetAudio, 1, (_, b) => { b[1] = on ? 1 : 0 }),
  /** 对探测包的回应：序号原样带回去，被控端据此量线路的往返时间 */
  pong: (sequence: number) => frame(FrameType.Pong, 4, (v) => v.setUint32(1, sequence >>> 0, true)),
  setTransport: (transport: TransportKind) => frame(FrameType.SetTransport, 1, (_, b) => { b[1] = transport }),
  receiverReport: (r: ReceiverReport) => frame(FrameType.ReceiverReport, 9, (v, b) => {
    v.setUint16(1, clampTo(r.lossPermille, 1000), true)
    v.setUint16(3, clampTo(r.receivedKbps, 0xffff), true)
    v.setUint16(5, clampTo(r.jitterBufferMs, 0xffff), true)
    b[7] = clampTo(r.fps, 255)
    v.setUint16(8, clampTo(r.rttMs, 0xffff), true)
  }),
  /** 这边解码跟不上：请被控端每秒最多发几帧（0 = 不限）。老版本被控端不认识，直接忽略 */
  maxFps: (fps: number) => frame(FrameType.MaxFps, 1, (_, b) => { b[1] = clampTo(fps, 255) }),
  /** 这个页面能做什么（ViewerFeatures）：对端每次连上都说一遍。老版本被控端不认识，直接忽略 */
  viewerHello: (features: number) => frame(FrameType.ViewerHello, 1, (_, b) => { b[1] = clampTo(features, 255) }),
  /** 第 epoch 段的新画面已经画出来了（以后被控端据此才让那一段的点击过去）。老版本被控端不认识，直接忽略 */
  desktopSeen: (epoch: number) => frame(FrameType.DesktopSeen, 2, (v) => v.setUint16(1, epoch & 0xffff, true)),
}

function clampTo(n: number, max: number): number {
  return Number.isFinite(n) ? Math.max(0, Math.min(max, Math.round(n))) : 0
}

function clamp16(n: number): number {
  return Math.max(-32768, Math.min(32767, Math.round(n)))
}

/**
 * KeyboardEvent.code（物理键位，与输入法、键盘布局无关）→ Windows 扫描码（集合 1），0xE0xx 是扩展键。
 * 按物理键发送：对方电脑上用什么输入法、什么布局，就按那边的来；要输入中文用"文字"输入框。
 * 注意 Agent 用 SendInput 的扫描码注入：NumLock 是不带 0xE0 的 0x45；Pause 需要 E1 1D 45 三字节序列，扫描码表达不了，不支持。
 */
export const SCAN_CODES: Readonly<Record<string, number>> = {
  Escape: 0x01, Digit1: 0x02, Digit2: 0x03, Digit3: 0x04, Digit4: 0x05, Digit5: 0x06, Digit6: 0x07, Digit7: 0x08,
  Digit8: 0x09, Digit9: 0x0a, Digit0: 0x0b, Minus: 0x0c, Equal: 0x0d, Backspace: 0x0e, Tab: 0x0f,
  KeyQ: 0x10, KeyW: 0x11, KeyE: 0x12, KeyR: 0x13, KeyT: 0x14, KeyY: 0x15, KeyU: 0x16, KeyI: 0x17, KeyO: 0x18, KeyP: 0x19,
  BracketLeft: 0x1a, BracketRight: 0x1b, Enter: 0x1c, ControlLeft: 0x1d,
  KeyA: 0x1e, KeyS: 0x1f, KeyD: 0x20, KeyF: 0x21, KeyG: 0x22, KeyH: 0x23, KeyJ: 0x24, KeyK: 0x25, KeyL: 0x26,
  Semicolon: 0x27, Quote: 0x28, Backquote: 0x29, ShiftLeft: 0x2a, Backslash: 0x2b,
  KeyZ: 0x2c, KeyX: 0x2d, KeyC: 0x2e, KeyV: 0x2f, KeyB: 0x30, KeyN: 0x31, KeyM: 0x32,
  Comma: 0x33, Period: 0x34, Slash: 0x35, ShiftRight: 0x36, NumpadMultiply: 0x37, AltLeft: 0x38, Space: 0x39, CapsLock: 0x3a,
  F1: 0x3b, F2: 0x3c, F3: 0x3d, F4: 0x3e, F5: 0x3f, F6: 0x40, F7: 0x41, F8: 0x42, F9: 0x43, F10: 0x44,
  NumLock: 0x45, ScrollLock: 0x46,
  Numpad7: 0x47, Numpad8: 0x48, Numpad9: 0x49, NumpadSubtract: 0x4a, Numpad4: 0x4b, Numpad5: 0x4c, Numpad6: 0x4d,
  NumpadAdd: 0x4e, Numpad1: 0x4f, Numpad2: 0x50, Numpad3: 0x51, Numpad0: 0x52, NumpadDecimal: 0x53,
  IntlBackslash: 0x56, F11: 0x57, F12: 0x58,
  NumpadEnter: 0xe01c, ControlRight: 0xe01d, NumpadDivide: 0xe035, PrintScreen: 0xe037, AltRight: 0xe038,
  Home: 0xe047, ArrowUp: 0xe048, PageUp: 0xe049, ArrowLeft: 0xe04b, ArrowRight: 0xe04d, End: 0xe04f,
  ArrowDown: 0xe050, PageDown: 0xe051, Insert: 0xe052, Delete: 0xe053,
  MetaLeft: 0xe05b, MetaRight: 0xe05c, ContextMenu: 0xe05d,
}

export function scanCodeOf(code: string): number | undefined {
  return SCAN_CODES[code]
}

export function modifiersOf(e: { shiftKey: boolean; ctrlKey: boolean; altKey: boolean; metaKey: boolean }): number {
  return (e.shiftKey ? 1 : 0) | (e.ctrlKey ? 2 : 0) | (e.altKey ? 4 : 0) | (e.metaKey ? 8 : 0)
}

export interface Box { left: number; top: number; width: number; height: number }

/**
 * 画布按 object-fit: contain 显示：页面上的点 → 远端画面里的 0..1 坐标。落在上下 / 左右的黑边里返回 null。
 */
export function normalizePoint(clientX: number, clientY: number, box: Box, videoWidth: number, videoHeight: number): { x: number; y: number } | null {
  if (box.width <= 0 || box.height <= 0 || videoWidth <= 0 || videoHeight <= 0) return null
  const scale = Math.min(box.width / videoWidth, box.height / videoHeight)
  const shownW = videoWidth * scale
  const shownH = videoHeight * scale
  const left = box.left + (box.width - shownW) / 2
  const top = box.top + (box.height - shownH) / 2
  const x = (clientX - left) / shownW
  const y = (clientY - top) / shownH
  // 边缘留 1 个像素的余量（指针正好在最后一行 / 列上时，换算可能略大于 1）
  const ex = 1 / shownW
  const ey = 1 / shownH
  if (x < -ex || x > 1 + ex || y < -ey || y > 1 + ey) return null
  return { x: Math.min(1, Math.max(0, x)), y: Math.min(1, Math.max(0, y)) }
}

/**
 * {@link normalizePoint} 反过来：远端画面里的 0..1 坐标 → 页面上的点（同样按 object-fit: contain 算黑边）。
 * scale：画布上的 1 个像素在页面上是多少 CSS 像素。框或画面是空的时 null
 */
export function denormalizePoint(x: number, y: number, box: Box, videoWidth: number, videoHeight: number): { x: number; y: number; scale: number } | null {
  if (box.width <= 0 || box.height <= 0 || videoWidth <= 0 || videoHeight <= 0) return null
  const scale = Math.min(box.width / videoWidth, box.height / videoHeight)
  const shownW = videoWidth * scale
  const shownH = videoHeight * scale
  return { x: box.left + (box.width - shownW) / 2 + x * shownW, y: box.top + (box.height - shownH) / 2 + y * shownH, scale }
}

/**
 * 滚轮：浏览器的 delta（像素 / 行 / 页）→ Windows 的滚动量（120 为一格，向上 / 向右为正）。
 * 触控板的细碎滚动累积起来，攒够整数再发。
 */
export class WheelAccumulator {
  private x = 0
  private y = 0

  push(e: { deltaX: number; deltaY: number; deltaMode: number }): { dx: number; dy: number } | null {
    // 像素：Chrome / Edge 在 Windows 上一格约 100 像素；行：一格 3 行；页：一格算 3 格
    const unit = e.deltaMode === 1 ? 40 : e.deltaMode === 2 ? 360 : 1.2
    this.x += e.deltaX * unit
    this.y -= e.deltaY * unit
    const dx = Math.trunc(this.x)
    const dy = Math.trunc(this.y)
    if (dx === 0 && dy === 0) return null
    this.x -= dx
    this.y -= dy
    return { dx, dy }
  }
}

/** 从带 SPS 的 Annex B 关键帧里取 WebCodecs 的 codec 字符串（avc1.PPCCLL） */
export function codecFromAnnexB(data: Uint8Array): string | null {
  for (let i = 0; i + 3 < data.length; i++) {
    if (data[i] !== 0 || data[i + 1] !== 0 || data[i + 2] !== 1) continue
    const nal = i + 3
    if ((data[nal]! & 0x1f) === 7 && nal + 3 < data.length) {
      const hex = (n: number) => n.toString(16).padStart(2, '0').toUpperCase()
      return `avc1.${hex(data[nal + 1]!)}${hex(data[nal + 2]!)}${hex(data[nal + 3]!)}`
    }
    i = nal - 1
  }
  return null
}
