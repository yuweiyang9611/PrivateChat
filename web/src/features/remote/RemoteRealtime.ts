import { api } from '@/api/client'
import { RemoteApiError, unwrap } from './api'
import type { ReceiverReport } from './protocol'
import { candidateType } from './viewerStartup'
import type { IceCandidateType } from './telemetry'
import { FastPlaybackCounters, type FastPlaybackDelta } from './playbackCounters'

export interface RealtimeInfo {
  available: boolean
  iceServers: { urls: string[]; username?: string | null; credential?: string | null }[]
}

/** 按 RFC 8839 固定字段读取候选类型并归一化为小写（兼容 type 为空字符串或仅给 SDP 的浏览器）。 */
export function candidateTypeOf(candidate: Pick<RTCIceCandidate, 'type' | 'candidate'>): string | null {
  const direct = candidate.type?.trim().toLowerCase()
  if (direct) return direct
  const parts = candidate.candidate?.trim().split(/\s+/) ?? []
  // RFC 8839: candidate:<foundation> <component> <transport> <priority> <address> <port> typ <type>
  if (parts.length >= 8 && parts[6]?.toLowerCase() === 'typ') return parts[7]!.toLowerCase()
  return null
}

/**
 * 等浏览器为 Cloudflare offer 收集 answer 候选：
 * 全部收完或收到结束标记（candidate === null）立刻返回；
 * 只有 host 时继续等；首个反射或中继候选到达后再宽限 graceMs。
 */
export function gatherAnswer(pc: RTCPeerConnection, graceMs = 200, timeoutMs = 1200): Promise<void> {
  if (pc.iceGatheringState === 'complete') return Promise.resolve()
  return new Promise((resolve) => {
    let grace: ReturnType<typeof setTimeout> | undefined
    const done = (): void => {
      clearTimeout(timer)
      if (grace !== undefined) clearTimeout(grace)
      pc.removeEventListener('icegatheringstatechange', onState)
      pc.removeEventListener('icecandidate', onCandidate)
      resolve()
    }
    const onState = (): void => { if (pc.iceGatheringState === 'complete') done() }
    const onCandidate = (e: RTCPeerConnectionIceEvent): void => {
      if (!e.candidate) return done()
      const type = candidateTypeOf(e.candidate)
      if (grace === undefined && (type === 'srflx' || type === 'prflx' || type === 'relay')) {
        grace = setTimeout(done, graceMs)
      }
    }
    const timer = setTimeout(done, timeoutMs)
    pc.addEventListener('icegatheringstatechange', onState)
    pc.addEventListener('icecandidate', onCandidate)
  })
}

/** 浏览器有没有 WebRTC（快速线路要用） */
export function realtimeSupported(): boolean {
  return typeof RTCPeerConnection !== 'undefined'
}

function selectedCandidatePair(stats: RTCStatsReport): RTCIceCandidatePairStats | undefined {
  let selected: RTCIceCandidatePairStats | undefined
  let nominated: RTCIceCandidatePairStats | undefined
  for (const report of stats.values()) {
    if (report.type === 'transport' && report.selectedCandidatePairId) {
      const pair = stats.get(report.selectedCandidatePairId)
      if (pair?.type === 'candidate-pair') return pair
    } else if (report.type === 'candidate-pair') {
      if (report.selected === true) selected ??= report
      if (report.nominated === true && report.state === 'succeeded') nominated ??= report
    }
  }
  return selected ?? nominated
}

export function nominatedTypes(stats: RTCStatsReport, pair = selectedCandidatePair(stats)) {
  if (!pair) return null
  const local = candidateType(stats.get(pair.localCandidateId)?.candidateType)
  const remote = candidateType(stats.get(pair.remoteCandidateId)?.candidateType)
  return local || remote ? { local, remote } : null
}

export interface RemoteRealtimeEvents {
  gathered?: (ms: number) => void
  candidates?: (local: IceCandidateType | null, remote: IceCandidateType | null) => void
  audioPlayed?: (ms: number) => void
  /** 第一帧画面已经出来：可以从中继切过来了 */
  first: () => void
  /** 接不上，或者接上以后断了、不出画面了 */
  failed: (reason: string, diagnostic?: string, kind?: LineReasonKind) => void
  /** 声音：playing 在放；blocked 浏览器要先点一下页面才让出声；off 没开 */
  audio: (state: 'off' | 'playing' | 'blocked') => void
  /** 画面卡在一个怎么要都补不回来的包上：该让对方发一个关键帧了（见 StuckWatch） */
  stuck: () => void
  /** WebRTC 刚连上但首帧还没出来：可经控制通道立刻要一帧关键帧，不必等浏览器 PLI 或保活周期 */
  connected?: () => void
  /** 出第一帧之前（和出第一帧那一刻）的经过，见 FastAttemptProgress：每次都是到现在为止的全部 */
  progress?: (p: FastAttemptProgress) => void
}

