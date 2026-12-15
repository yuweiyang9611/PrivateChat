import {
  codecFromAnnexB, encode, Features, legacyQualityOf, parseAgentFrame, StatusCode, Transport, TransportState, ViewerFeatures,
  type CursorFrame, type DesktopState, type MonitorInfo, type QualityPreset, type VideoSettings,
} from './protocol'
import { DesktopSeenTracker } from './desktopSeen'
import { FastLineAdvisor, type FastLineSuggestionReason } from './fastLineAdvisor'
import { RemoteAudio } from './RemoteAudio'
import { diagnosticNote } from './viewerStartup'
import { RemoteRealtime, pageVisible, realtimeSupported, type LineReasonKind, type RealtimeInfo } from './RemoteRealtime'
import { FrameRateGovernor } from './FrameRateGovernor'
import type { ViewerState, ViewerTelemetry } from './viewerTelemetry'

/** 浏览器能不能解 H.264：要 WebCodecs（Chrome / Edge 94+、Safari 16.4+、Firefox 130+） */
export function webCodecsSupported(): boolean {
  return typeof VideoDecoder !== 'undefined' && typeof EncodedVideoChunk !== 'undefined'
}

export type LinkState = 'connecting' | 'waiting-agent' | 'streaming' | 'reconnecting' | 'closed'

/**
 * target：被控端按网络状况定的码率上限；max：当前画质档位的上限（老版本被控端两个都是 0）。
 * captureMs / encodeMs：对方电脑上每帧采集、编码平均花多久；flags：StatsFlags（这三个 0.8.6 起才有，老版本是 0）。
 * fpsCap：这边请对方每秒最多发几帧（MaxFps，中继线路上这边解码跟不上时才有），0 = 没限
 */
export interface RemoteStats {
  fps: number; kbps: number; cpu: number; rtt: number; decoded: number; target: number; max: number
  captureMs: number; encodeMs: number; flags: number; fpsCap: number
}

/** 声音的状态：off 没开；playing 在放；blocked 浏览器要先点一下页面才让出声；unsupported 这个浏览器放不了 */
export type AudioState = 'off' | 'playing' | 'blocked' | 'unsupported'

/**
 * 画面和声音现在走哪条线路：relay 经我们的服务器中继（标准线路）；realtime 经 Cloudflare Realtime（快速线路）；
 * connecting 选的是快速线路，但它还没接上（或者出了问题、正在重新接）——这期间没有画面，不拿中继的顶上。
 */
export type LineState = 'relay' | 'connecting' | 'realtime'

/**
 * 快速线路出了什么问题。原因一直留到出画面、用户切线路或对方重新连上：重试期间不撤掉
 * （弱网上一次握手十几秒，用户得知道上次为什么没接上、现在在第几次重试）。
 * - reason / kind：最近一次失败的原因（中文原文）和种类（页面按种类翻译，没有种类就照原文）
 * - phase：waiting 等着下一次自动重试；trying 自动重试已经发出去、正在接；manual 用户点了"重试"、正在接；
 *   stopped 自动重试用完了，等用户点重试或者切到标准线路
 * - attempt / max：第几次自动重试、一共几次（waiting、trying 时有意义）
 * - retrying：还在自己重新接（= phase 不是 stopped）
 */
export interface LineProblem {
  reason: string
  kind?: LineReasonKind
  retrying: boolean
  phase: 'waiting' | 'trying' | 'manual' | 'stopped'
  attempt: number
  max: number
}

/** 快速线路出问题后隔多久重新接一次（接的还是这条线路）。都试完还不行就停下来，等用户决定 */
const REALTIME_RETRY_DELAYS_MS = [300, 2_000, 5_000, 10_000, 15_000]
/** 让被控端接快速线路，这么久没有回音就算了 */
const REALTIME_REQUEST_TIMEOUT_MS = 30_000
/**
 * 对方电脑在的时候约每 0.5 秒发一个 Ping、每秒一个 Stats（锁屏、安全桌面时也照发），所以中继上这么久什么都没收到，
 * 就是它那边的网络断了——服务器要等 90 秒才判它掉线，这期间画面只是不动（本地画指针以后静止画面每秒约 1 帧，看不出来）
 */
export const PEER_QUIET_MS = 5_000

export interface RemoteClientEvents {
  state: (s: LinkState) => void
  config: (c: { width: number; height: number; fps: number; monitor: number; features: number }) => void
  monitors: (m: MonitorInfo[]) => void
  stats: (s: RemoteStats) => void
  status: (code: number, message: string) => void
  clipboard: (text: string) => void
  /** 服务器以 4001 / 4000 关闭：会话结束 / 在别处打开了 */
  ended: (why: 'ended' | 'replaced') => void
  unsupported: () => void
  audio: (s: AudioState) => void
  /** 线路的状态变了。线路只由用户切；快速线路出了问题时带着 problem，页面据此提示用户 */
  line: (s: LineState, problem?: LineProblem) => void
  /** 对方电脑现在在哪种界面上、为什么停了（被控端装成系统服务后才有；这边连上时说过 ViewerHello 才发） */
  desktop: (d: DesktopState) => void
  desktopSeen: (epoch: number) => void
  /**
   * 对方电脑的鼠标指针（本地画指针：被控端 0.8.21 起，这边说了 LocalCursor 才发）：形状、位置。
   * null：对端换了一条连接或者走了，之前收到的形状、位置都作废（它会从头再发）
   */
  cursor: (f: CursorFrame | null) => void
  /**
   * 对方电脑在中继上已经静了几秒（≥ 5，每秒更新一次）；0 = 又收到了它的帧，或者不再算了（页面进了后台、断了、画面换到快速线路上）。
   * 只是提示：不重连、不换线路、不结束会话
   */
  quiet: (seconds: number) => void
  /** 快速线路持续实际高丢包或卡顿时给出一次性的手动切线建议；恢复、切线或暂停时传 null 收起 */
  lineSuggestion: (reason: FastLineSuggestionReason | null) => void
}

