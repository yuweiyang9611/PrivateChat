import { SerialQueue } from './queue'
import { DEFAULT_SCREEN_QUALITY, screenEncoding, type ScreenQuality } from './screenQuality'

/** ScreenAudio：共享屏幕时带上的电脑声音，和麦克风（Audio）分开的一条轨道 */
export type TrackKind = 'Audio' | 'Video' | 'Screen' | 'ScreenAudio'
/** quality 只对共享的屏幕（Screen）有用，不写是默认档 */
export interface PublishItem { kind: TrackKind; track: MediaStreamTrack; quality?: ScreenQuality }
export interface SessionDescription { type: string; sdp: string }
/** 一条远端轨道在应用里的名字：谁发布的、叫什么。Cloudflare 的会话 Id 只有服务端知道 */
export interface RemoteTrackRef { participantId: string; trackName: string; kind: TrackKind }
export interface PulledTrack { participantId: string; trackName: string; kind: TrackKind; mid: string | null; errorCode: string | null }
export interface IceServerConfig { urls: string[]; username?: string | null; credential?: string | null }

/**
 * 信令：每个方法对应一个 /api/calls/{id}/… 接口，由 api 转发给 Cloudflare Realtime。
 * 订阅那几个（pull / renegotiate / closePulled / resetPull）带订阅代号 pullGeneration：服务器开了"订阅侧单独重建"才有（JoinResponse.pullGeneration），
 * 没开是 null，不带。每次请求带的是发出那一刻的代号：旧代迟到的请求服务器按代号拒绝，不会落到新的订阅连接上。
 */
export interface Signaling {
  publish(offer: SessionDescription, tracks: { mid: string; kind: TrackKind }[]): Promise<{ answer: SessionDescription; tracks: { mid: string; trackName: string; kind: TrackKind }[] }>
  unpublish(trackNames: string[], offer?: SessionDescription): Promise<{ answer: SessionDescription | null }>
  pull(tracks: { participantId: string; trackName: string }[], pullGeneration?: number | null): Promise<{ requiresImmediateRenegotiation: boolean; offer: SessionDescription | null; tracks: PulledTrack[] }>
  renegotiate(answer: SessionDescription, pullGeneration?: number | null): Promise<void>
  closePulled(mids: string[], pullGeneration?: number | null): Promise<void>
  /** 订阅侧单独重建：服务器换一个新的订阅会话，返回新代号和新的 ICE 服务器。发布那一侧不动 */
  resetPull?(pullGeneration: number): Promise<{ pullGeneration: number; iceServers: IceServerConfig[] }>
}

/**
 * 信令请求被服务器明确拒绝时抛出；status 为 0 表示网络不通（结果未知）。
 * detail 是服务器给的原因代码，例如 410 的 replaced：这个人在别的设备上还在通话里。
 */
export class SignalingError extends Error {
  readonly status: number
  readonly detail: string | undefined

  constructor(status: number, message: string, detail?: string) {
    super(message)
    this.name = 'SignalingError'
    this.status = status
    this.detail = detail
  }
}

export type MediaState = 'connecting' | 'connected' | 'unstable'
/** 订阅侧单独重建的起因：订阅连接连通过之后 ICE 失败 / 断开超过宽限 / 对端关了传输 */
export type SubscriberRepairReason = 'ice-failed' | 'ice-disconnected' | 'transport-closed'
/** ok：新的订阅连接连通了；fallback：没成，紧接着会报 onConnectionLost 整体重连；cancelled：重建中已经不想收任何轨道了，不再等 */
export type SubscriberRepairOutcome = 'ok' | 'fallback' | 'cancelled'
export interface SessionOptions {
  /** JoinResponse.pullGeneration：0 起的整数 = 服务器允许订阅侧单独重建；null / 不给 = 不允许（订阅断了照旧整体重连） */
  pullGeneration?: number | null
}