/** 交回 answer 之后这么久还没出第一帧，而且最近一个画面包都没收到：算接不上 */
export const FIRST_FRAME_TIMEOUT_MS = 10_000
/**
 * 画面包一直在来、只是第一帧还没齐（弱网上第一个关键帧要一轮一轮地补包）：最多等到这么久。
 * 2026-12-05 那台电脑实测第一帧要 12 秒，原来 10 秒一到就掐掉重来，每次重来又要多花十几秒。
 * 被控端那边等控制端确认等 35 秒（LineConfirmMs），比这里久。
 */
export const FIRST_FRAME_MAX_MS = 25_000
/** 这么久里收到过新的画面包，就算"还在来" */
const FIRST_FRAME_PROGRESS_MS = 3_000
/** 出第一帧之前多久看一次接收统计（"包还在不在来"，顺带给遥测记下第一个包什么时候到） */
const STARTUP_POLL_MS = 250

/**
 * 快速线路失败原因的种类：页面按它翻译成界面的语言（原因文字本身是中文，英文界面不该冒出中文），
 * 遥测和诊断仍记中文原文。seconds：原因里带的秒数。不认识的种类（或没给）页面就照原文显示。
 */
export type LineReasonCode =
  | 'noAnswer' | 'serverOff' | 'setup' | 'disconnected' | 'noData' | 'noPicture'
  | 'firstFrame' | 'firstFrameSlow' | 'firstFrameStalled' | 'agent'
export interface LineReasonKind { code: LineReasonCode; seconds?: number }

/**
 * 判断"第一帧还要不要接着等"：10 秒内不管；过了 10 秒，最近 3 秒还有新的画面包到就接着等，最多等到 25 秒。
 * 一个包都没来过、或者包停了，过了 10 秒就算接不上（和以前一样）。
 */
export class FirstFrameWatch {
  private packets = 0
  private lastPacketAt = Number.NEGATIVE_INFINITY
  private readonly since: number

  constructor(since: number) { this.since = since }

  /** 取到一次接收统计：packets 是到现在一共收到的画面包 */
  packetsSeen(now: number, packets: number): void {
    if (packets > this.packets) {
      this.packets = packets
      this.lastPacketAt = now
    }
  }

  /** 接不上了的话返回原因（中文原文 + 种类）；还该接着等是 null */
  expired(now: number): { reason: string; kind: LineReasonKind } | null {
    const waited = now - this.since
    if (waited >= FIRST_FRAME_MAX_MS) {
      const seconds = FIRST_FRAME_MAX_MS / 1000
      return { reason: `${seconds} 秒没有出画面（收到了画面包）`, kind: { code: 'firstFrameSlow', seconds } }
    }
    if (waited >= FIRST_FRAME_TIMEOUT_MS && now - this.lastPacketAt > FIRST_FRAME_PROGRESS_MS) {
      if (this.packets > 0) {
        const seconds = Math.floor(waited / 1000)
        return { reason: `${seconds} 秒没有出画面（画面包停了）`, kind: { code: 'firstFrameStalled', seconds } }
      }
      const seconds = FIRST_FRAME_TIMEOUT_MS / 1000
      return { reason: `${seconds} 秒没有出画面`, kind: { code: 'firstFrame', seconds } }
    }
    return null
  }
}

/**
 * 一次拉流从开始到出第一帧（或失败）的经过，给遥测看慢在哪一步：时间都从开始拉流算起（毫秒），
 * 计数是到现在为止这条线路上的画面（不含声音）。没量到的不给。
 */
export interface FastAttemptProgress {
  /** 交回 answer */
  answerMs?: number
  /** ICE 连上 */
  iceMs?: number
  /** DTLS 也握完（WebRTC 连上） */
  connectedMs?: number
  /** 收到第一个画面包（每 250 ms 看一次统计，精度就是这么多） */
  firstPacketMs?: number
  packets?: number
  packetsLost?: number
  bytes?: number
  nacks?: number
  /** 向对方要过几次关键帧（PLI + FIR） */
  plis?: number
  framesDecoded?: number
  /** 到 SFU 的往返 */
  rttMs?: number
}
/** 出过画面之后这么久没有新的一帧：算断了。屏幕不动时被控端也会每 2 秒发一帧保活 */
const STALL_TIMEOUT_MS = 7_000
/** 连接断开这么久没恢复：算断了 */
const DISCONNECT_TIMEOUT_MS = 5_000
/** 两次检查隔了这么久：定时器停过（页面被冻结、电脑睡过），这段时间不算"没有画面" */
const TIMER_GAP_MS = 3_000