/**
 * 控制端的数据面：连 /ws/remote/{id}/controller，H.264 关键帧 / 增量帧喂给 WebCodecs，解出来画到 canvas；
 * 每解出一帧回一个 FrameAck、收到探测包回 Pong（Agent 据此估网络能传多快，网络慢时自动降码率，延迟不累积）。
 * 声音（Opus）交给 {@link RemoteAudio} 播放。
 * 断线自动重连（会话是否结束由页面根据 SignalR 判断后调用 close）。
 * 快速线路：被控端支持时（VideoConfig 的功能位），可以让画面和声音改经 Cloudflare Realtime 过来（{@link RemoteRealtime}），
 * 画到同一块 canvas 上；键鼠、剪贴板这些仍走这条 WebSocket。走哪条线路由用户选，两条线路之间不自动换：
 * 选了快速线路就只用它，接不上、中途断了都只是重新接它并提示用户，不拿中继的画面顶上。
 * 遥测（{@link ViewerTelemetry}，由页面传进来、跨重连和接手留着）：每画一帧、要关键帧、请对方少发、线路出问题、解码出错时各记一笔，每秒给一次状态。
 */
export class RemoteClient {
  private ws: WebSocket | null = null
  private decoder: VideoDecoder | null = null
  private codec = ''
  private needKey = true
  private lastKeyRequest = 0
  private closed = false
  private retry = 0
  private openedBefore = false
  private retryTimer: number | undefined
  private statsTimer: number | undefined
  /** 中继线路上这边解码跟不上时，请被控端少发几帧（见 FrameRateGovernor） */
  private readonly governor = new FrameRateGovernor()
  private governorTimer: number | undefined
  private probeTimer: number | undefined
  /** 量主线程排队多久：往自己的消息队列里投一条，看它等了多久才轮到 */
  private readonly probeChannel = new MessageChannel()
  private decodedThisSecond = 0
  private decodedLastSecond = 0
  private readonly ctx: CanvasRenderingContext2D | null
  private viewerFeatures = 0
  private readonly seen = new DesktopSeenTracker(epoch => {
    if (this.send(encode.desktopSeen(epoch))) this.on.desktopSeen?.(epoch)
  })
  private quality: QualityPreset | null = null
  /** 选过的画质（SetVideo）；只用老的两档（老被控端）时是 null */
  private video: VideoSettings | null = null
  private monitor: number | null = null
  private wantAudio = false
  private audio: RemoteAudio | null = null
  private features = 0
  private wantRealtime = false
  private realtime: RemoteRealtime | null = null
  private realtimeGeneration = -1
  /** 已经让被控端去接快速线路，还在等它回话 */
  private realtimeAsked = false
  /** 若被控端抢在 VideoConfig 前就发布了快速线路，暂存代数等 applyTransport 立刻接手 */
  private pendingRealtimeGeneration: number | null = null
  private realtimeFailures = 0
  private realtimeTimer: number | undefined
  private realtimeInfoPrefetch: { at: number; promise: Promise<RealtimeInfo | null> } | null = null
  private reportTimer: number | undefined
  private line: LineState = 'relay'
  /** 快速线路最近一次的问题（见 LineProblem）。出画面、用户切线路、对方重新连上时清掉 */
  private problem: LineProblem | null = null
  private fps = 0
  private shownMonitor = -1
  /** 最近一次从中继收到对方电脑的帧（任何一种）的时刻；重新开始算静默时也从这一刻起算（给足 5 秒） */
  private lastHeardAt = 0
  /** 上一秒在不在算静默（见 quietWatchable）：从不算变成算的那一秒重新起算，后台回来、断了又连上不会马上误报 */
  private quietWatching = false
  /** 正在提示"对方暂时没响应"：从哪一刻（最后收到帧）静下来的；没在提示是 null */
  private quietSince: number | null = null
  private readonly fastAdvisor = new FastLineAdvisor()
  private lastLineSuggestion: FastLineSuggestionReason | null = null
  private statusPaused = false
  private desktopPaused = false
  width = 0
  height = 0
  peer = false

  private readonly sessionId: string
  private readonly canvas: HTMLCanvasElement
  private readonly on: Partial<RemoteClientEvents>
  private readonly telemetry: ViewerTelemetry | null

  constructor(sessionId: string, canvas: HTMLCanvasElement, on: Partial<RemoteClientEvents>, telemetry: ViewerTelemetry | null = null) {
    this.sessionId = sessionId
    this.canvas = canvas
    this.on = on
    this.telemetry = telemetry
    this.ctx = canvas.getContext('2d', { alpha: false })
    document.addEventListener('visibilitychange', this.onVisibility)
    this.probeChannel.port1.onmessage = (e: MessageEvent<number>) => {
      const now = performance.now()
      this.governor.probe(now, now - e.data, this.decoder?.decodeQueueSize ?? 0)
    }
  }

  /** 遥测看的状态：页面在不在前台、连没连着对方、画面在哪条线路上 */
  private get viewerState(): ViewerState {
    return { visible: pageVisible(), connected: this.peer && !this.closed, line: this.line }
  }

  /** 状态变了：马上告诉遥测（页面进了后台、断线、换线路的那段时间不算卡住） */
  private noteState(): void {
    // 关了以后就不记了（时长停在关的那一刻，见 close）
    if (!this.closed) this.telemetry?.update(performance.now(), this.viewerState)
  }

