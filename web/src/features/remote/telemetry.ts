// 远程协助遥测（docs/DESIGN.md"远程协助遥测"）的数据类型：照着 src/PrivateChat.Contracts/RemoteTelemetry.cs 手写
// （生成的 schema.d.ts 里还没有这几个接口）。JSON 是 camelCase，枚举是字符串，时间是 ISO 字符串。
// 只有性能数字、硬件和驱动型号、出错的说明：不含屏幕内容、键盘输入、剪贴板、窗口标题、文件名、用户名。

import type { RemoteSessionMode } from '@/stores/remote'

/** 画质档位（RemoteVideoMode） */
export type TelemetryVideoMode = 'Auto' | 'Smooth' | 'Clear' | 'Original' | 'Custom'

/** 每秒一个样本的统计（samples = 0 时其余都是 0） */
export interface TelemetryStat { samples: number; mean: number; min: number; p10: number; p50: number; p90: number; max: number }

/** 被控端这台电脑的硬件和能力：连上服务器后上报 */
export interface AgentTelemetrySnapshot {
  agentVersion: string
  collectedAt: string
  /** 程序版本、显卡和驱动、显示器算出来的指纹：没变就不重新探测编码器 / 抓屏 */
  fingerprint: string
  os: TelemetryOs
  cpu: TelemetryCpu
  memoryBytes: number
  gpus: TelemetryGpu[]
  displays: TelemetryDisplay[]
  encoders: TelemetryEncoder[]
  capture: TelemetryCapture
  /** 程序跑在远程桌面（RDP）会话里 */
  remoteDesktopSession: boolean
  /** 探测时出的问题 */
  problems: string[]
}

export interface TelemetryOs { productName: string; displayVersion: string; build: number; revision: number; edition: string; is64Bit: boolean }
export interface TelemetryCpu { name: string; cores: number; threads: number; baseMhz: number }
/** outputs：接在这张卡上的显示器（\\.\DISPLAY1 这种名字） */
export interface TelemetryGpu { name: string; vendorId: number; deviceId: number; driverVersion: string; dedicatedMemoryBytes: number; software: boolean; outputs: string[] }
/** adapter：这块显示器接在哪张显卡上（显卡名），查不到是 null */
export interface TelemetryDisplay { deviceName: string; width: number; height: number; refreshHz: number; dpiScalePercent: number; primary: boolean; adapter: string | null }

/** 一个 H.264 编码器（Media Foundation）：软件的那个和各家显卡的硬件编码器 */
export interface TelemetryEncoder {
  name: string
  hardware: boolean
  vendorId: number
  activated: boolean
  async: boolean
  /** 它接受的码率控制方式：CBR / VBR / Quality / LowDelayVBR / …… */
  rateControlModes: string[]
  /** 能"按质量"编 */
  qualityMode: boolean
  /** 能逐帧给量化参数 */
  perFrameQp: boolean
  lowLatency: boolean
  accepts1080p: boolean
  accepts4k: boolean
  test: TelemetryEncodeTest | null
  error: string | null
}

/** 实际编一小段测试画面（系统内存里的 NV12，1920×1080，30 帧） */
export interface TelemetryEncodeTest { width: number; height: number; frames: number; framesOut: number; firstFrameMs: number; avgMs: number; p90Ms: number; bytes: number; error: string | null }

/** gdiNativeMs / gdiScaledMs：GDI 按原尺寸截主显示器一帧平均多久、缩到 1280×720 一帧多久 */
export interface TelemetryCapture { duplication: TelemetryDuplication[]; gdiNativeMs: number | null; gdiScaledMs: number | null; error: string | null }
/** Desktop Duplication 在这块显示器上能不能用 */
export interface TelemetryDuplication {
  output: string; adapter: string | null; ok: boolean; firstFrameMs: number | null; error: string | null
  /** 0.8.7 起：画面在动时每幅新画面多久（显卡缩放转 NV12 + 读回），按自动档最大的尺寸量；老版本没有 */
  frameMs?: number | null; frameP90Ms?: number | null; frameSize?: string | null
}

export type IceCandidateType = 'host' | 'srflx' | 'prflx' | 'relay'