/**
 * 判断"出过画面之后很久没有新的一帧"。
 * 页面在后台时（切到别的标签页、窗口最小化或被盖住）浏览器不再回调"出了一帧"，画面其实还在收；
 * 定时器停过一阵（页面被冻结、电脑睡过）也一样。这些时间都不算，不然一切走标签页快速线路就被当成断了。
 * 线路真断了的话，后台期间由连接状态和被控端那边发现。
 */
export class StallWatch {
  private lastFrameAt = 0
  private lastCheckAt = Number.NEGATIVE_INFINITY

  /** 出了一帧 */
  frame(now: number): void {
    this.lastFrameAt = now
  }

  /** 每秒查一次。visible：页面现在在前台 */
  stalled(now: number, visible: boolean): boolean {
    if (!visible || now - this.lastCheckAt > TIMER_GAP_MS) this.lastFrameAt = now
    this.lastCheckAt = now
    return now - this.lastFrameAt > STALL_TIMEOUT_MS
  }
}

/**
 * 出过画面之后这么久一个包都没收到（画面和声音都没有）：线路断了。
 * 被控端在这条线路上每 2 秒至少发一帧画面和一个声音包（屏幕不动、没声音时也发），连着两轮都没到才会超过这个时间。
 */
const SILENT_TIMEOUT_MS = 4_500

/**
 * 判断"线路上什么都收不到了"。
 * 真实的 Cloudflare 上偶尔会这样：连接还显示连着，但 SFU 不再转发任何东西（原因没查到）。
 * 等"7 秒没有新画面"才发现太慢——屏幕不动时本来就可以几秒没有新画面，所以那个时间不能再短；
 * 而一个包都收不到是另一回事，保活的包两秒就该来一轮。
 * 页面在后台、定时器停过的时间不算（和 StallWatch 一样）。
 */
export class SilenceWatch {
  private packets = -1
  /** 见过包数在涨：浏览器要是根本不报这个数（一直是 0），就不能拿它判断 */
  private counting = false
  private lastPacketAt = 0
  private lastCheckAt = Number.NEGATIVE_INFINITY

  /** 每取到一次接收统计调一次；packets 是画面和声音一共收到的包数。返回 true：很久一个包都没到 */
  sample(now: number, packets: number): boolean {
    if (packets > 0) this.counting = true
    if (packets !== this.packets || now - this.lastCheckAt > TIMER_GAP_MS) this.lastPacketAt = now
    this.packets = packets
    this.lastCheckAt = now
    return this.counting && now - this.lastPacketAt > SILENT_TIMEOUT_MS
  }
}

/** 多久看一次接收统计（"是不是卡在补不回来的包上""是不是什么都收不到了"） */
const STUCK_POLL_MS = 200
/** 要了重发，既没补到包、也没解出新的一帧，过了这么久（网络往返慢的话是 3 个往返）：不等了 */
const STUCK_QUIET_MS = 400
/** ……而且这期间至少要过这么多次：只要过一两次的，补的包可能还在路上 */
const STUCK_QUIET_NACKS = 3
/** 丢包多的网络上别的包一直在补到、唯独卡住的那个补不回来：这么久没解出新的一帧（或 5 个往返）也不等了 */
const STUCK_LONG_MS = 1_000
const STUCK_LONG_NACKS = 5
/** 要过一次关键帧之后，至少隔这么久才再要 */
const STUCK_COOLDOWN_MS = 1_500

/** 接收统计里和"解不解得出来"有关的几个累计数 */
export interface DecodeProgress {
  /** 解出来的帧数 */
  framesDecoded: number
  /** 向 SFU 要过几次重发 */
  nackCount: number
  /** 补到的包数（浏览器不报这个数时是 0） */
  retransmitted: number
  /** 到 SFU 的往返时间，还没量到是 0 */
  rttMs: number
}

/**
 * 判断"画面卡在一个补不回来的包上"。
 * H.264 的一帧缺一个包就解不出来，后面的帧也跟着解不了。浏览器会向 SFU 要重发，绝大多数时候 0.1 秒内就补到；
 * 偶尔 SFU 手里没有那个包（真实的 Cloudflare 上几分钟一次），浏览器就一直要、一直要不到，固定等满 3 秒才向发送方要关键帧，画面停 3 秒。
 * 这里盯着接收统计：要了重发却没有进展，过一小会儿就自己去要关键帧，不陪它等。
 * 屏幕不动（没有新的一帧，但也没人要重发）、一大帧还在路上（没要重发，或者要了就补到）都不算卡住。
 */
export class StuckWatch {
  private decoded = -1
  private nacks = 0
  private retransmitted = 0
  /** 从什么时候起"要了重发，没补到包也没解出新的一帧"；null：没在等 */
  private quietSince: number | null = null
  private quietNacks = 0
  /** 从什么时候起"要了重发，没解出新的一帧"（中间补到过别的包也算在里面） */
  private waitingSince: number | null = null
  private waitingNacks = 0
  private askedAt = Number.NEGATIVE_INFINITY