export interface SessionHandlers {
  onRemoteTrack(ref: RemoteTrackRef, track: MediaStreamTrack): void
  onRemoteTrackGone(ref: RemoteTrackRef): void
  /**
   * 连接断了，或协商走到一半结果不明：这对连接不能再用，上层要重新加入（换新会话）再发布、订阅。
   * connection：先出问题的是发布还是订阅那条（排障用）
   */
  onConnectionLost(reason: string, connection: 'publish' | 'subscribe'): void
  /** 订阅拉不到（对方的轨道还没就绪），排了一次重试；attempts 是这条轨道已经失败的次数 */
  onPullRetry?(attempts: number): void
  onState?(state: MediaState): void
  /** 某条连接第一次连通（遥测：第一次接通的分段耗时） */
  onFirstConnected?(connection: 'publish' | 'subscribe'): void
  /**
   * 一次 disconnected 结束了（遥测）：宽限期内自己好了是 recovered；转成 failed、宽限到期、连接被关掉都算没好。
   * 只是记账，不影响重连的判断
   */
  onDisconnectEpisode?(episode: DisconnectEpisode): void
  /**
   * 订阅连接断了、发布连接还好：只重建订阅那一条（发布、身份、心跳都不动）。之后一定跟一次 onSubscriberRepairEnd，
   * 除非这期间 close() 了（关掉的会话不再回调，调用方自己收尾）
   */
  onSubscriberRepairStart?(reason: SubscriberRepairReason, pub: RTCPeerConnectionState, sub: RTCPeerConnectionState): void
  /** fallback 之后紧跟着 onConnectionLost；ok 之前先报新订阅连接的 onFirstConnected('subscribe') */
  onSubscriberRepairEnd?(outcome: SubscriberRepairOutcome): void
}

export interface DisconnectEpisode { connection: 'publish' | 'subscribe'; recovered: boolean; durationMs: number }

/** 遥测用的统计快照：两条连接的 getStats 结果（拿不到是 null）和 mid → 种类的对照 */
export interface SessionStats {
  pub: RTCStatsReport | null
  sub: RTCStatsReport | null
  pubKinds: Map<string, TrackKind>
  subKinds: Map<string, TrackKind>
  disconnected: { publish: boolean; subscribe: boolean }
  /**
   * sub / subKinds 属于哪一代订阅连接（服务器开了单独重建才有）。采样期间开始了重建或换了连接的，sub 是 null、subKinds 是空的，
   * 不会把旧连接的数字当成新连接的
   */
  subGeneration?: number
}

const keyOf = (r: { participantId: string; trackName: string }): string => `${r.participantId}/${r.trackName}`
/** 拉不到的轨道（对方还没开始发媒体）先快速重试这么多次，之后放慢但不放弃：对方的摄像头可能过一会儿才出画面 */
const MAX_PULL_RETRIES = 8
/**
 * 快速重试的间隔按次数递增：重连后对方刚发布、Cloudflare 那边轨道还没就绪，多半零点几秒就好了，
 * 原来固定等 1.5 秒是白等；再拉不到才退回 1.5 秒，免得对方真没出媒体时请求太密
 */
const PULL_RETRY_STEPS_MS = [300, 700]
const PULL_RETRY_MS = 1500
const SLOW_PULL_RETRY_MS = 10_000

/** 第 attempts 次拉不到之后等多久再拉（attempts 从 1 起）。新的一轮（新会话、拉到后又要拉的新轨道）重新从 300 毫秒开始 */
export function pullRetryDelayMs(attempts: number): number {
  if (attempts >= MAX_PULL_RETRIES) return SLOW_PULL_RETRY_MS
  return PULL_RETRY_STEPS_MS[attempts - 1] ?? PULL_RETRY_MS
}
/** ICE 断开后等这么久还没恢复就整体重连 */
const DISCONNECT_GRACE_MS = 5000
/** 订阅侧单独重建最多等这么久（从开始到新的订阅连接连通），没好就整体重连 */
export const SUBSCRIBER_REPAIR_TIMEOUT_MS = 6000
/** 这些状态码说明服务器在转发给 Cloudflare 之前就拒绝了：本地回滚即可，连接还能用 */
const REJECTED_BEFORE_FORWARD = new Set([400, 403, 409])

function encodingsFor({ kind, track, quality }: PublishItem): RTCRtpEncodingParameters[] | undefined {
  // 说话的声音优先：上行不够分时先给它，再给画面
  if (kind === 'Audio') return [{ priority: 'high' }]
  if (kind === 'Video') return [{ maxBitrate: 1_200_000 }]
  if (kind === 'Screen') return [screenEncoding(quality ?? DEFAULT_SCREEN_QUALITY, sizeOf(track))]
  // 电脑的声音多半是音乐、视频：比人声（浏览器默认三十多 kbps）给得宽一些
  if (kind === 'ScreenAudio') return [{ maxBitrate: 96_000 }]
  return undefined
}

function sizeOf(track: MediaStreamTrack | null): { width?: number; height?: number } {
  try { return track?.getSettings() ?? {} } catch { return {} }
}