  /** 页面回到前台：在后台时没去接（重新接）的快速线路，现在接；在后台时的帧率判断不作数，先缓一缓 */
  private readonly onVisibility = (): void => {
    this.noteState()
    // 后台时定时器被浏览器压着、帧也可能攒着没处理：回来重新给足 5 秒，不拿后台那段算静默
    const now = performance.now()
    this.restartQuiet(now)
    this.syncLineSuggestion(this.fastAdvisor.onVisibilityChange(now, pageVisible()))
    if (!pageVisible()) return
    this.governor.hold(now, 2000)
    this.requestRealtime()
  }

  private get isPaused(): boolean {
    return this.statusPaused || this.desktopPaused
  }

  private get fastAdvisorEligible(): boolean {
    return !this.closed && this.peer && this.line === 'realtime' && pageVisible() && !this.isPaused
  }

  private syncLineSuggestion(next: FastLineSuggestionReason | null): void {
    if (next === this.lastLineSuggestion) return
    this.lastLineSuggestion = next
    this.on.lineSuggestion?.(next)
  }

  /** 用户手动忽略快速线路的切线建议：本连接不再提示 */
  dismissLineSuggestion(): void {
    this.syncLineSuggestion(this.fastAdvisor.dismiss())
  }

  connect(): void {
    if (this.closed || this.ws) return
    this.telemetry?.startup.connecting(performance.now())
    const proto = location.protocol === 'https:' ? 'wss' : 'ws'
    const ws = new WebSocket(`${proto}://${location.host}/ws/remote/${this.sessionId}/controller`)
    ws.binaryType = 'arraybuffer'
    this.ws = ws
    this.on.state?.(this.retry === 0 ? 'connecting' : 'reconnecting')
    ws.onopen = () => {
      if (this.ws !== ws || this.closed) return
      if (this.openedBefore) this.telemetry?.relayReconnected()
      this.openedBefore = true
      this.retry = 0
      this.restartQuiet(performance.now())
    }
    ws.onmessage = (e: MessageEvent) => {
      if (typeof e.data === 'string') this.onNotice(e.data)
      else {
        // 文本是服务器的通知；二进制的才是对方电脑发来的
        this.heard(performance.now())
        this.onFrame(e.data as ArrayBuffer)
      }
    }
    ws.onclose = (e: CloseEvent) => {
      if (this.ws !== ws) return
      this.telemetry?.startup.finish(performance.now(), 'cancelled')
      this.ws = null
      this.peer = false
      this.statusPaused = false
      this.desktopPaused = false
      this.restartQuiet(performance.now())
      this.syncLineSuggestion(this.fastAdvisor.onLineInactive())
      if (e.code === 4001 || e.code === 4000) {
        this.close()
        this.on.state?.('closed')
        this.on.ended?.(e.code === 4000 ? 'replaced' : 'ended')
        return
      }
      if (this.closed) return
      this.noteState()
      this.telemetry?.relayClosed(e.code, e.wasClean)
      this.telemetry?.relayDropped()
      this.on.state?.('reconnecting')
      const delay = Math.min(5000, 500 * 2 ** this.retry++)
      this.retryTimer = window.setTimeout(() => this.connect(), delay)
    }
    window.clearInterval(this.statsTimer)
    this.statsTimer = window.setInterval(() => {
      this.decodedLastSecond = this.decodedThisSecond
      this.decodedThisSecond = 0
      if (this.peer && !this.onFastLine && pageVisible() && this.decoder?.state === 'configured') {
        this.telemetry?.relayQueue(this.decoder.decodeQueueSize)
      }
      this.telemetry?.tick(performance.now(), this.viewerState)
      this.checkQuiet(performance.now())
    }, 1000)
    window.clearInterval(this.governorTimer)
    this.governorTimer = window.setInterval(() => this.govern(), 500)
    window.clearInterval(this.probeTimer)
    this.probeTimer = window.setInterval(() => {
      if (this.peer && !this.onFastLine && pageVisible()) this.probeChannel.port2.postMessage(performance.now())
    }, 100)
  }

  /** 中继线路上看看这边跟不跟得上；跟不上就请被控端每秒少发几帧，一直很轻松再放开（页面在后台时不看） */
  private govern(): void {
    if (!this.peer || this.onFastLine || !pageVisible()) return
    const cap = this.governor.tick(performance.now(), this.fps)
    if (cap !== null) {
      this.send(encode.maxFps(cap))
      this.telemetry?.maxFps(cap)
    }
  }

  /**
   * 现在要不要算对方静了多久：中继连着、对方在、页面在前台、画面不在快速线路上（标准线路，或者选了快速线路还在等它接通的时候——
   * 这时 Ping、Stats 照样从中继来；快速线路出着画面时它自己会看收不收得到画面）
   */
  private get quietWatchable(): boolean {
    return !this.closed && !!this.ws && this.peer && pageVisible() && this.line !== 'realtime'
  }

  /** 收到了对方电脑的一帧：静默到此为止 */
  private heard(now: number): void {
    this.lastHeardAt = now
    this.endQuiet(now)
  }

  /** 每秒看一次。刚开始算（上一秒还不算）的这一秒只起个头，从现在起再等满 5 秒 */
  private checkQuiet(now: number): void {
    if (!this.quietWatchable) {
      this.quietWatching = false
      this.endQuiet(now)
      return
    }
    if (!this.quietWatching) {
      this.quietWatching = true
      this.lastHeardAt = now
      return
    }
    const ms = now - this.lastHeardAt
    if (ms < PEER_QUIET_MS) return
    const started = this.quietSince === null
    this.quietSince = this.lastHeardAt
    this.telemetry?.peerQuiet(ms, started)
    this.on.quiet?.(Math.floor(ms / 1000))
  }

  /** 后台回到前台、中继重连、对端重新连上、画面换了线路：正在提示的收掉，从现在起重新给足 5 秒 */
  private restartQuiet(now: number): void {
    this.endQuiet(now)
    this.lastHeardAt = now
    this.quietWatching = this.quietWatchable
  }