  /** 每取到一次接收统计调一次。返回 true：现在该要关键帧 */
  sample(now: number, s: DecodeProgress): boolean {
    const first = this.decoded < 0
    const decodedMore = s.framesDecoded !== this.decoded
    const recovered = s.retransmitted !== this.retransmitted
    const asked = Math.max(0, s.nackCount - this.nacks)
    this.decoded = s.framesDecoded
    this.nacks = s.nackCount
    this.retransmitted = s.retransmitted
    if (first || decodedMore) {
      this.forget()
      return false
    }
    if (recovered) {
      this.quietSince = null
      this.quietNacks = 0
    } else if (asked > 0) {
      this.quietSince ??= now
      this.quietNacks += asked
    }
    if (asked > 0) {
      this.waitingSince ??= now
      this.waitingNacks += asked
    }
    const quiet =
      this.quietSince !== null && this.quietNacks >= STUCK_QUIET_NACKS && now - this.quietSince >= Math.max(STUCK_QUIET_MS, 3 * s.rttMs)
    const long =
      this.waitingSince !== null && this.waitingNacks >= STUCK_LONG_NACKS && now - this.waitingSince >= Math.max(STUCK_LONG_MS, 5 * s.rttMs)
    if (!(quiet || long) || now - this.askedAt < STUCK_COOLDOWN_MS) return false
    this.askedAt = now
    this.forget()
    return true
  }

  private forget(): void {
    this.quietSince = this.waitingSince = null
    this.quietNacks = this.waitingNacks = 0
  }
}

/** 页面现在在前台（没有这个属性的环境当作在前台） */
export function pageVisible(): boolean {
  return typeof document === 'undefined' || document.visibilityState !== 'hidden'
}

interface Sample { at: number; lost: number; received: number; bytes: number; delay: number; emitted: number }

/** 每秒的接收回报；measured = false：这是第一份，还没有上一份可比，丢包、码率、缓冲都是 0（只为告诉被控端接上了） */
export type MeasuredReport = ReceiverReport & {
  measured: boolean
  playback: FastPlaybackDelta[]
  intervalMs: number
  packetsLost: number
  packetsReceived: number
  emittedFrames: number
}

/**
 * 快速线路的接收端：画面和声音经 Cloudflare Realtime（WebRTC）过来，不经我们的服务器中继。
 * 信令经我们的接口：问 ICE 服务器 → 拉流拿到 offer → 交回 answer。
 * 画面用一个不挂到页面上的 video 元素解码，每出一帧交给 paint 画到和中继共用的那块 canvas 上
 * （页面上的布局、坐标换算、全屏都不用管画面是从哪条线路来的）；声音用单独的 audio 元素放。
 * paint 还带着这一帧在对方电脑上的时间（毫秒，RTP 时间戳换算；浏览器不给时是 null）：遥测靠它分辨"帧晚到了"和"对方屏幕没动"。
 */
export class RemoteRealtime {
  private pc: RTCPeerConnection | null = null
  private readonly video = document.createElement('video')
  private readonly sound = new Audio()
  private hasSound = false
  private wantAudio = false
  private closed = false
  private started = false
  private notifiedConnected = false
  private readonly stall = new StallWatch()
  private readonly stuck = new StuckWatch()
  private readonly silence = new SilenceWatch()
  private stuckTimer: number | undefined
  private lastTime = -1
  /** 上一帧的 RTP 时间戳（90 kHz）和换算出来、接着往上加的毫秒数 */
  private lastRtp: number | null = null
  private mediaMs = 0
  private framesSinceReport = 0
  private previous: Sample | null = null
  private readonly playbackCounters = new FastPlaybackCounters()
  private firstTimer: number | undefined
  private firstWatch: FirstFrameWatch | null = null
  private startupStatsPending = false
  /** 这次拉流从什么时候开始（performance.now()），和已经量到的经过 */
  private startedAt = 0
  private readonly startup: FastAttemptProgress = {}
  private disconnectTimer: number | undefined
  private meter: { context: AudioContext; analyser: AnalyserNode; data: Float32Array<ArrayBuffer> } | null = null
  /** 测试用：最近一次量到的声音峰值（0..1） */
  peak = 0

  private readonly sessionId: string
  private fastRttMs = 0
  private readonly paint: (video: HTMLVideoElement, mediaMs: number | null, received: number, rtt: number) => void
  private lastCandidates?: { localId: string; remoteId: string; local: IceCandidateType | null; remote: IceCandidateType | null }
  private playedSeconds = 0
  private readonly on: RemoteRealtimeEvents
  private readonly prefetchedInfo?: Promise<RealtimeInfo | null>

  /** 提前预取快速线路的 ICE 服务器，避免等被控端就绪后再串行发一次请求。 */
  static prefetch(sessionId: string): Promise<RealtimeInfo | null> {
    return unwrap(api.GET('/api/remote/sessions/{id}/realtime', { params: { path: { id: sessionId } } })).catch(() => null)
  }