/** 旧浏览器可能不认优先级、限帧、缩放这些写法：退回只限码率，照样能发布 */
function addSender(pc: RTCPeerConnection, item: PublishItem): RTCRtpTransceiver {
  const encodings = encodingsFor(item)
  try {
    return pc.addTransceiver(item.track, { direction: 'sendonly', sendEncodings: encodings })
  } catch (e) {
    if (item.kind !== 'Audio' && item.kind !== 'Screen') throw e
    const maxBitrate = encodings?.[0]?.maxBitrate
    return pc.addTransceiver(item.track, { direction: 'sendonly', sendEncodings: maxBitrate ? [{ maxBitrate }] : undefined })
  }
}

function rtcConfig(iceServers: IceServerConfig[]): RTCConfiguration {
  return {
    bundlePolicy: 'max-bundle',
    iceServers: iceServers.map((s) => ({
      urls: s.urls,
      ...(s.username ? { username: s.username } : {}),
      ...(s.credential ? { credential: s.credential } : {}),
    })),
  }
}

function describe(d: RTCSessionDescription | null): SessionDescription {
  if (!d?.sdp) throw new Error('浏览器没有生成 SDP')
  return { type: d.type, sdp: d.sdp }
}

/** 等 ICE 候选收集完再把 SDP 发出去（Cloudflare 的接口没有 trickle）；最多等 timeoutMs，不让慢的 STUN / TURN 拖住接通 */
export function gathered(pc: RTCPeerConnection, timeoutMs = 1000): Promise<void> {
  if (pc.iceGatheringState === 'complete') return Promise.resolve()
  return new Promise((resolve) => {
    const done = (): void => {
      clearTimeout(timer)
      pc.removeEventListener('icegatheringstatechange', check)
      resolve()
    }
    const check = (): void => { if (pc.iceGatheringState === 'complete') done() }
    const timer = setTimeout(done, timeoutMs)
    pc.addEventListener('icegatheringstatechange', check)
  })
}

/**
 * 一个参与者与 Cloudflare Realtime SFU 之间的媒体连接：
 * 两条 RTCPeerConnection，一条只发布自己的轨道（浏览器出 offer），一条只订阅别人的轨道（Cloudflare 出 offer）。
 * 分开之后两个方向的协商互不打架，各自一条串行队列（Cloudflare 官方 video-room 示例的做法）。
 * 本类不碰摄像头 / 麦克风的采集与释放，只负责把给它的轨道发出去、把订阅到的轨道交出来。
 */
export class RealtimeSession {
  private readonly pub: RTCPeerConnection
  /** 订阅连接：单独重建时整条换掉 */
  private sub: RTCPeerConnection
  private readonly pubQueue = new SerialQueue()
  /** 订阅的串行队列：单独重建时连同旧连接一起作废、换新的，旧连接上卡住的请求不挡新连接 */
  private subQueue = new SerialQueue()
  /** 当前订阅连接的代号；null = 服务器没开单独重建 */
  private subGen: number | null
  /** 订阅连接每换一次（开始重建、新连接建好）+1：异步步骤回来发现变了就作废，不报错、不重连 */
  private subEpoch = 0
  /** 正在进行的订阅侧重建：resetting = 等服务器换会话；connecting = 新连接已建、等连通 */
  private repair: { token: number; reason: SubscriberRepairReason; phase: 'resetting' | 'connecting'; timer: ReturnType<typeof setTimeout> } | null = null
  private repairSeq = 0
  /** 一个会话只单独重建一次：再坏就整体重连（新会话又可以重建一次） */
  private repairUsed = false
  private readonly published = new Map<TrackKind, { transceiver: RTCRtpTransceiver; trackName: string }>()
  private wanted = new Map<string, RemoteTrackRef>()
  private readonly pulled = new Map<string, { ref: RemoteTrackRef; mid: string }>()
  private readonly byMid = new Map<string, RemoteTrackRef>()
  private readonly retries = new Map<string, number>()
  private readonly disconnectTimers = new Map<RTCPeerConnection, ReturnType<typeof setTimeout>>()
  /** 连通过的连接：之后掉回 new / closed 说明对端把传输关了 */
  private readonly everConnected = new Set<RTCPeerConnection>()
  /** 正处于 disconnected 的连接从什么时候开始的（遥测） */
  private readonly disconnectedSince = new Map<RTCPeerConnection, number>()
  private retryTimer: ReturnType<typeof setTimeout> | undefined
  private syncQueued = false
  private closed = false
  private lost = false
  private state: MediaState = 'connecting'
  private readonly signaling: Signaling
  private readonly handlers: SessionHandlers