  private endQuiet(now: number): void {
    if (this.quietSince === null) return
    this.telemetry?.peerQuiet(now - this.quietSince, false)
    this.quietSince = null
    this.on.quiet?.(0)
  }

  close(): void {
    if (!this.closed) {
      this.endQuiet(performance.now())
      this.telemetry?.stop(performance.now())
    }
    this.closed = true
    this.peer = false
    this.statusPaused = false
    this.desktopPaused = false
    this.syncLineSuggestion(this.fastAdvisor.onLineInactive())
    document.removeEventListener('visibilitychange', this.onVisibility)
    window.clearTimeout(this.retryTimer)
    window.clearInterval(this.statsTimer)
    window.clearInterval(this.governorTimer)
    window.clearInterval(this.probeTimer)
    this.probeChannel.port1.close()
    this.probeChannel.port2.close()
    const ws = this.ws
    this.ws = null
    if (ws && ws.readyState <= WebSocket.OPEN) ws.close(1000)
    if (this.decoder && this.decoder.state !== 'closed') this.decoder.close()
    this.decoder = null
    this.dropRealtime()
    this.realtimeInfoPrefetch = null
    this.audio?.close()
    this.audio = null
  }

  /** 发一帧；鼠标移动在发送缓冲积压时丢掉（键盘、点击照发） */
  send(frame: Uint8Array, droppable = false): boolean {
    const ws = this.ws
    if (!ws || ws.readyState !== WebSocket.OPEN || !this.peer) return false
    if (droppable && ws.bufferedAmount > 256 * 1024) return false
    ws.send(frame)
    return true
  }

  /**
   * 选画质。连上之前调也行：先记着，对方连上来时发（见 onNotice）。
   * 新被控端认 SetVideo、不理后面那条 SetQuality；老被控端（0.8.5 及以前）不认识 SetVideo，按 SetQuality 用最接近的一档
   */
  setVideo(s: VideoSettings): void {
    this.video = { ...s }
    this.quality = legacyQualityOf(s)
    this.sendVideo()
  }

  /** 老被控端的两档画质（工具栏上只给老被控端显示这个）：之后只发 SetQuality */
  setQuality(q: QualityPreset): void {
    this.video = null
    this.quality = q
    this.send(encode.setQuality(q))
  }

  private sendVideo(): void {
    if (this.video) this.send(encode.setVideo(this.video))
    if (this.quality !== null) this.send(encode.setQuality(this.quality))
  }

  selectMonitor(index: number): void {
    this.monitor = index
    this.send(encode.selectMonitor(index))
  }

  /** 要不要听对方电脑的声音。关掉时被控端就不采集了（不占流量） */
  setAudio(on: boolean): void {
    this.wantAudio = on
    if (this.onFastLine) {
      // 选的是快速线路：声音也只从那边来（还没接上时先记着，接上了再放）
      this.realtime?.setAudio(on)
      if (!on) this.on.audio?.('off')
      this.send(encode.setAudio(on))
      return
    }
    if (!on) {
      this.audio?.close()
      this.audio = null
      this.on.audio?.('off')
    } else if (!this.audio && !this.closed) {
      const audio = new RemoteAudio()
      if (this.telemetry) audio.onPlayed = ms => this.telemetry?.audioPlayed(ms)
      audio.onState = (blocked) => {
        if (this.audio === audio) this.on.audio?.(blocked ? 'blocked' : 'playing')
      }
      audio.onUnsupported = () => {
        if (this.audio !== audio) return
        audio.close()
        this.audio = null
        this.wantAudio = false
        this.send(encode.setAudio(false))
        this.on.audio?.('unsupported')
      }
      this.audio = audio
      this.on.audio?.(audio.blocked ? 'blocked' : 'playing')
    }
    this.send(encode.setAudio(on))
  }

  /** 在点击 / 按键的处理函数里调：浏览器要有过用户操作才让页面出声 */
  resumeAudio(): void {
    this.audio?.resume()
    this.realtime?.resumeAudio()
  }

  /** 测试用：已经排上去播放的声音采样点数、最近一块的峰值 */
  get audioProgress(): { scheduled: number; peak: number } {
    if (this.onFastLine) return { scheduled: this.realtime?.scheduled ?? 0, peak: this.realtime?.peak ?? 0 }
    return { scheduled: this.audio?.scheduled ?? 0, peak: this.audio?.peak ?? 0 }
  }

  // ---- 快速线路 ----

  /** 被控端和这个浏览器都能走快速线路 */
  get realtimeAvailable(): boolean {
    return (this.features & Features.Realtime) !== 0 && realtimeSupported()
  }

  /**
   * 这次远程的画面和声音只从快速线路来：用户选了它，而且被控端和这个浏览器都支持。
   * 线路不自动换——这条线路没接上、出了问题的时候也不解、不画、不放中继上的画面和声音。
   */
  private get onFastLine(): boolean {
    return this.wantRealtime && this.realtimeAvailable
  }

  /**
   * 画面和声音走哪条线路，由用户定。选快速线路时（被控端支持的话）只用它：接上之前没有画面；
   * 接不上、中途断了就重新接这条线路并在 line 事件里带上原因，要不要切到标准线路由用户决定。
   */
  setTransport(realtime: boolean): void {
    this.wantRealtime = realtime
    this.realtimeFailures = 0
    this.problem = null
    this.applyTransport()
  }