  constructor(
    sessionId: string,
    paint: (video: HTMLVideoElement, mediaMs: number | null, received: number, rtt: number) => void,
    on: RemoteRealtimeEvents,
    prefetchedInfo?: Promise<RealtimeInfo | null>,
  ) {
    this.sessionId = sessionId
    this.paint = paint
    this.on = on
    this.prefetchedInfo = prefetchedInfo
    this.sound.ontimeupdate = () => this.noteAudioPlayed()
    this.video.muted = true
    this.video.playsInline = true
    this.video.autoplay = true
  }

  /** 画面已经在这条线路上出来了 */
  get active(): boolean {
    return this.started && !this.closed
  }

  async start(): Promise<void> {
    const path = { id: this.sessionId }
    let stage = '获取快速线路配置或拉流'
    this.startedAt = performance.now()
    try {
      const infoPromise = this.prefetchedInfo
        ? this.prefetchedInfo.then((cached) => cached ?? unwrap(api.GET('/api/remote/sessions/{id}/realtime', { params: { path } })))
        : unwrap(api.GET('/api/remote/sessions/{id}/realtime', { params: { path } }))
      const pullPromise = unwrap(api.POST('/api/remote/sessions/{id}/realtime/pull', { params: { path } }))
      const [info, pulled] = await Promise.all([infoPromise, pullPromise])
      if (this.closed) return
      if (!info.available) { this.fail('服务器没有开快速线路', undefined, { code: 'serverOff' }); return }
      stage = '创建 WebRTC 连接'
      const pc = new RTCPeerConnection({
        bundlePolicy: 'max-bundle',
        iceServers: info.iceServers.map((s) => ({ urls: s.urls, username: s.username ?? undefined, credential: s.credential ?? undefined })),
      })
      this.pc = pc
      pc.ontrack = (e) => this.onTrack(e)
      pc.onconnectionstatechange = () => this.onConnectionState(pc)
      pc.oniceconnectionstatechange = () => {
        if (this.pc === pc && (pc.iceConnectionState === 'connected' || pc.iceConnectionState === 'completed')) this.noteStartup('iceMs')
      }

      stage = '应用 offer'
      await pc.setRemoteDescription({ type: 'offer', sdp: pulled.offer })
      stage = '创建 answer'
      const answer = await pc.createAnswer()
      stage = '收集 answer 候选'
      const gatherStart = performance.now()
      try {
        try {
          // 声明能收双声道：不写的话 Chrome 会把对方电脑的声音混成单声道
          await pc.setLocalDescription({ type: 'answer', sdp: withStereo(answer.sdp ?? '') })
        } catch {
          await pc.setLocalDescription(answer)
        }
        await gatherAnswer(pc)
      } finally {
        if (!this.closed) this.on.gathered?.(Math.round(performance.now() - gatherStart))
      }
      if (this.closed) return
      stage = '提交 answer'
      await unwrap(api.POST('/api/remote/sessions/{id}/realtime/renegotiate', { params: { path }, body: { answer: pc.localDescription?.sdp ?? '' } }))
      if (this.closed) return
      this.noteStartup('answerMs')
      // 还没出第一帧就一直看着：画面包在来就接着等（最多 25 秒），没来 / 停了 10 秒算接不上（见 FirstFrameWatch）
      if (!this.started) {
        this.firstWatch = new FirstFrameWatch(performance.now())
        this.firstTimer = window.setInterval(() => this.checkStartup(), STARTUP_POLL_MS)
      }
    } catch (e) {
      const detail = e instanceof RemoteApiError ? (e.status ? `HTTP ${e.status}` : '网络不通')
        : e instanceof DOMException && ['OperationError', 'InvalidStateError', 'NotSupportedError', 'SyntaxError'].includes(e.name) ? e.name : '失败'
      this.fail(e instanceof Error ? e.message : String(e), `${stage}：${detail}`, { code: 'setup' })
    }
  }

  private onTrack(e: RTCTrackEvent): void {
    // 远程桌面要的是跟手：不要为了平滑多缓冲
    try {
      e.receiver.jitterBufferTarget = 0
    } catch {
      // 老浏览器没有这个属性
    }
    if (e.track.kind === 'video') {
      this.video.srcObject = new MediaStream([e.track])
      void this.video.play().catch(() => undefined)
      this.watch()
    } else {
      this.sound.srcObject = new MediaStream([e.track])
      this.hasSound = true
      this.applyAudio()
    }
  }