  constructor(iceServers: IceServerConfig[], signaling: Signaling, handlers: SessionHandlers, options: SessionOptions = {}) {
    this.signaling = signaling
    this.handlers = handlers
    const g = options.pullGeneration
    this.subGen = typeof g === 'number' && Number.isInteger(g) && g >= 0 ? g : null
    const config = rtcConfig(iceServers)
    this.pub = new RTCPeerConnection(config)
    try {
      this.sub = new RTCPeerConnection(config)
    } catch (e) {
      // 第二条建不起来：第一条没人接手，不关就一直占着
      this.pub.close()
      throw e
    }
    this.pub.addEventListener('connectionstatechange', () => this.onConnectionState(this.pub))
    this.watchSubscriber(this.sub)
  }

  private watchSubscriber(pc: RTCPeerConnection): void {
    pc.addEventListener('track', (event) => {
      // 换下来的旧订阅连接迟到的事件不算
      if (this.closed || pc !== this.sub) return
      const mid = event.transceiver.mid
      const ref = mid ? this.byMid.get(mid) : undefined
      if (ref) this.handlers.onRemoteTrack(ref, event.track)
    })
    pc.addEventListener('connectionstatechange', () => this.onConnectionState(pc))
  }

  /** 当前订阅连接的代号（服务器没开单独重建是 null） */
  get subGeneration(): number | null {
    return this.subGen
  }

  // ---------------------------------------------------------------- 发布

  /** 发布本地轨道（已经在发布的种类跳过）。返回后对方即可订阅 */
  publish(items: PublishItem[]): Promise<void> {
    return this.pubQueue.run(async () => {
      if (this.closed || this.lost) return
      const added = items
        .filter((i) => !this.published.has(i.kind))
        .map((i) => ({ kind: i.kind, transceiver: addSender(this.pub, i) }))
      if (!added.length) return
      try {
        await this.pub.setLocalDescription(await this.pub.createOffer())
        await gathered(this.pub)
        const tracks = added.map((a) => {
          if (a.transceiver.mid === null) throw new Error('浏览器没有分配 mid')
          return { mid: a.transceiver.mid, kind: a.kind }
        })
        const res = await this.signaling.publish(describe(this.pub.localDescription), tracks)
        await this.pub.setRemoteDescription(res.answer as RTCSessionDescriptionInit)
        const failed: TrackKind[] = []
        for (const a of added) {
          const hit = res.tracks.find((t) => t.mid === a.transceiver.mid)
          if (hit) this.published.set(a.kind, { transceiver: a.transceiver, trackName: hit.trackName })
          else failed.push(a.kind)
        }
        if (failed.length) throw new SignalingError(502, `发布失败：${failed.join(', ')}`)
      } catch (e) {
        if (this.closed) return
        await this.recoverPublisher(e, added.map((a) => a.transceiver))
        throw e
      }
    })
  }

/**
   * 换源不重新协商：摄像头开关、前后摄像头切换。没在发布这种轨道时返回 false。
   * 排在发布队列里：刚进通话、首次发布还没完成时点了关摄像头，要等发布完成再换，
   * 否则换源落空，发出去的是已经停掉的摄像头轨道，对方一直看不到画面。
   */
  replaceTrack(kind: TrackKind, track: MediaStreamTrack | null): Promise<boolean> {
    return this.pubQueue.run(async () => {
      const entry = this.published.get(kind)
      if (!entry || this.closed || this.lost) return false
      await entry.transceiver.sender.replaceTrack(track)
      return true
    })
  }

  /**
   * 正在共享时换画质：只改发送参数，不重新协商、不换轨道，声音和摄像头不受影响。
   * 排在发布队列里：首次发布还没完成时换的，等发布完再改。没在共享（或连接已经断了）返回 false；浏览器拒绝就抛错。
   */
  setScreenQuality(quality: ScreenQuality): Promise<boolean> {
    return this.pubQueue.run(async () => {
      const entry = this.published.get('Screen')
      if (!entry || this.closed || this.lost) return false
      const { sender } = entry.transceiver
      const next = screenEncoding(quality, sizeOf(sender.track))
      const apply = (encoding: RTCRtpEncodingParameters): Promise<void> => {
        const params = sender.getParameters()
        params.encodings = params.encodings?.length ? params.encodings.map((e) => ({ ...e, ...encoding })) : [encoding]
        return sender.setParameters(params)
      }
      try {
        await apply(next)
      } catch {
        // 旧浏览器不认限帧 / 缩放：至少把码率降下来
        await apply({ maxBitrate: next.maxBitrate })
      }
      return true
    })
  }