  /** 手动重试跳过剩余等待，正在进行的握手继续用原来那次。 */
  retryRealtime(): void {
    if (!this.onFastLine || this.closed || !this.peer || !pageVisible() || this.realtime || this.realtimeAsked) return
    window.clearTimeout(this.realtimeTimer)
    this.realtimeTimer = undefined
    this.realtimeFailures = 0
    this.telemetry?.realtimeRetried()
    // 上次的原因留着，只是换成"正在重新连接"：这一轮接上或再失败之前，用户仍然看得到为什么
    if (this.problem) this.showProblem({ ...this.problem, retrying: true, phase: 'manual' })
    this.requestRealtime()
  }

  private reportViewerFeatures(): void {
    if (!this.peer) return
    // 快速线路必须能辨认一幅实际送去显示的新帧。只会轮询播放位置的旧浏览器继续用暂停遮罩。
    const canAck = !this.onFastLine || typeof HTMLVideoElement.prototype.requestVideoFrameCallback === 'function'
    // 鼠标指针这边自己画（LocalCursor）：被控端支持的话不再把指针画进画面，改发形状和位置
    const features = ViewerFeatures.FollowsDesktop | ViewerFeatures.LocalCursor | (canAck ? ViewerFeatures.AcksDesktop : 0)
    if (features === this.viewerFeatures) return
    this.viewerFeatures = features
    this.send(encode.viewerHello(features))
  }

  /** 按用户选的线路（和被控端支不支持）把这边摆对。选择变了、被控端报上来支不支持的时候调 */
  private applyTransport(): void {
    this.reportViewerFeatures()
    if (this.onFastLine) {
      if (this.line === 'relay') {
        // 从标准线路换过来：中继那边的声音停掉，画面也不再解（见 onVideo）
        this.audio?.close()
        this.audio = null
        // 还不知道对方支不支持快速线路时就失败过（提前发的请求）：原因这时才摆出来
        this.setLine('connecting', this.problem ?? undefined)
        // 为中继这边解码请对方少发的帧数，快速线路上不作数（那边不靠这边确认）
        const uncapped = this.governor.reset()
        if (uncapped !== null) this.send(encode.maxFps(uncapped))
        this.telemetry?.maxFps(0)
      }
      this.requestRealtime()
      return
    }
    if (this.line === 'relay') {
      if (this.realtimeAsked || this.realtimeTimer !== undefined) {
        this.dropRealtime()
        this.send(encode.setTransport(Transport.Relay))
      }
      return
    }
    // 换到标准线路：收掉快速线路，中继这边从关键帧重新开始，声音也接回来
    this.dropRealtime()
    this.send(encode.setTransport(Transport.Relay))
    this.setLine('relay')
    this.needKey = true
    // 快速线路可能还没接通就已断开，静止的中继画面不会再来一帧提醒解码器要关键帧。
    this.requestKey(true)
    this.governor.hold(performance.now(), 2000)
    if (this.wantAudio) this.setAudio(true)
    else this.on.audio?.('off')
  }

  private requestRealtime(beforeConfig = false): void {
    if (this.closed || !this.peer || !this.wantRealtime || !realtimeSupported()) return
    if (!beforeConfig && !this.realtimeAvailable) return
    // 页面在后台时不接：浏览器这时不回调"出了一帧"，接上了也等不到第一帧，白白算一次失败。回到前台再接（onVisibility）
    if (!pageVisible()) return
    if (this.pendingRealtimeGeneration !== null) {
      const generation = this.pendingRealtimeGeneration
      this.pendingRealtimeGeneration = null
      this.pullRealtime(generation)
      return
    }
    // peer 通知和后续配置共用同一次请求、计时与超时。
    if (this.realtime || this.realtimeAsked || this.realtimeTimer !== undefined || this.realtimeFailures > REALTIME_RETRY_DELAYS_MS.length) return
    if (!this.send(encode.setTransport(Transport.Realtime))) return
    this.realtimeAsked = true
    this.telemetry?.startup.fastRequested(performance.now())
    // 自动重试发出去了：原因不撤，只把"等着重试"换成"正在重试"
    if (this.problem?.phase === 'waiting') this.showProblem({ ...this.problem, phase: 'trying' })
    this.prefetchRealtimeInfo()
    this.realtimeTimer = window.setTimeout(() => this.failRealtime('对方电脑没有回应', true, undefined, { code: 'noAnswer' }), REALTIME_REQUEST_TIMEOUT_MS)
  }

  private prefetchRealtimeInfo(): void {
    const now = performance.now()
    if (this.realtimeInfoPrefetch && now - this.realtimeInfoPrefetch.at < 5 * 60_000) return
    const prefetch = (RemoteRealtime as { prefetch?: (id: string) => Promise<RealtimeInfo | null> }).prefetch
    if (prefetch) this.realtimeInfoPrefetch = { at: now, promise: prefetch(this.sessionId) }
  }