  /** 每出一帧画一次。没有 requestVideoFrameCallback 的浏览器按屏幕刷新去看播放位置变了没有 */
  private watch(): void {
    const video = this.video
    // 类型定义里它总是有的，老一些的浏览器（Firefox 132 以前）其实没有
    const perFrame = typeof (video as { requestVideoFrameCallback?: unknown }).requestVideoFrameCallback === 'function'
    const next = (): void => {
      if (this.closed) return
      if (perFrame) video.requestVideoFrameCallback(onFrame)
      else requestAnimationFrame(onFrame)
    }
    const onFrame = (_now?: number, metadata?: VideoFrameCallbackMetadata): void => {
      if (this.closed) return
      const fresh = perFrame || video.currentTime !== this.lastTime
      if (fresh && video.videoWidth > 0) {
        this.lastTime = video.currentTime
        this.stall.frame(performance.now())
        this.framesSinceReport++
        this.paint(video, this.mediaTimeOf(metadata), perFrame ? metadata?.receiveTime ?? _now ?? performance.now() : Number.NEGATIVE_INFINITY, this.fastRttMs)
        if (!this.started) {
          this.started = true
          window.clearInterval(this.firstTimer)
          this.firstWatch = null
          // 出第一帧时一共收了多少包、补了几次：再取一次统计记下来（第一帧来得比 250 ms 一次的统计还快时，第一个包就算这时候到的）
          this.startup.firstPacketMs ??= Math.round(performance.now() - this.startedAt)
          void this.sampleStartup()
          this.stuckTimer = window.setInterval(() => void this.checkReceiving(), STUCK_POLL_MS)
          this.applyAudio()
          this.on.first()
        }
      }
      next()
    }
    next()
  }

  /** 这一帧在对方电脑上的时间（毫秒）：RTP 时间戳一圈 2^32 绕回来也接得上，往回走的不算。没有 RTP 时间戳（老浏览器）是 null */
  private mediaTimeOf(metadata: VideoFrameCallbackMetadata | undefined): number | null {
    const rtp = metadata?.rtpTimestamp
    if (typeof rtp !== 'number') return null
    if (this.lastRtp === null) this.lastRtp = rtp
    const ticks = (rtp - this.lastRtp) >>> 0
    if (ticks < 0x80000000) {
      this.mediaMs += ticks / 90
      this.lastRtp = rtp
    }
    return this.mediaMs
  }

  private observeCandidatePair(stats: RTCStatsReport): RTCIceCandidatePairStats | undefined {
    const pair = selectedCandidatePair(stats)
    if (!pair || this.closed || !this.on.candidates) return pair
    const types = nominatedTypes(stats, pair)
    if (!types) return pair
    const last = this.lastCandidates
    const { localCandidateId: localId, remoteCandidateId: remoteId } = pair
    // 候选报告可能暂缺。只有 ID 对得上，才能把已知类型用于当前线路。
    if (last && last.localId === localId) types.local ??= last.local
    if (last && last.remoteId === remoteId) types.remote ??= last.remote
    this.lastCandidates = { localId, remoteId, ...types }
    if (types.local !== last?.local || types.remote !== last?.remote) this.on.candidates(types.local, types.remote)
    return pair
  }

  private onConnectionState(pc: RTCPeerConnection): void {
    if (this.closed || this.pc !== pc) return
    window.clearTimeout(this.disconnectTimer)
    if (pc.connectionState === 'connected' && !this.started && !this.notifiedConnected) {
      this.notifiedConnected = true
      this.noteStartup('connectedMs')
      this.on.connected?.()
      if (this.on.candidates) void pc.getStats().then((stats) => this.observeCandidatePair(stats)).catch(() => undefined)
    }
    if (pc.connectionState === 'failed' || pc.connectionState === 'closed') this.fail('连接断开', undefined, { code: 'disconnected' })
    else if (pc.connectionState === 'disconnected') {
      // 网络抖一下可能自己恢复
      this.disconnectTimer = window.setTimeout(() => {
        if (this.pc === pc && pc.connectionState !== 'connected') this.fail('连接断开', undefined, { code: 'disconnected' })
      }, DISCONNECT_TIMEOUT_MS)
    }
  }

  /** 出第一帧之前的某一步到了：记下从开始拉流起用了多久（只记第一次） */
  private noteStartup(step: 'answerMs' | 'iceMs' | 'connectedMs' | 'firstPacketMs'): void {
    if (this.closed || this.started || this.startup[step] !== undefined) return
    this.startup[step] = Math.round(performance.now() - this.startedAt)
    this.on.progress?.({ ...this.startup })
  }

  /** 出第一帧之前每 250 ms：到点了没有（见 FirstFrameWatch），再取一次统计看包还在不在来 */
  private checkStartup(): void {
    const watch = this.firstWatch
    if (!watch || this.closed || this.started) return
    const expired = watch.expired(performance.now())
    if (expired) {
      this.fail(expired.reason, undefined, expired.kind)
      return
    }
    // 上一次还没取回来（浏览器忙）就不再叠一次
    if (!this.startupStatsPending) void this.sampleStartup()
  }