  isPublished(kind: TrackKind): boolean {
    return this.published.has(kind)
  }

  /** 取消发布（停止共享屏幕；带着电脑声音时两条一起，只协商一次）：协商式关闭，订阅方收到 TrackUnpublished 后各自停止接收 */
  unpublish(...kinds: TrackKind[]): Promise<void> {
    return this.pubQueue.run(async () => {
      if (this.closed || this.lost) return
      const entries = kinds.flatMap((kind) => {
        const entry = this.published.get(kind)
        this.published.delete(kind)
        return entry ? [entry] : []
      })
      if (!entries.length) return
      try {
        for (const entry of entries) entry.transceiver.stop()
        await this.pub.setLocalDescription(await this.pub.createOffer())
        await gathered(this.pub)
        const res = await this.signaling.unpublish(entries.map((e) => e.trackName), describe(this.pub.localDescription))
        if (res.answer) await this.pub.setRemoteDescription(res.answer as RTCSessionDescriptionInit)
        else await this.pub.setLocalDescription({ type: 'rollback' })
      } catch (e) {
        if (this.closed) return
        await this.recoverPublisher(e, [])
        throw e
      }
    })
  }

  /**
   * 发布方向协商失败后的处理：服务器在转发前就拒绝的（参数不对、重复发布），回滚本地 offer，连接照常可用；
   * 其余情况（Cloudflare 报错、超时、断网）请求可能已经生效也可能没有，这条连接的 SDP 状态说不清了，整体重连。
   */
  private async recoverPublisher(error: unknown, added: RTCRtpTransceiver[]): Promise<void> {
    if (error instanceof SignalingError && REJECTED_BEFORE_FORWARD.has(error.status) && this.pub.signalingState === 'have-local-offer') {
      try {
        await this.pub.setLocalDescription({ type: 'rollback' })
        for (const t of added) { try { t.stop() } catch { /* 已经停了 */ } }
        return
      } catch {
        // 回滚不了就走重连
      }
    }
    this.fail('publish', 'publish')
  }

  // ---------------------------------------------------------------- 订阅

  /** 声明"现在想收哪些轨道"：新增的去订阅，不要了的关闭。可以随时反复调用，内部串行对账 */
  setSubscriptions(refs: RemoteTrackRef[]): void {
    this.wanted = new Map(refs.map((r) => [keyOf(r), r]))
    for (const k of [...this.retries.keys()]) if (!this.wanted.has(k)) this.retries.delete(k)
    // 新的订阅连接已经建好、对方却都走了 / 不发了：没有东西可收，永远连不通，别等到超时去整体重连。
    // 还在等服务器换会话的，等换好再说（onReset 里同样判断），不能留在已经关掉的旧连接上
    if (this.repair?.phase === 'connecting' && !this.wanted.size) this.endRepair('cancelled')
    this.scheduleSync()
  }

  private scheduleSync(): void {
    // 等服务器换订阅会话期间没有可用的订阅连接：换好后按那时最新的 wanted 拉
    if (this.closed || this.lost || this.syncQueued || this.repair?.phase === 'resetting') return
    this.syncQueued = true
    const queue = this.subQueue
    queue
      .run(() => {
        if (queue === this.subQueue) this.syncQueued = false
        return this.sync()
      })
      .catch(() => undefined)
  }