export interface AgentDesktopTelemetry {
  normalSeconds?: number | null
  securePromptSeconds?: number | null
  lockScreenSeconds?: number | null
  signInSeconds?: number | null
  unknownSeconds?: number | null
  transitions?: number | null
  pauseReasons?: string[] | null
  unknownCauses?: string[] | null
  captureDeniedCount?: number | null
  lastCaptureProblem?: string | null
  displayWakeAttempts?: number | null
  inputDroppedCount?: number | null
}

export interface AgentConnectionTelemetry {
  agentMode?: 'service' | 'user' | null
  tlsMode?: 'system' | 'managed' | null
  wsReconnects?: number | null
  audioSeconds?: number | null
  firstFrameMs?: number | null
  /** 被控端到服务器的连接用的密钥交换（如 X25519MLKEM768）；http 地址是 'none'，没量到是 null */
  kex?: string | null
  /** 数据通道每次怎么断的（"closed:1001"、"error:ConnectionClosedPrematurely"，可带"（N 次）"） */
  wsCloses?: string[] | null
}

/** 中继码率控制：降过几次；该降、但线路空着所以没降几次（0.8.18 起） */
export interface AgentRelayRateTelemetry {
  decreases?: number | null
  idleHolds?: number | null
}

export interface ViewerDesktopTelemetry {
  pauseCount?: number | null
  pausedMs?: number | null
  pauseReasons?: string[] | null
  lockScreenSeconds?: number | null
  securePromptSeconds?: number | null
}

export interface PublisherAttemptTelemetry {
  attempt: number
  outcome: 'connected' | 'failed' | 'cancelled' | 'pending'
  strategy: 'all' | 'relay' | 'unknown'
  totalMs: number
  iceConfigMs: number | null
  gatherMs: number | null
  publishMs: number | null
  handshakeMs: number | null
  localCandidateType: IceCandidateType | null
  remoteCandidateType: IceCandidateType | null
  failureStage?: 'iceConfig' | 'gather' | 'publish' | 'handshake' | null
  error?: string | null
}

export interface ViewerFastAttemptTelemetry {
  attempt: number
  outcome: 'firstFrame' | 'failed' | 'cancelled' | 'pending'
  totalMs: number
  publisherWaitMs: number | null
  pullToFirstFrameMs: number | null
  gatherMs?: number | null
  localCandidateType?: IceCandidateType | null
  remoteCandidateType?: IceCandidateType | null
  failureReason?: string | null
  /** 0.8.22 起：从开始拉流起到交回 answer、ICE 连上、DTLS 握完、收到第一个画面包各用了多久 */
  answerMs?: number | null
  iceMs?: number | null
  connectedMs?: number | null
  firstPacketMs?: number | null
  /** 0.8.22 起：到出第一帧（没出就是到失败 / 取消）为止的画面包、丢包、字节、重发请求、关键帧请求（PLI + FIR）、解出的帧、到 SFU 的往返 */
  packets?: number | null
  packetsLost?: number | null
  bytes?: number | null
  nacks?: number | null
  plis?: number | null
  framesDecoded?: number | null
  rttMs?: number | null
}

export interface ViewerStartupTelemetry {
  requestToFirstFrameMs: number | null
  connectToFirstFrameMs: number | null
  firstFrameLine: 'relay' | 'realtime' | null
  attempts: ViewerFastAttemptTelemetry[]
}

export interface ViewerPlaybackTelemetry {
  fastFramesDecoded: number | null
  fastFramesDropped: number | null
  fastNackRequests: number | null
  fastRetransmittedPackets: number | null
  fastDecodeMs: TelemetryStat | null
  relayDecodeQueue: TelemetryStat | null
  relaySkippedUntilKey: number | null
}