  /** 取一次接收统计：给 FirstFrameWatch 看包数，给遥测报到现在为止的经过 */
  private async sampleStartup(): Promise<void> {
    const pc = this.pc
    if (!pc || this.closed) return
    this.startupStatsPending = true
    let stats: RTCStatsReport
    try {
      stats = await pc.getStats()
    } catch {
      return
    } finally {
      this.startupStatsPending = false
    }
    if (this.closed || this.pc !== pc) return
    const p = this.startup
    stats.forEach((s: Record<string, unknown>) => {
      if (s.type !== 'inbound-rtp' || s.kind !== 'video') return
      p.packets = Number(s.packetsReceived ?? 0)
      p.packetsLost = Math.max(0, Number(s.packetsLost ?? 0))
      p.bytes = Number(s.bytesReceived ?? 0)
      p.nacks = Number(s.nackCount ?? 0)
      p.plis = Number(s.pliCount ?? 0) + Number(s.firCount ?? 0)
      p.framesDecoded = Number(s.framesDecoded ?? 0)
    })
    const rtt = selectedCandidatePair(stats)?.currentRoundTripTime
    if (typeof rtt === 'number') p.rttMs = Math.round(rtt * 1000)
    if (!this.started && (p.packets ?? 0) > 0 && p.firstPacketMs === undefined) p.firstPacketMs = Math.round(performance.now() - this.startedAt)
    this.firstWatch?.packetsSeen(performance.now(), p.packets ?? 0)
    this.on.progress?.({ ...p })
  }

  /**
   * 出了画面之后隔一小会儿看一眼接收统计：
   * 什么都收不到了就判定线路断了（由调用方重新接）；卡在补不回来的包上就报 stuck（由调用方去要关键帧）。
   * 页面在后台时不看：那时浏览器可能不解画面，会被当成卡住。
   */
  private async checkReceiving(): Promise<void> {
    const pc = this.pc
    if (!pc || this.closed || !pageVisible()) return
    let framesDecoded = -1
    let nackCount = 0
    let retransmitted = 0
    let rttMs = 0
    let packets = 0
    try {
      const stats = await pc.getStats()
      rttMs = (this.observeCandidatePair(stats)?.currentRoundTripTime ?? 0) * 1000
      stats.forEach((s: Record<string, unknown>) => {
        if (s.type === 'inbound-rtp') packets += Number(s.packetsReceived ?? 0)
        if (s.type === 'inbound-rtp' && s.kind === 'video') {
          framesDecoded = Number(s.framesDecoded ?? 0)
          nackCount = Number(s.nackCount ?? 0)
          retransmitted = Number(s.retransmittedPacketsReceived ?? 0)
        }
      })
    } catch {
      return
    }
    if (this.closed || this.pc !== pc || framesDecoded < 0) return
    this.fastRttMs = rttMs
    const now = performance.now()
    if (this.silence.sample(now, packets)) {
      this.fail('收不到对方的数据', undefined, { code: 'noData' })
      return
    }
    if (this.stuck.sample(now, { framesDecoded, nackCount, retransmitted, rttMs })) this.on.stuck()
  }

  /**
   * 每秒调一次：这一秒收得怎么样（发给被控端，它据此调码率）。还没出画面时返回 null。
   * 出过画面之后太久没有新的一帧，这里会判定线路断了（页面在后台的时间不算，见 StallWatch）。
   */
  async report(): Promise<MeasuredReport | null> {
    const pc = this.pc
    if (!pc || !this.active) return null
    const now = performance.now()
    if (this.stall.stalled(now, pageVisible())) {
      this.fail('很久没有收到画面', undefined, { code: 'noPicture' })
      return null
    }
    let lost = 0
    let received = 0
    let bytes = 0
    let delay = 0
    let emitted = 0
    let rttMs = 0
    const playback: FastPlaybackDelta[] = []
    try {
      const stats = await pc.getStats()
      rttMs = (this.observeCandidatePair(stats)?.currentRoundTripTime ?? 0) * 1000
      stats.forEach((s: Record<string, unknown>) => {
        if (s.type === 'inbound-rtp' && s.kind === 'video') {
          const delta = this.playbackCounters.observe(s)
          if (delta) playback.push(delta)
          lost = Number(s.packetsLost ?? 0)
          received = Number(s.packetsReceived ?? 0)
          bytes = Number(s.bytesReceived ?? 0)
          delay = Number(s.jitterBufferDelay ?? 0)
          emitted = Number(s.jitterBufferEmittedCount ?? 0)
        }
      })
    } catch {
      return null
    }
    this.measure()
    const before = this.previous
    this.previous = { at: now, lost, received, bytes, delay, emitted }
    const frames = this.framesSinceReport
    this.framesSinceReport = 0
    // 帧率至少报 1：画面在这条线路上（屏幕不动时一秒里可能一帧都没有），被控端靠它知道这边接上了
    if (!before) {
      return {
        lossPermille: 0, receivedKbps: 0, jitterBufferMs: 0, fps: Math.max(1, frames), rttMs,
        measured: false, playback, intervalMs: 0, packetsLost: 0, packetsReceived: 0, emittedFrames: 0,
      }
    }
    const intervalMs = Math.max(0, now - before.at)
    const seconds = Math.max(0.2, intervalMs / 1000)
    const lostNow = Math.max(0, lost - before.lost)
    const receivedNow = Math.max(0, received - before.received)
    const emittedNow = Math.max(0, emitted - before.emitted)
    return {
      lossPermille: lostNow + receivedNow > 0 ? (1000 * lostNow) / (lostNow + receivedNow) : 0,
      receivedKbps: (Math.max(0, bytes - before.bytes) * 8) / 1000 / seconds,
      jitterBufferMs: emittedNow > 0 ? (1000 * Math.max(0, delay - before.delay)) / emittedNow : 0,
      fps: Math.max(1, frames / seconds),
      rttMs,
      measured: true,
      playback,
      intervalMs,
      packetsLost: lostNow,
      packetsReceived: receivedNow,
      emittedFrames: emittedNow,
    }
  }