  /** 被控端说它发布好了（或者重新发布了）：去拉流 */
  private pullRealtime(generation: number): void {
    if (!this.onFastLine || this.closed) {
      this.send(encode.setTransport(Transport.Relay))
      return
    }
    if (this.realtime && this.realtimeGeneration === generation) return
    this.dropRealtime(null)
    const attempt = this.telemetry?.startup.pulling(performance.now())
    this.realtimeGeneration = generation
    const cached = this.realtimeInfoPrefetch && performance.now() - this.realtimeInfoPrefetch.at < 5 * 60_000
      ? this.realtimeInfoPrefetch.promise
      : undefined
    const realtime = new RemoteRealtime(this.sessionId, (video, mediaMs, received, rtt) => {
      if (this.realtime === realtime) this.paint(video, mediaMs, received, rtt)
    }, {
      first: () => {
        if (this.realtime !== realtime) return
        window.clearTimeout(this.realtimeTimer)
        this.realtimeFailures = 0
        realtime.setAudio(this.wantAudio)
        this.setLine('realtime')
        this.sendReport(realtime)
        this.reportTimer = window.setInterval(() => this.sendReport(realtime), 1000)
      },
      gathered: ms => {
        if (attempt !== undefined) this.telemetry?.startup.details(attempt, { gatherMs: ms })
      },
      candidates: (local, remote) => {
        if (attempt !== undefined) this.telemetry?.startup.details(attempt, { localCandidateType: local, remoteCandidateType: remote })
      },
      progress: p => {
        if (attempt !== undefined) this.telemetry?.startup.details(attempt, p)
      },
      audioPlayed: ms => this.telemetry?.audioPlayed(ms),
      failed: (reason, diagnostic, kind) => {
        if (this.realtime === realtime) this.failRealtime(reason, true, diagnostic, kind)
      },
      audio: (state) => {
        if (this.realtime === realtime && realtime.active) this.on.audio?.(state)
      },
      stuck: () => {
        // 有个包怎么要都补不回来：浏览器自己要等满 3 秒才向对方要关键帧，这里经控制通道直接要
        if (this.realtime === realtime) {
          this.requestKey()
          this.syncLineSuggestion(this.fastAdvisor.onStuck(performance.now(), this.fastAdvisorEligible))
        }
      },
      connected: () => {
        // WebRTC 刚连上还没出首帧：直接经 WS 要一帧 IDR，不等浏览器 PLI 或 2 秒保活帧
        if (this.realtime === realtime && !realtime.active) this.send(encode.requestKeyFrame())
      },
    }, cached)
    this.realtime = realtime
    void realtime.start()
  }

  private sendReport(realtime: RemoteRealtime): void {
    void realtime.report().then((report) => {
      if (!report || this.realtime !== realtime) return
      this.send(encode.receiverReport(report))
      for (const delta of report.playback) this.telemetry?.fastPlayback(delta)
      // 第一份还没有可比的，丢包、缓冲都是 0：不算进遥测
      if (report.measured) this.telemetry?.realtimeReport(report)
      this.syncLineSuggestion(this.fastAdvisor.onReport(performance.now(), report, this.fastAdvisorEligible))
    })
  }

  /**
   * 快速线路没接上，或者接上以后断了：不换到标准线路。收掉这次的连接，把原因告诉页面，过一会儿重新接这条线路；
   * 连着几次都不行就停下来，等用户点"重试"或者自己切到标准线路。
   */
  private failRealtime(reason: string, tellAgent = true, diagnostic = reason, kind?: LineReasonKind): void {
    // 用户已经切走了；或者这次失败已经算过了（两边各报一次）
    if (!this.wantRealtime || (!this.realtime && !this.realtimeAsked)) return
    const safe = diagnosticNote(diagnostic) ?? '快速线路失败'
    this.dropRealtime('failed', safe)
    this.realtimeInfoPrefetch = null
    if (tellAgent) this.send(encode.setTransport(Transport.Relay))
    this.realtimeFailures++
    const delay = REALTIME_RETRY_DELAYS_MS[this.realtimeFailures - 1]
    if (delay !== undefined) {
      this.realtimeTimer = window.setTimeout(() => {
        this.realtimeTimer = undefined
        this.requestRealtime()
      }, delay)
    }
    this.telemetry?.realtimeFailed(safe, delay !== undefined)
    const max = REALTIME_RETRY_DELAYS_MS.length
    this.showProblem({
      reason, kind, retrying: delay !== undefined, phase: delay !== undefined ? 'waiting' : 'stopped',
      attempt: Math.min(this.realtimeFailures, max), max,
    })
  }

  /** 记下快速线路的问题；选着快速线路（并且对方支持）就摆到页面上，否则先记着（见 applyTransport） */
  private showProblem(problem: LineProblem): void {
    this.problem = problem
    if (this.onFastLine) this.setLine('connecting', problem)
  }

  /** 收掉快速线路这边正在接 / 已经接上的连接 */
  private dropRealtime(outcome: 'failed' | 'cancelled' | null = 'cancelled', reason?: string): void {
    if (outcome) this.telemetry?.startup.finish(performance.now(), outcome, reason)
    window.clearTimeout(this.realtimeTimer)
    this.realtimeTimer = undefined
    window.clearInterval(this.reportTimer)
    this.realtimeAsked = false
    this.pendingRealtimeGeneration = null
    const realtime = this.realtime
    this.realtime = null
    this.realtimeGeneration = -1
    realtime?.close()
  }

  private setLine(line: LineState, problem?: LineProblem): void {
    if (this.line === line && !problem) return
    if (line !== 'connecting') this.problem = null
    const fastChanged = (this.line === 'realtime') !== (line === 'realtime')
    if (fastChanged) this.telemetry?.fastShowing(performance.now(), line === 'realtime')
    this.line = line
    if (fastChanged) {
      this.restartQuiet(performance.now())
      if (line !== 'realtime') this.syncLineSuggestion(this.fastAdvisor.onLineInactive())
    }
    this.noteState()
    this.on.line?.(line, problem)
  }

  /** 快速线路出了一帧：画到同一块 canvas 上。mediaMs：这一帧在对方电脑上的时间（遥测用） */
  private paint(video: HTMLVideoElement, mediaMs: number | null, received: number, rtt: number): void {
    if (this.closed || !video.videoWidth || !video.videoHeight) return
    if (this.canvas.width !== video.videoWidth || this.canvas.height !== video.videoHeight) {
      this.canvas.width = video.videoWidth
      this.canvas.height = video.videoHeight
    }
    this.ctx?.drawImage(video, 0, 0, this.canvas.width, this.canvas.height)
    if (this.ctx) this.seen.fastPaint(received, rtt)
    const now = performance.now()
    if (this.ctx) this.telemetry?.startup.painted(now, 'realtime')
    this.decodedThisSecond++
    this.telemetry?.frame(now, mediaMs)
    this.syncLineSuggestion(this.fastAdvisor.onFrame(now, mediaMs, this.fastAdvisorEligible))
  }