/** 一次远程里被控端这边的汇总：每 60 秒一次（final = false），结束时一次 */
export interface AgentSessionTelemetry {
  agentVersion: string
  final: boolean
  videoSeconds: number
  relaySeconds: number
  realtimeSeconds: number
  /** 现在用的编码器、是不是按质量编、怎么截屏 */
  encoder: string
  qualityMode: boolean
  capture: string
  settings: TelemetrySettingsUse[]
  sizes: TelemetrySizeUse[]
  sentFps: TelemetryStat
  sentKbps: TelemetryStat
  targetKbps: TelemetryStat
  captureMs: TelemetryStat
  encodeMs: TelemetryStat
  cpuPercent: TelemetryStat
  rttMs: TelemetryStat
  cpuBoundSeconds: number
  secureDesktopSeconds: number
  autoNetworkSteps: number
  autoCpuSteps: number
  autoCpuUndos: number
  keyFramesRequested: number
  stalls: number
  relaySendDrops: number
  maxFpsCaps: number
  minMaxFps: number
  lineConnects: number
  lineFailures: number
  lineProblems: string[]
  desktop?: AgentDesktopTelemetry | null
  connection?: AgentConnectionTelemetry | null
  relayRate?: AgentRelayRateTelemetry | null
  publisherAttempts?: PublisherAttemptTelemetry[] | null
  /** 快速线路上控制端每秒的回报；没走快速线路时是 null */
  lossPermille: TelemetryStat | null
  receivedKbps: TelemetryStat | null
  jitterBufferMs: TelemetryStat | null
  viewerFps: TelemetryStat | null
  errors: string[]
}

export interface TelemetrySettingsUse { mode: TelemetryVideoMode; maxWidth: number; maxHeight: number; fps: number; maxKbps: number; seconds: number }
export interface TelemetrySizeUse { width: number; height: number; seconds: number }

/** 一次远程里控制端浏览器这边的汇总（看到的才是用户觉得卡不卡）：每 60 秒一次，结束 / 关页面时再一次 */
export interface ViewerSessionTelemetry {
  final: boolean
  browser: string
  platform: string
  screenWidth: number
  screenHeight: number
  devicePixelRatio: number
  hardwareConcurrency: number
  seconds: number
  relaySeconds: number
  realtimeSeconds: number
  decodedFps: TelemetryStat
  /** 该有画面却超过 500 ms 没出新帧算一次卡住：次数、最长一次、加起来多久 */
  freezes: number
  longestFreezeMs: number
  freezeMsTotal: number
  keyFrameRequests: number
  maxFpsCaps: number
  minMaxFps: number
  realtimeReconnects: number
  lineProblems: string[]
  desktop?: ViewerDesktopTelemetry | null
  relayReconnects?: number | null
  audioSeconds?: number | null
  /** 浏览器到服务器的连接用的密钥交换，取值同 AgentConnectionTelemetry.kex */
  kex?: string | null
  lines?: ViewerLinesTelemetry | null
  network?: ViewerNetworkTelemetry | null
  startup?: ViewerStartupTelemetry | null
  playback?: ViewerPlaybackTelemetry | null
  /** 页面在前台、连着对方的累计秒数（seconds 连后台的也算；解码帧率、卡住只在前台看）。2026-12-12 起，老页面没有 */
  visibleSeconds?: number | null
  /** 这次远程里这个标签页加载了几次（刷新后接着同一次远程 +1）。2026-12-12 起 */
  pageLoads?: number | null
  /** 标准线路上对方电脑连续 5 秒以上什么都没发过来的次数、最长一次。2026-12-12 起 */
  quiet?: ViewerQuietTelemetry | null
  /** pageLoads 里每次重新加载的原因计数。2026-12-12 起 */
  reloadReasons?: ViewerReloadReasons | null
  jitterBufferMs: TelemetryStat | null
  lossPermille: TelemetryStat | null
  errors: string[]
}

/** 管理员看的：这台电脑的硬件和能力（没报过是 null），加上最近几次有遥测的远程（新的在前） */
export interface DeviceTelemetryDto {
  deviceId: string
  deviceName: string
  reportedAt: string | null
  snapshot: AgentTelemetrySnapshot | null
  sessions: SessionTelemetryDto[]
  recentUpdate?: RecentUpdateDto | null
}

export interface RecentUpdateDto {
  checkedAt: string
  receivedAt: string
  source: 'auto' | 'manual'
  currentVersion: string
  targetVersion: string | null
  state: 'checking' | 'available' | 'downloading' | 'verifying' | 'restarting' | 'current' | 'busy' | 'postponed' |
    'cancelled' | 'failed' | 'noManifest' | 'unavailable'
  elapsedMs: number
  failureStage: 'check' | 'download' | 'verify' | 'install' | null
  errorCode: 'network' | 'timeout' | 'integrity' | 'signature' | 'permission' | 'storage' | 'launch' | 'invalidManifest' | 'server' | 'unknown' | null
  confirmedAt: string | null
}