  private async sync(): Promise<void> {
    if (this.closed || this.lost || this.repair?.phase === 'resetting') return
    // 这一轮对账属于哪条订阅连接、哪一代：中途换了连接就悄悄作废（不算失败，不重连）
    const pc = this.sub
    const gen = this.subGen
    const epoch = this.subEpoch
    const stale = (): boolean => this.closed || epoch !== this.subEpoch

    const removed = [...this.pulled.values()].filter((p) => !this.wanted.has(keyOf(p.ref)))
    if (removed.length) {
      for (const p of removed) {
        this.pulled.delete(keyOf(p.ref))
        this.byMid.delete(p.mid)
        this.handlers.onRemoteTrackGone(p.ref)
      }
      // 让 Cloudflare 停止转发；失败无妨（对方已经不发了）
      await this.signaling.closePulled(removed.map((p) => p.mid), gen).catch(() => undefined)
      if (stale()) return
    }

    const missing = [...this.wanted.values()].filter((r) => !this.pulled.has(keyOf(r)))
    if (!missing.length || this.closed) return

    let retry = false
    try {
      const res = await this.signaling.pull(missing.map((r) => ({ participantId: r.participantId, trackName: r.trackName })), gen)
      if (stale()) return
      for (const t of res.tracks) {
        const k = keyOf(t)
        const ref = this.wanted.get(k) ?? missing.find((m) => keyOf(m) === k)
        if (!ref) continue
        if (t.mid) {
          // 先登记 mid → 轨道，再应用 offer：track 事件在 setRemoteDescription 里就会触发
          this.pulled.set(k, { ref, mid: t.mid })
          this.byMid.set(t.mid, ref)
          this.retries.delete(k)
        } else {
          this.retries.set(k, (this.retries.get(k) ?? 0) + 1)
          retry = true
        }
      }
      if (res.requiresImmediateRenegotiation && res.offer) {
        await pc.setRemoteDescription(res.offer as RTCSessionDescriptionInit)
        if (stale()) return
        await pc.setLocalDescription(await pc.createAnswer())
        await gathered(pc)
        if (stale()) return
        // Cloudflare 收下 answer 才算这次订阅完成，之后才能做下一个变更
        await this.signaling.renegotiate(describe(pc.localDescription), gen)
        if (stale()) return
      }
    } catch (e) {
      // 已经换下来的旧连接上的请求失败（服务器按代号拒绝的正是它）：不算
      if (stale()) return
      this.fail('subscribe', 'subscribe')
      throw e
    }
    if (retry && !stale()) {
      const attempts = Math.min(...missing.filter((r) => !this.pulled.has(keyOf(r))).map((r) => this.retries.get(keyOf(r)) ?? 0))
      clearTimeout(this.retryTimer)
      this.retryTimer = setTimeout(() => this.scheduleSync(), pullRetryDelayMs(attempts))
      this.handlers.onPullRetry?.(attempts)
    }
  }

  // ---------------------------------------------------------------- 遥测（只读）

  /** 两条连接的统计。只读，不碰连接；出错的那条给 null */
  async stats(): Promise<SessionStats> {
    const pubKinds = new Map<string, TrackKind>()
    for (const [kind, entry] of this.published) if (entry.transceiver.mid) pubKinds.set(entry.transceiver.mid, kind)
    let subKinds = new Map<string, TrackKind>()
    for (const [mid, ref] of this.byMid) subKinds.set(mid, ref.kind)
    const disconnected = this.disconnected()
    const epoch = this.subEpoch
    const gen = this.subGen
    // 等服务器换订阅会话期间，手上的是已经关掉的旧连接：不读
    const subPc = this.repair?.phase === 'resetting' ? null : this.sub
    const read = async (pc: RTCPeerConnection | null): Promise<RTCStatsReport | null> => {
      if (this.closed || !pc) return null
      try {
        return await pc.getStats()
      } catch {
        return null
      }
    }
    const [pub, subRead] = await Promise.all([read(this.pub), read(subPc)])
    let sub = subRead
    // 采样期间换了订阅连接：这份订阅统计和 mid 对照都是旧连接的，扔掉
    if (epoch !== this.subEpoch) {
      sub = null
      subKinds = new Map()
    }
    return { pub, sub, pubKinds, subKinds, disconnected, ...(gen === null ? {} : { subGeneration: gen }) }
  }

  receivingScreen(mid: string, trackName: string): boolean {
    const ref = this.byMid.get(mid)
    return ref?.kind === 'Screen' && ref.trackName === trackName
  }

  connectionStates() {
    return { pub: this.pub.connectionState, sub: this.sub.connectionState }
  }

  /** 两条连接此刻各自是否处于 disconnected */
  disconnected(): { publish: boolean; subscribe: boolean } {
    return { publish: this.pub.connectionState === 'disconnected', subscribe: this.sub.connectionState === 'disconnected' }
  }

  /** 遥测回调出错不能打断连接的处理 */
  private notify(call: () => void): void {
    try {
      call()
    } catch {
      // ignore
    }
  }

  private endDisconnect(pc: RTCPeerConnection, recovered: boolean): void {
    const since = this.disconnectedSince.get(pc)
    if (since === undefined) return
    this.disconnectedSince.delete(pc)
    const episode: DisconnectEpisode = { connection: pc === this.pub ? 'publish' : 'subscribe', recovered, durationMs: Math.max(0, Date.now() - since) }
    this.notify(() => this.handlers.onDisconnectEpisode?.(episode))
  }