  private onNotice(text: string): void {
    try {
      const notice = JSON.parse(text) as { type?: string; connected?: boolean }
      if (notice.type !== 'peer') return
      this.peer = !!notice.connected
      this.viewerFeatures = 0
      this.seen.reset()
      // 对面换了连接：它那边记着"这边见过哪些指针形状"也从头来，这边的一起清掉
      this.on.cursor?.(null)
      if (this.decoder && this.decoder.state !== 'closed') this.decoder.close()
      this.decoder = null
      this.on.state?.(this.peer ? 'streaming' : 'waiting-agent')
      // 对面换了一条连接（或者走了）：它那边的快速线路已经收掉，这边的也收掉；等它回来再按选的线路接
      this.dropRealtime()
      // 它那边请求过的帧率上限也作废了：从头看
      this.governor.reset()
      this.telemetry?.maxFps(0)
      this.realtimeFailures = 0
      const next = this.onFastLine ? 'connecting' : 'relay'
      // 快速线路这一段到此为止（对面换了连接或走了）：直接改 line 不经过 setLine，这里单独记
      if (this.line === 'realtime') this.telemetry?.fastShowing(performance.now(), false)
      this.line = next
      this.problem = null
      this.statusPaused = false
      this.desktopPaused = false
      // 对方重新连上（或走了）：之前算的静默作废，重新给足 5 秒
      this.restartQuiet(performance.now())
      this.syncLineSuggestion(this.fastAdvisor.onLineInactive())
      this.noteState()
      this.on.line?.(this.line) // 之前提示过的问题也一并清掉
      if (this.peer) {
        // Agent（重新）连上：它会从关键帧开始；把这边选过的画质、显示器、要不要声音再告诉它一遍
        this.needKey = true
        // 画质：SetVideo 后面跟一条 SetQuality（新被控端不理它，老被控端只认它）。收到 VideoConfig 时不要再发：
        // 老被控端每收到一次 SetQuality 都会重发 VideoConfig，那样就来回没完了
        this.sendVideo()
        if (this.monitor !== null) this.send(encode.selectMonitor(this.monitor))
        this.send(encode.setAudio(this.wantAudio))
        // 告诉它这边跟不上时会说（MaxFps，现在不限）：被控端 0.8.4 起收到过这一条才按最高 30 帧发，
        // 没收到（还没更新的旧页面）就照旧按 20 / 15 帧发，免得旧页面在慢设备上跟不上又说不出来
        this.send(encode.maxFps(0))
        // 告诉它这边认得 Desktop 帧：对方电脑锁屏、弹出管理员确认时，它会说在哪种界面上、为什么停了（没说过的老页面只收到"已暂停"）。
        this.reportViewerFeatures()
        // 不等被控端初始化编码器发出 VideoConfig，先提前发快速线路请求并预取 ICE，让建连与编码器初始化并行
        this.requestRealtime(true)
      }
    } catch {
      // 不认识的文本消息
    }
  }

  private onFrame(buffer: ArrayBuffer): void {
    const f = parseAgentFrame(buffer)
    if (!f) return
    switch (f.type) {
      case 'config':
        this.features = f.features
        // 被控端问到服务器有快速线路后会把配置原样再发一遍（只为带上那个功能位）：画面没变，不要清画布、不要重新要关键帧
        if (f.width !== this.width || f.height !== this.height || f.fps !== this.fps || f.monitor !== this.shownMonitor) {
          this.width = f.width
          this.height = f.height
          this.fps = f.fps
          this.shownMonitor = f.monitor
          if (!this.realtime?.active) {
            // 画面在快速线路上时 canvas 跟着收到的画面走，不在这里清
            this.canvas.width = f.width
            this.canvas.height = f.height
            this.needKey = true
          }
        }
        this.on.config?.(f)
        this.applyTransport()
        return
      case 'transport':
        if (f.state === TransportState.Realtime) {
          if (!this.onFastLine && this.realtimeAsked) {
            this.features |= Features.Realtime
            this.pendingRealtimeGeneration = f.generation
            window.clearTimeout(this.realtimeTimer)
            this.realtimeTimer = undefined
            this.applyTransport()
          } else {
            this.pullRealtime(f.generation)
          }
        }
        else if (f.state === TransportState.RealtimeFailed) this.failRealtime(f.detail || '对方电脑接不上快速线路', false, undefined, { code: 'agent' })
        // Relay：被控端回应"改回中继"（这边切到了标准线路，或者刚告诉它这条线路断了），不用再做什么
        return
      case 'video':
        this.onVideo(f.timestamp, f.key, f.data)
        return
      case 'monitors':
        this.on.monitors?.(f.monitors)
        return
      case 'stats':
        this.telemetry?.agentStats(f.fps)
        this.on.stats?.({
          fps: f.fps, kbps: f.kbps, cpu: f.cpu, rtt: f.rtt, decoded: this.decodedLastSecond, target: f.target, max: f.max,
          captureMs: f.captureMs, encodeMs: f.encodeMs, flags: f.flags, fpsCap: this.governor.cap,
        })
        return
      case 'ping':
        // 原样回去：被控端量的是这一来一回的时间，所以收到就回，不等别的
        this.send(encode.pong(f.sequence))
        return
      case 'audio':
        // 选的是快速线路：声音只从那边来，中继上的不放
        if (!this.onFastLine) this.audio?.push(f.codec, f.channels, f.timestamp, f.data)
        return
      case 'status': {
        const wasPaused = this.isPaused
        if (f.code === StatusCode.SecureDesktop || f.code === StatusCode.CaptureFailed) this.statusPaused = true
        else if (f.code === StatusCode.Ok) this.statusPaused = false
        if (this.isPaused !== wasPaused) this.syncLineSuggestion(this.fastAdvisor.onPaused(performance.now(), this.isPaused))
        this.on.status?.(f.code, f.message)
        return
      }
      case 'clipboard':
        this.on.clipboard?.(f.text)
        return
      case 'desktop': {
        const wasPaused = this.isPaused
        this.desktopPaused = !f.see
        if (this.isPaused !== wasPaused) this.syncLineSuggestion(this.fastAdvisor.onPaused(performance.now(), this.isPaused))
        this.on.desktop?.({
          epoch: f.epoch, kind: f.kind, see: f.see, operate: f.operate, sas: f.sas, fresh: f.fresh, reason: f.reason, fromTimestamp: f.fromTimestamp,
          // 一样一样抄过去：以前漏了这一位，UAC 提示的标签一直写成"Ctrl+Alt+Del 等"（2026-11-27 虚拟机第三轮）
          uac: f.uac ?? false,
        })
        this.seen.desktop(f, performance.now())
        return
      }
      case 'cursorShape':
      case 'cursorPosition':
        // 走中继的控制通道（画面在快速线路上时也是）
        this.on.cursor?.(f)
        return
    }
  }