/** 一次远程：会话本身的记录，加上被控端、控制端各自报的汇总（哪边没报过就是 null） */
export interface SessionTelemetryDto {
  sessionId: string
  startedAt: string
  endedAt: string | null
  endReason: string | null
  mode: RemoteSessionMode
  controllerName: string
  /** 因一端缺席而结束（endReason 是 disconnected）时缺的是哪一端，以及缺席了多少毫秒；别的结束方式、旧数据是 null */
  endMissing?: 'controller' | 'agent' | 'both' | null
  endAbsentMs?: number | null
  updatedAt: string
  agent: AgentSessionTelemetry | null
  viewer: ViewerSessionTelemetry | null
}

/**
 * 控制端的线路（0.8.18 起）：开始时用的哪条（用户上次的选择）、菜单里手动切了几次、在"没接上"的提示上点"用标准线路"几次、
 * 快速线路每次出了画面之后撑了多久（每段一个样本）、中继连接每次断开的关闭码（"1006"，不是正常关闭的写"1006 非正常"）
 */
export interface ViewerLinesTelemetry {
  initial?: 'relay' | 'realtime' | null
  toRealtime?: number | null
  toRelay?: number | null
  overlayToRelay?: number | null
  fastSegmentMs?: TelemetryStat | null
  relayCloses?: string[] | null
}

/** 标准线路上"对方暂时没响应"：几次、最长一次从最后收到帧起多少毫秒 */
export interface ViewerQuietTelemetry {
  count?: number | null
  longestMs?: number | null
}

/** 这个标签页为什么被重新加载：点了更新 / 旧分片自动刷新 / 登录过期重新验证 / 不是我们发起的（用户自己刷新、浏览器恢复等） */
export interface ViewerReloadReasons {
  update?: number | null
  staleChunk?: number | null
  reauth?: number | null
  other?: number | null
}

/** 控制端浏览器的网络（0.8.18 起）：开始时 navigator.connection 报的类型、估计带宽和往返，之后变了几次、断网几次 */
export interface ViewerNetworkTelemetry {
  effectiveType?: 'slow-2g' | '2g' | '3g' | '4g' | null
  downlinkKbps?: number | null
  rttMs?: number | null
  changes?: number | null
  offline?: number | null
}

/**
 * 一台电脑的连接记录里的一条。source = 'server'：服务器自己记的（online / offline）；'agent'：被控端事后补传的
 * （connect / disconnect / update）。at 是事发时间（被控端的事件用它自己的钟），receivedAt 是服务器存下的时间。
 * outcome / stage / error 的取值见 connectionLog.ts；新版本可能多出认不得的值，所以都按字符串收。
 */
export interface ConnectionEventDto {
  source: 'server' | 'agent' | (string & {})
  kind: 'online' | 'offline' | 'connect' | 'disconnect' | 'update' | (string & {})
  at: string
  receivedAt: string
  outcome: string
  stage: string | null
  error: string | null
  /** SocketError 名、HTTP 状态码或异常类型名 */
  code: string | null
  /** offline / disconnect：这次连了多久；connect：这次尝试花了多久；update：下载花了多久 */
  durationMs: number | null
  bytes: number | null
  totalBytes: number | null
  /** 'bundled'（内置 TLS）/ 'system'（Windows 的 TLS） */
  transport: string | null
  /** 第几次重连；0 = 不是重连 */
  attempt: number | null
  agentVersion: string | null
  /** 连续几次一样的事合成了一条（现在只有被控端的连接失败）：一共几次；没有或 1 = 就一次 */
  count?: number | null
  /** 合并的条目里最后一次的事发时间（at 是第一次） */
  lastAt?: string | null
}

/** GET /api/telemetry/devices/{deviceId}/connections：新的在前 */
export interface DeviceConnectionLogDto {
  deviceId: string
  events: ConnectionEventDto[]
}