  // ---- 声音 ----

  setAudio(on: boolean): void {
    this.wantAudio = on
    this.applyAudio()
  }

  /** 在点击 / 按键的处理函数里调：浏览器要有过用户操作才让页面出声 */
  resumeAudio(): void {
    if (this.wantAudio && this.sound.paused) this.applyAudio()
    void this.meter?.context.resume().catch(() => undefined)
  }

  /** 出画面之前不放声音：这时候中继那边的声音还在放，两边一起放会听到两遍 */
  private applyAudio(): void {
    if (this.closed || !this.started) return
    if (!this.wantAudio || !this.hasSound) {
      this.sound.pause()
      this.on.audio('off')
      return
    }
    this.sound.play().then(
      () => {
        if (this.closed || !this.wantAudio) return
        this.on.audio('playing')
        this.startMeter()
      },
      () => {
        if (!this.closed && this.wantAudio) this.on.audio('blocked')
      },
    )
  }

  /** 测试用：已经放出来的声音采样点数（按 48 kHz 算） */
  get scheduled(): number {
    return Math.round(this.sound.currentTime * 48000)
  }

  /** 量一下正在放的声音有多响（只量不放：放是 audio 元素的事）。量不了不影响听 */
  private startMeter(): void {
    if (this.meter || !(this.sound.srcObject instanceof MediaStream)) return
    try {
      const context = new AudioContext()
      const analyser = context.createAnalyser()
      analyser.fftSize = 2048
      context.createMediaStreamSource(this.sound.srcObject).connect(analyser)
      this.meter = { context, analyser, data: new Float32Array(analyser.fftSize) }
    } catch {
      this.meter = null
    }
  }

  private measure(): void {
    const meter = this.meter
    if (!meter || this.sound.paused) {
      this.peak = 0
      return
    }
    meter.analyser.getFloatTimeDomainData(meter.data)
    let peak = 0
    for (const v of meter.data) peak = Math.max(peak, Math.abs(v))
    this.peak = peak
  }

  private noteAudioPlayed(): void {
    if (!this.on.audioPlayed) return
    const played = this.sound.played
    let seconds = 0
    for (let i = 0; i < played.length; i++) seconds += played.end(i) - played.start(i)
    if (seconds > this.playedSeconds) this.on.audioPlayed((seconds - this.playedSeconds) * 1000)
    this.playedSeconds = seconds
  }

  private fail(reason: string, diagnostic = reason, kind?: LineReasonKind): void {
    if (this.closed) return
    this.close()
    this.on.failed(reason, diagnostic, kind)
  }

  close(): void {
    if (this.closed) return
    this.closed = true
    window.clearInterval(this.firstTimer)
    this.firstWatch = null
    window.clearTimeout(this.disconnectTimer)
    window.clearInterval(this.stuckTimer)
    const pc = this.pc
    this.pc = null
    if (pc) {
      pc.ontrack = null
      pc.onconnectionstatechange = null
      pc.oniceconnectionstatechange = null
      pc.close()
    }
    this.video.pause()
    this.video.srcObject = null
    this.sound.pause()
    this.noteAudioPlayed()
    this.sound.ontimeupdate = null
    this.sound.srcObject = null
    void this.meter?.context.close().catch(() => undefined)
    this.meter = null
  }
}

/** 在 answer 的 Opus 参数里加上 stereo=1（已经有的不动） */
export function withStereo(sdp: string): string {
  return sdp.replace(/^(a=fmtp:\d+ (?!.*stereo=)[^\r\n]*useinbandfec=1[^\r\n]*)$/gm, '$1;stereo=1')
}