  private onVideo(timestamp: number, key: boolean, data: Uint8Array): void {
    if (this.closed) return
    if (this.onFastLine) {
      // 选的是快速线路：中继上的画面不解、不画（线路不自动换），但照样确认（被控端的码率估计还在等它）。
      // 以后用户切到标准线路时，中继这边要从关键帧开始
      this.needKey = true
      this.send(encode.frameAck(timestamp))
      return
    }
    if (this.needKey && !key) {
      this.telemetry?.relaySkippedFrame()
      // 等关键帧期间丢掉的帧也确认掉：Agent 的在途窗口才会腾出来，不会卡 3 秒
      this.send(encode.frameAck(timestamp))
      this.requestKey()
      return
    }
    if (key) {
      const codec = codecFromAnnexB(data)
      if (codec && (codec !== this.codec || !this.decoder || this.decoder.state === 'closed')) this.configure(codec)
      if (!this.decoder) return
      this.needKey = false
    }
    if (!this.decoder || this.decoder.state !== 'configured') {
      this.needKey = true
      this.requestKey()
      return
    }
    try {
      this.governor.received(timestamp, performance.now(), this.decoder.decodeQueueSize)
      this.decoder.decode(new EncodedVideoChunk({ type: key ? 'key' : 'delta', timestamp: timestamp * 1000, data }))
    } catch (e) {
      this.telemetry?.error(`解码出错：${errorName(e)}`)
      this.dropDecoder()
    }
  }

  private configure(codec: string): void {
    if (this.decoder && this.decoder.state !== 'closed') this.decoder.close()
    this.decoder = null
    try {
      const decoder = new VideoDecoder({
        output: (frame) => {
          if (this.peer && this.decoder === decoder) this.draw(frame)
          else frame.close()
        },
        error: (e) => {
          if (this.decoder !== decoder) return
          if (e.name === 'NotSupportedError') {
            // 这个浏览器解不了：断开，不要让 Agent 一直编关键帧
            this.telemetry?.error(`浏览器解不了这种画面（${codec}）`)
            this.close()
            this.on.unsupported?.()
            return
          }
          // 解码出错（丢了一帧之类）：从下一个关键帧重新开始
          this.telemetry?.error(`解码出错：${errorName(e)}`)
          this.dropDecoder()
        },
      })
      // 编码器按 Annex B 输出（SPS/PPS 在关键帧里），不需要 description
      decoder.configure({ codec, optimizeForLatency: true })
      this.decoder = decoder
      // 解码器刚建好，头几帧本来就慢
      this.governor.hold(performance.now(), 2000)
      this.codec = codec
    } catch (e) {
      this.telemetry?.error(`建不了解码器（${codec}）：${errorName(e)}`)
      this.close()
      this.on.unsupported?.()
    }
  }

  private dropDecoder(): void {
    if (this.decoder && this.decoder.state !== 'closed') this.decoder.close()
    this.decoder = null
    this.needKey = true
    this.requestKey()
  }

  private requestKey(transportChanged = false): void {
    const now = performance.now()
    if (!transportChanged && now - this.lastKeyRequest < 500) return
    this.lastKeyRequest = now
    this.send(encode.requestKeyFrame())
    this.telemetry?.keyFrameRequest(now)
  }

  private draw(frame: VideoFrame): void {
    try {
      const timestamp = Math.round(frame.timestamp / 1000)
      this.governor.decoded(timestamp, performance.now())
      this.send(encode.frameAck(timestamp))
      // 解到一半时用户切到了快速线路：这一帧不画
      if (this.onFastLine) return
      if (this.canvas.width !== frame.displayWidth || this.canvas.height !== frame.displayHeight) {
        this.canvas.width = frame.displayWidth
        this.canvas.height = frame.displayHeight
      }
      this.ctx?.drawImage(frame, 0, 0, this.canvas.width, this.canvas.height)
      if (this.ctx && !this.closed) this.seen.relayPaint(timestamp)
      if (this.ctx && !this.closed) this.telemetry?.startup.painted(performance.now(), 'relay')
      this.decodedThisSecond++
      // 帧的时间戳就是它在对方电脑上的时间（毫秒）
      this.telemetry?.frame(performance.now(), timestamp)
    } finally {
      frame.close()
    }
  }
}

/** 出错的种类（DOMException 的 name），不带说明：说明里可能有别的东西 */
function errorName(e: unknown): string {
  if (e && typeof e === 'object' && 'name' in e && typeof e.name === 'string' && e.name) return e.name.slice(0, 60)
  return '未知'
}