  // ---------------------------------------------------------------- 连接状态

  private onConnectionState(pc: RTCPeerConnection): void {
    // 换下来的旧订阅连接的事件不算
    if (this.closed || (pc !== this.pub && (pc !== this.sub || this.repair?.phase === 'resetting'))) return
    const timer = this.disconnectTimers.get(pc)
    const which = pc === this.pub ? 'publish' : 'subscribe'
    if (pc.connectionState === 'connected' && !this.everConnected.has(pc)) this.notify(() => this.handlers.onFirstConnected?.(which))
    if (pc.connectionState === 'connected') this.everConnected.add(pc)
    // 断开片段的记账：先于下面的处理（转 failed 会立刻触发重连、关掉这对连接）
    if (pc.connectionState === 'disconnected') {
      if (!this.disconnectedSince.has(pc)) this.disconnectedSince.set(pc, Date.now())
    } else {
      this.endDisconnect(pc, pc.connectionState === 'connected' || pc.connectionState === 'connecting')
    }
    if (this.repair && this.repairInterrupted(pc)) return
    if (pc.connectionState === 'failed') {
      this.lose('ice-failed', which)
    } else if (this.everConnected.has(pc) && (pc.connectionState === 'closed' || pc.connectionState === 'new')) {
      // 对端关闭了传输（Cloudflare 回收了会话）：按规范聚合状态会回到 new / closed，而不是 failed
      this.lose('transport-closed', which)
    } else if (pc.connectionState === 'disconnected') {
      // 换网络、信号抖动时会短暂断开，多半自己能恢复；过了宽限期再处理（订阅那条单独重建，否则整体重连）
      if (timer === undefined) {
        this.disconnectTimers.set(pc, setTimeout(() => {
          this.disconnectTimers.delete(pc)
          this.endDisconnect(pc, false)
          this.lose('ice-disconnected', which)
        }, DISCONNECT_GRACE_MS))
      }
    } else if (timer !== undefined) {
      clearTimeout(timer)
      this.disconnectTimers.delete(pc)
    }
    if (this.repair?.phase === 'connecting' && pc === this.sub && pc.connectionState === 'connected') this.endRepair('ok')
    this.reportState()
  }

  /** 重建当中又出问题：发布那条不再是 connected，或者新的订阅连接断开 / 失败 / 被关——不再等，直接整体重连。返回 true 表示已处理 */
  private repairInterrupted(pc: RTCPeerConnection): boolean {
    const state = pc.connectionState
    if (pc === this.pub) {
      if (state === 'connected') return false
      this.fail(state === 'failed' ? 'ice-failed' : state === 'closed' || state === 'new' ? 'transport-closed' : 'ice-disconnected', 'publish')
      return true
    }
    if (this.repair?.phase !== 'connecting') return false
    if (state !== 'disconnected' && state !== 'failed' && state !== 'closed') return false
    this.fail(state === 'failed' ? 'ice-failed' : state === 'disconnected' ? 'ice-disconnected' : 'transport-closed', 'subscribe')
    return true
  }

  /** 连接层的故障：订阅那条能单独重建就重建，否则整体重连 */
  private lose(reason: SubscriberRepairReason, connection: 'publish' | 'subscribe'): void {
    if (connection === 'subscribe' && this.canRepair()) this.startRepair(reason)
    else this.fail(reason, connection)
  }

  /** 只在：服务器开了、这个会话还没单独重建过、订阅那条连通过、发布那条此刻 connected、确实有想收的轨道 */
  private canRepair(): boolean {
    return !this.closed && !this.lost && !this.repair && !this.repairUsed && this.subGen !== null
      && typeof this.signaling.resetPull === 'function'
      && this.everConnected.has(this.sub) && this.pub.connectionState === 'connected' && this.wanted.size > 0
  }

  private startRepair(reason: SubscriberRepairReason): void {
    const gen = this.subGen
    const resetPull = this.signaling.resetPull
    if (gen === null || !resetPull) return
    this.repairUsed = true
    const token = ++this.repairSeq
    const old = this.sub
    const failure = this.connectionStates()
    // 作废旧订阅连接上的一切：排着的对账、重试、宽限计时、还在路上的请求（回来时 epoch 对不上）
    this.subEpoch++
    this.subQueue.close()
    this.subQueue = new SerialQueue()
    this.syncQueued = false
    clearTimeout(this.retryTimer)
    this.retryTimer = undefined
    const timer = this.disconnectTimers.get(old)
    if (timer !== undefined) clearTimeout(timer)
    this.disconnectTimers.delete(old)
    this.endDisconnect(old, false)
    this.everConnected.delete(old)
    const gone = [...this.pulled.values()].map((p) => p.ref)
    this.pulled.clear()
    this.byMid.clear()
    this.retries.clear()
    try { old.close() } catch { /* 已经关了 */ }
    this.repair = { token, reason, phase: 'resetting', timer: setTimeout(() => this.repairTimedOut(token), SUBSCRIBER_REPAIR_TIMEOUT_MS) }
    this.notify(() => this.handlers.onSubscriberRepairStart?.(reason, failure.pub, failure.sub))
    // 旧连接上的远端轨道已经停了：先交回去，新连接上拉到再交新的（同一路不会两条一起播）
    for (const ref of gone) this.handlers.onRemoteTrackGone(ref)
    this.reportState()

    let reset: Promise<{ pullGeneration: number; iceServers: IceServerConfig[] }>
    try {
      reset = resetPull.call(this.signaling, gen)
    } catch (e) {
      reset = Promise.reject(e)
    }
    reset.then(
      (res) => this.onReset(token, res),
      () => { if (this.repair?.token === token) this.fail(reason, 'subscribe') },
    )
  }

  private onReset(token: number, res: { pullGeneration: number; iceServers: IceServerConfig[] }): void {
    const repair = this.repair
    if (this.closed || this.lost || repair?.token !== token || repair.phase !== 'resetting') return
    const g = res?.pullGeneration
    if (this.subGen === null || !Number.isSafeInteger(g) || g !== this.subGen + 1 || !Array.isArray(res.iceServers)) {
      this.fail(repair.reason, 'subscribe')
      return
    }
    let pc: RTCPeerConnection
    try {
      pc = new RTCPeerConnection(rtcConfig(res.iceServers))
    } catch {
      this.fail(repair.reason, 'subscribe')
      return
    }
    this.sub = pc
    this.subGen = g
    this.subEpoch++
    repair.phase = 'connecting'
    this.watchSubscriber(pc)
    this.reportState()
    // 按此刻最新的 wanted 拉（重建期间可能有人进出）；已经没有想收的就不用等了
    if (!this.wanted.size) this.endRepair('cancelled')
    this.scheduleSync()
  }

  private repairTimedOut(token: number): void {
    if (this.repair?.token === token) this.fail(this.repair.reason, 'subscribe')
  }

  private endRepair(outcome: SubscriberRepairOutcome): void {
    const repair = this.repair
    if (!repair) return
    clearTimeout(repair.timer)
    this.repair = null
    this.notify(() => this.handlers.onSubscriberRepairEnd?.(outcome))
    if (outcome !== 'fallback') this.reportState()
  }

  private reportState(): void {
    // 还没协商过的那条连接停在 new，不算
    const states = [this.pub, this.sub].map((pc) => pc.connectionState).filter((s) => s !== 'new')
    // 订阅侧重建当中：发布那条好好的，但收不到对方，算不稳定
    const next: MediaState = this.repair || states.some((s) => s === 'disconnected' || s === 'failed')
      ? 'unstable'
      : states.length > 0 && states.every((s) => s === 'connected') ? 'connected' : 'connecting'
    if (next !== this.state) {
      this.state = next
      this.handlers.onState?.(next)
    }
  }

  private fail(reason: string, connection: 'publish' | 'subscribe'): void {
    if (this.lost || this.closed) return
    this.lost = true
    // 单独重建没成：先报结束，再整体重连
    this.endRepair('fallback')
    this.handlers.onConnectionLost(reason, connection)
  }

  /** 关闭两条连接。本地采集的轨道不在这里停（重连时还要接着用） */
  close(): void {
    if (this.closed) return
    this.closed = true
    this.pubQueue.close()
    this.subQueue.close()
    // 关掉的会话不再回调：重建中被关的由调用方自己收尾
    if (this.repair) clearTimeout(this.repair.timer)
    this.repair = null
    clearTimeout(this.retryTimer)
    for (const t of this.disconnectTimers.values()) clearTimeout(t)
    this.disconnectTimers.clear()
    for (const pc of [...this.disconnectedSince.keys()]) this.endDisconnect(pc, false)
    this.pub.close()
    this.sub.close()
  }
}
