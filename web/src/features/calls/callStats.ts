import type { TelemetryStat } from '@/features/remote/telemetry'
import { Series } from '@/features/remote/viewerTelemetry'
import type { DisconnectEpisode, TrackKind } from './rtc/RealtimeSession'

// 通话的音视频质量汇总（docs/DESIGN.md"通话遥测"）：每隔几秒喂进两条连接的 getStats 结果，按实际间隔算增量，
// 攒成"声音断了几次、听着卡不卡、视频冻了多久、走的什么线路、麦克风采到过声音没有"。
// 纯计算：不碰网络、不碰 DOM，时间由调用方传进来，单元测试直接喂假的 Map。
// 隐私：候选只取 candidateType / protocol / relayProtocol 三个枚举，地址、端口、url 一概不读；mid、trackIdentifier 只用来对照，不上报。

/** 两次采样隔得比这还久：页面被冻结过，这一段不进比率类的统计（丢包‰、帧率……），累计类照加 */
export const FROZEN_WINDOW_MS = 15_000
/** 麦克风开着却连续这么久没有能量，才算"采到的是零" */
export const MIC_SILENT_MIN_MS = 15_000

export type CandidateType = 'host' | 'srflx' | 'prflx' | 'relay'
export interface CallPathEnd { localType: CandidateType; protocol: 'udp' | 'tcp' | null; relayProtocol: 'udp' | 'tcp' | 'tls' | null }
export interface CallDisconnects { count: number; recovered: number; withMedia: number; longestMs: number }
export interface CallPathTelemetry {
  segments?: { pub: CallPathEnd | null; sub: CallPathEnd | null; seconds: number }[]
  pub: CallPathEnd | null
  sub: CallPathEnd | null
  rttMs: TelemetryStat | null
  disconnects: CallDisconnects
  publishDisconnects: CallDisconnects
  subscribeDisconnects: CallDisconnects
}

export interface CallAudioQuality {
  seconds: number
  lossPermille: TelemetryStat | null
  concealPermille: TelemetryStat | null
  jitterBufferMs: TelemetryStat | null
  concealmentEvents: number | null
  outages: number
  outageMsTotal: number
  longestOutageMs: number
  /** 断流中从拆掉旧连接到首次观测到新声音包的部分。 */
  rebuildGapMs: number
}

export interface CallVideoQuality {
  receiveSeconds: number
  fps: TelemetryStat | null
  height: TelemetryStat | null
  freezes: number | null
  freezeMs: number | null
  sendSeconds: number
  sentFps: TelemetryStat | null
  sentHeight: TelemetryStat | null
  limitedByBandwidthSeconds: number | null
  limitedByCpuSeconds: number | null
  resolutionChanges: number | null
  receivedKbps: TelemetryStat | null
  sentKbps: TelemetryStat | null
  lossPermille: TelemetryStat | null
  nackCount: number | null
  pliCount: number | null
  firCount: number | null
  retransmittedPacketsReceived: number | null
  retransmittedPacketsSent: number | null
}

export interface CallStatsSummary {
  path: CallPathTelemetry | null
  audio: CallAudioQuality | null
  video: CallVideoQuality | null
  screen: CallVideoQuality | null
  micEverHadEnergy: boolean | null
  micSilentLongestMs: number | null
}

/** RTCStatsReport 用得到的那两样（测试里直接给 Map） */
export interface StatsReportLike {
  forEach(cb: (value: any) => void): void
  get(id: string): unknown
}

export interface CallStatsInput {
  /** 采样时刻（毫秒，Date.now()：页面被冻结时它照样往前走，冻结才看得出来） */
  at: number
  /** 这次采样来自哪一对连接：重连换了连接就是另一个值，计数器从新连接重新起算 */
  session: unknown
  /** 只换接收连接时，发送侧的 RTP 计数器仍然连续。 */
  subGeneration?: number
  pub: StatsReportLike | null
  sub: StatsReportLike | null
  /** 发布连接：mid → 种类 */
  pubKinds: ReadonlyMap<string, TrackKind>
  /** 订阅连接：mid → 种类（说话声音和共享屏幕带的电脑声音靠它分开） */
  subKinds: ReadonlyMap<string, TrackKind>
  /** 两条连接此刻是否处于 disconnected */
  disconnected: { publish: boolean; subscribe: boolean }
  /** 麦克风开着：用户没静音、轨道还活着 */
  micActive: boolean
  /** 自己的摄像头真开着（关着时发的是每秒两帧的黑画面占位，不算视频） */
  localCamOn: boolean
  /** 对方有人开着摄像头（同上，对方的占位画面不算） */
  remoteCamOn: boolean
  /** 有开着麦克风的远端说话轨道。关麦或离开期间不累计重建空档。 */
  remoteVoiceActive?: boolean
}

export interface CallStatsSampleResult {
  /** 仅在本地交给提示信令作轨道匹配；mid 不进遥测。 */
  screenStruggling?: string
  /** 已经收到过对方说话声音的包 */
  voicePackets: boolean
  /** 对方的摄像头或共享屏幕已有成功解码的帧。 */
  videoDecoded: boolean
}

type Stats = Record<string, unknown>

const num = (v: unknown): number | null => (typeof v === 'number' && Number.isFinite(v) ? v : null)
const str = (v: unknown): string | null => (typeof v === 'string' ? v : null)

/**
 * 累计计数器的增量。这个对象第一次出现时按 0 起算（新连接、新订阅的计数器本来就从 0 开始）；
 * 变小了（对象被换掉）当 0，不让负数混进去。字段拿不到是 null。
 */
function delta(cur: Stats, prev: Stats | undefined, field: string): number | null {
  const c = num(cur[field])
  if (c === null) return null
  const p = prev ? num(prev[field]) ?? 0 : 0
  return Math.max(0, c - p)
}

const CANDIDATE_TYPES: readonly string[] = ['host', 'srflx', 'prflx', 'relay']

/** 选中的那对候选里本地那一端：只取类型和协议 */
function list(report: StatsReportLike): Stats[] {
  const all: Stats[] = []
  report.forEach((s: unknown) => { if (s && typeof s === 'object') all.push(s as Stats) })
  return all
}

function selectedPath(report: StatsReportLike, all: Stats[]): { end: CallPathEnd | null; rttMs: number | null } {
  let p: Stats | undefined
  for (const s of all) {
    const id = s.type === 'transport' ? str(s.selectedCandidatePairId) : null
    const hit = id ? report.get(id) : undefined
    if (hit && typeof hit === 'object') {
      p = hit as Stats
      break
    }
  }
  // Firefox 没有 transport：选中的那对自己带 selected
  p ??= all.find((s) => s.type === 'candidate-pair' && (s.selected === true || (s.nominated === true && s.state === 'succeeded')))
  if (!p) return { end: null, rttMs: null }
  const rtt = num(p.currentRoundTripTime)
  const localId = str(p.localCandidateId)
  const local = localId ? report.get(localId) as Stats | undefined : undefined
  const type = str(local?.candidateType)
  if (!local || !type || !CANDIDATE_TYPES.includes(type)) return { end: null, rttMs: rtt === null ? null : rtt * 1000 }
  const protocol = str(local.protocol)
  const relay = str(local.relayProtocol)
  return {
    end: {
      localType: type as CandidateType,
      protocol: protocol === 'udp' || protocol === 'tcp' ? protocol : null,
      relayProtocol: relay === 'udp' || relay === 'tcp' || relay === 'tls' ? relay : null,
    },
    rttMs: rtt === null ? null : rtt * 1000,
  }
}

class VideoAgg {
  receiveMs = 0
  sendMs = 0
  readonly fps = new Series()
  readonly height = new Series()
  readonly sentFps = new Series()
  readonly sentHeight = new Series()
  freezes: number | null = null
  freezeMs: number | null = null
  bandwidthS: number | null = null
  cpuS: number | null = null
  resolutionChanges: number | null = null
  readonly receivedKbps = new Series()
  readonly sentKbps = new Series()
  readonly lossPermille = new Series()
  nackCount: number | null = null
  pliCount: number | null = null
  firCount: number | null = null
  retransmittedPacketsReceived: number | null = null
  retransmittedPacketsSent: number | null = null

  receive(s: Stats, p: Stats | undefined, windowMs: number): void {
    this.nackCount = add(this.nackCount, delta(s, p, 'nackCount'))
    this.pliCount = add(this.pliCount, delta(s, p, 'pliCount'))
    this.firCount = add(this.firCount, delta(s, p, 'firCount'))
    this.retransmittedPacketsReceived = add(this.retransmittedPacketsReceived, delta(s, p, 'retransmittedPacketsReceived'))
    if (!p || windowMs <= 0) return
    const bytes = delta(s, p, 'bytesReceived')
    if (bytes !== null && num(p.bytesReceived) !== null) this.receivedKbps.add(bytes * 8 / windowMs)
    const received = delta(s, p, 'packetsReceived')
    const lost = delta(s, p, 'packetsLost')
    if (lost !== null && received !== null && num(p.packetsReceived) !== null && num(p.packetsLost) !== null && received + lost > 0)
      this.lossPermille.add(1000 * lost / (received + lost))
  }

  send(s: Stats, p: Stats | undefined, windowMs: number): void {
    this.retransmittedPacketsSent = add(this.retransmittedPacketsSent, delta(s, p, 'retransmittedPacketsSent'))
    if (!p || windowMs <= 0) return
    const bytes = delta(s, p, 'bytesSent')
    if (bytes !== null && num(p.bytesSent) !== null) this.sentKbps.add(bytes * 8 / windowMs)
  }

  report(): CallVideoQuality | null {
    if (this.receiveMs <= 0 && this.sendMs <= 0 && !this.fps.samples && !this.sentFps.samples) return null
    return {
      receiveSeconds: Math.round(this.receiveMs / 1000),
      fps: stat(this.fps),
      height: stat(this.height),
      freezes: this.freezes,
      freezeMs: this.freezeMs === null ? null : Math.round(this.freezeMs),
      sendSeconds: Math.round(this.sendMs / 1000),
      sentFps: stat(this.sentFps),
      sentHeight: stat(this.sentHeight),
      limitedByBandwidthSeconds: this.bandwidthS === null ? null : Math.round(this.bandwidthS),
      limitedByCpuSeconds: this.cpuS === null ? null : Math.round(this.cpuS),
      resolutionChanges: this.resolutionChanges,
      receivedKbps: stat(this.receivedKbps),
      sentKbps: stat(this.sentKbps),
      lossPermille: stat(this.lossPermille),
      nackCount: this.nackCount,
      pliCount: this.pliCount,
      firCount: this.firCount,
      retransmittedPacketsReceived: this.retransmittedPacketsReceived,
      retransmittedPacketsSent: this.retransmittedPacketsSent,
    }
  }
}

const stat = (s: Series): TelemetryStat | null => (s.samples ? s.stat() : null)
const add = (total: number | null, d: number | null): number | null => (d === null ? total : (total ?? 0) + d)

export function createCallStats() {
  /** 上一次各统计对象的值：键是"哪条连接:stats id"，换了连接整个清掉 */
  let prev = new Map<string, Stats>()
  let lastAt: number | null = null
  let lastSession: unknown = undefined
  let lastGeneration = 0
  let poorScreenMs = 0
  let nextHintAt = 0
  let previousScreen: string | null = null
  let pathObserved = false
  let lastPackets: { sent: boolean | null; received: boolean | null } | null = null
  const segments: { pub: CallPathEnd | null; sub: CallPathEnd | null; ms: number }[] = []
  let sampled = false

  let audioMs = 0
  const loss = new Series()
  const conceal = new Series()
  const jitterBuffer = new Series()
  let concealmentEvents: number | null = null
  let outages = 0
  let outageMsTotal = 0
  let longestOutageMs = 0
  let outageRun = 0
  let voicePackets = false
  let gapSince: number | null = null
  let rebuildGapMs = 0

  const video = new VideoAgg()
  const screen = new VideoAgg()

  const path: { pub: CallPathEnd | null; sub: CallPathEnd | null } = { pub: null, sub: null }
  const rtt = new Series()
  const emptyDisconnects = (): CallDisconnects => ({ count: 0, recovered: 0, withMedia: 0, longestMs: 0 })
  const disconnects = emptyDisconnects()
  const byDirection = { publish: emptyDisconnects(), subscribe: emptyDisconnects() }
  const prevDisconnected = { publish: false, subscribe: false }
  const mediaDuring = { publish: false, subscribe: false }

  let micEnergySeen = false
  let micEverHadEnergy = false
  let micSilentRun = 0
  let micSilentLongest = 0

  function beginRebuild(at: number, expectingVoice: boolean): void {
    if (voicePackets && expectingVoice) gapSince ??= at
    voicePackets = false
  }

  function recordOutage(ms: number): void {
    if (ms <= 0) return
    if (outageRun === 0) outages++
    outageRun += ms
    outageMsTotal += ms
    longestOutageMs = Math.max(longestOutageMs, outageRun)
  }

  function kindOf(kinds: ReadonlyMap<string, TrackKind>, s: Stats): TrackKind | null {
    const mid = str(s.mid)
    // 有 mid 却对不上：那条订阅已经关了，不算
    if (mid !== null) return kinds.get(mid) ?? null
    // 浏览器不给 mid：只能按媒体种类猜（分不出屏幕和电脑声音）
    return s.kind === 'audio' ? 'Audio' : s.kind === 'video' ? 'Video' : null
  }

  function sample(input: CallStatsInput): CallStatsSampleResult {
    const newSession = input.session !== lastSession
    const newSub = newSession || (input.subGeneration ?? 0) !== lastGeneration
    lastGeneration = input.subGeneration ?? 0
    if (newSub) {
      previousScreen = null
      poorScreenMs = 0
      if (!newSession) for (const k of prev.keys()) if (k.startsWith('sub:')) prev.delete(k)
      voicePackets = false
      prevDisconnected.subscribe = mediaDuring.subscribe = false
      path.sub = null
    }
    if (newSession) {
      path.pub = null
      prev = new Map()
      lastAt = null
      lastSession = input.session
      prevDisconnected.publish = mediaDuring.publish = false
      if (gapSince === null) outageRun = 0
      micSilentRun = 0
    }
    const dt = lastAt === null ? null : Math.max(0, input.at - lastAt)
    const frozen = dt !== null && dt > FROZEN_WINDOW_MS
    /** 这一窗口能进比率类统计 */
    const rated = dt !== null && !frozen
    lastAt = input.at
    sampled = true
    const next = new Map<string, Stats>()

    // ---- 收：订阅连接
    let voice = false
    let videoDecoded = false
    let poorMid: string | null = null
    let recv = 0
    let lost = 0
    let concealed: number | null = null
    let samples: number | null = null
    let jbDelay = 0
    let jbEmitted = 0
    let outage = false
    let receivedPackets = 0
    let sentPackets = 0
    let comparableSent = false
    let comparableReceived = false
    if (input.sub) {
      for (const s of list(input.sub)) {
        if (s.type !== 'inbound-rtp' || typeof s.id !== 'string') continue
        const key = `sub:${s.id}`
        const p = prev.get(key)
        next.set(key, s)
        const dRecv = delta(s, p, 'packetsReceived')
        if (p && dRecv !== null && num(p.packetsReceived) !== null) comparableReceived = true
        if (p) receivedPackets += dRecv ?? 0
        const kind = kindOf(input.subKinds, s)
        if (s.kind === 'audio' && kind === 'Audio') {
          voice = true
          if ((num(s.packetsReceived) ?? 0) > 0) voicePackets = true
          const dConcealed = delta(s, p, 'concealedSamples')
          const dSamples = delta(s, p, 'totalSamplesReceived')
          const dAudible = dConcealed === null ? null : Math.max(0, dConcealed - (delta(s, p, 'silentConcealedSamples') ?? 0))
          // 比率只算两次采样之间的：第一次见到的对象，按 0 起算的增量是从它建立以来的，不属于这个窗口
          if (p) {
            recv += dRecv ?? 0
            lost += delta(s, p, 'packetsLost') ?? 0
            if (dAudible !== null && dSamples !== null) {
              concealed = (concealed ?? 0) + dAudible
              samples = (samples ?? 0) + dSamples
            }
            const dDelay = delta(s, p, 'jitterBufferDelay')
            const dEmitted = delta(s, p, 'jitterBufferEmittedCount')
            if (dDelay !== null && dEmitted !== null) {
              jbDelay += dDelay
              jbEmitted += dEmitted
            }
          }
          concealmentEvents = add(concealmentEvents, delta(s, p, 'concealmentEvents'))
          // 长断流时补偿可能已转为静音。连接已断、仍有补偿或前一拍已确认断流才计入；正常 DTX 不算。
          if (rated && p && (num(p.packetsReceived) ?? 0) > 0 && dRecv === 0 && input.remoteVoiceActive !== false &&
              (input.disconnected.subscribe || (dConcealed ?? 0) > 0 || outageRun > 0)) outage = true
        } else if (s.kind === 'video' && (kind === 'Video' || kind === 'Screen')) {
          if (kind === 'Video' && !input.remoteCamOn) continue
          if ((num(s.framesDecoded) ?? 0) > 0) videoDecoded = true
          if (kind === 'Screen' && p && rated && dt > 0 && dt <= 3500 && !input.disconnected.subscribe &&
            dRecv !== null && num(p.packetsReceived) !== null && num(p.packetsLost) !== null) {
            const missed = delta(s, p, 'packetsLost')
            // 静止画面可能长期无包。只对有足够样本的连续高丢包发建议，不使用浏览器的冻结计数。
            if (missed !== null && dRecv > 0 && dRecv + missed >= 20 && missed >= (dRecv + missed) * 0.05)
              poorMid = str(s.mid)
          }
          const agg = kind === 'Video' ? video : screen
          agg.receive(s, p, rated && !newSub ? dt : 0)
          if (!newSub && dt !== null) agg.receiveMs += dt
          agg.freezes = add(agg.freezes, delta(s, p, 'freezeCount'))
          const dFreeze = delta(s, p, 'totalFreezesDuration')
          agg.freezeMs = add(agg.freezeMs, dFreeze === null ? null : dFreeze * 1000)
          if (rated) {
            const fps = num(s.framesPerSecond)
            const height = num(s.frameHeight)
            if (fps !== null) agg.fps.add(fps)
            if (height !== null) agg.height.add(height)
          }
        }
      }
    }
    if (voice) {
      if (!newSub && dt !== null) audioMs += dt
      if (rated) {
        if (recv + lost > 0) loss.add((lost / (recv + lost)) * 1000)
        if (concealed !== null && samples !== null && samples > 0) conceal.add((concealed / samples) * 1000)
        if (jbEmitted > 0) jitterBuffer.add((jbDelay / jbEmitted) * 1000)
      }
    }
    if (gapSince !== null) {
      // 跨重建时没有可比的 RTP 计数器，从拆连接到确认恢复单独计时，不重复加采样窗口。
      if (voicePackets || input.remoteVoiceActive === false) {
        const ms = Math.max(0, input.at - gapSince)
        rebuildGapMs += ms
        recordOutage(ms)
        gapSince = null
        outageRun = 0
      }
    } else if (outage && dt !== null) {
      recordOutage(dt)
    } else {
      outageRun = 0
    }

    // ---- 发：发布连接
    let micSource: string | null = null
    const audioSources: Stats[] = []
    const pubList = input.pub ? list(input.pub) : []
    const subList = input.sub ? list(input.sub) : []
    if (input.pub) {
      for (const s of pubList) {
        if (typeof s.id !== 'string') continue
        if (s.type === 'media-source' && s.kind === 'audio') audioSources.push(s)
        if (s.type !== 'outbound-rtp') continue
        const key = `pub:${s.id}`
        const p = prev.get(key)
        next.set(key, s)
        const dSent = delta(s, p, 'packetsSent')
        if (p && dSent !== null && num(p.packetsSent) !== null) {
          comparableSent = true
          sentPackets += dSent
        }
        const kind = kindOf(input.pubKinds, s)
        if (s.kind === 'audio' && kind === 'Audio') {
          micSource = str(s.mediaSourceId) ?? micSource
          continue
        }
        if (s.kind !== 'video' || (kind !== 'Video' && kind !== 'Screen')) continue
        if (kind === 'Video' && !input.localCamOn) continue
        const agg = kind === 'Video' ? video : screen
        agg.send(s, p, rated ? dt : 0)
        if (dt !== null) agg.sendMs += dt
        const limits = s.qualityLimitationDurations as Stats | undefined
        const prevLimits = p?.qualityLimitationDurations as Stats | undefined
        if (limits && typeof limits === 'object') {
          agg.bandwidthS = add(agg.bandwidthS, delta(limits, prevLimits, 'bandwidth'))
          agg.cpuS = add(agg.cpuS, delta(limits, prevLimits, 'cpu'))
        }
        agg.resolutionChanges = add(agg.resolutionChanges, delta(s, p, 'qualityLimitationResolutionChanges'))
        if (rated) {
          const fps = num(s.framesPerSecond)
          const height = num(s.frameHeight)
          if (fps !== null) agg.sentFps.add(fps)
          if (height !== null) agg.sentHeight.add(height)
        }
      }
      // 麦克风的那条 media-source：按 outbound-rtp 指过去的找；浏览器不给对照时只有一条才认（另一条可能是电脑声音）
      const source = micSource !== null
        ? audioSources.find((s) => s.id === micSource)
        : audioSources.length === 1 ? audioSources[0] : undefined
      if (source) {
        const key = `pub:${String(source.id)}`
        const p = prev.get(key)
        next.set(key, source)
        const dEnergy = delta(source, p, 'totalAudioEnergy')
        if (dEnergy !== null) {
          micEnergySeen = true
          if (dEnergy > 0) micEverHadEnergy = true
          if (rated && input.micActive && dEnergy === 0) {
            micSilentRun += dt ?? 0
            micSilentLongest = Math.max(micSilentLongest, micSilentRun)
          } else {
            micSilentRun = 0
          }
        }
      } else {
        micSilentRun = 0
      }
    }

    // ---- 线路
    const pubPath = input.pub ? selectedPath(input.pub, pubList) : null
    const subPath = input.sub ? selectedPath(input.sub, subList) : null
    if (pubPath?.end) path.pub = pubPath.end
    if (subPath?.end) path.sub = subPath.end
    // 只计两次采样都看见同一路径的时间，跨换代、冻结、未选出候选的窗口不补猜。
    const pub = pubPath?.end ?? null
    const sub = subPath?.end ?? null
    const previous = segments.at(-1)
    const same = (a: CallPathEnd | null, b: CallPathEnd | null) =>
      a?.localType === b?.localType && a?.protocol === b?.protocol && a?.relayProtocol === b?.relayProtocol
    if (pub || sub) {
      if (previous && pathObserved && !newSub && rated && same(previous.pub, pub) && same(previous.sub, sub)) previous.ms += dt
      else {
        segments.push({ pub, sub, ms: 0 })
        if (segments.length > 8) segments.shift()
      }
    }
    pathObserved = !!(pub || sub)
    lastPackets = {
      sent: rated && comparableSent ? sentPackets > 0 : null,
      received: rated && comparableReceived ? receivedPackets > 0 : null,
    }
    if (!frozen) {
      // 两条连到的是同一台 SFU：取大的那个，宁可报得悲观
      const rtts = [pubPath?.rttMs, subPath?.rttMs].filter((v): v is number => typeof v === 'number')
      if (rtts.length) rtt.add(Math.max(...rtts))
    }

    // 仅看发生断开的那条连接。发布侧有发包不代表对方成功收到。
    for (const c of ['publish', 'subscribe'] as const) {
      const packets = c === 'publish' ? sentPackets : receivedPackets
      if (input.disconnected[c] && prevDisconnected[c] && rated && packets > 0) mediaDuring[c] = true
      prevDisconnected[c] = input.disconnected[c]
    }

    prev = next
    if (poorMid === null || previousScreen !== poorMid) poorScreenMs = 0
    previousScreen = poorMid
    if (poorMid && dt !== null) {
      poorScreenMs += dt
      if (poorScreenMs >= 16_000 && input.at >= nextHintAt) {
        nextHintAt = input.at + 60_000
        return { voicePackets, videoDecoded, screenStruggling: poorMid }
      }
    }
    return { voicePackets, videoDecoded }
  }

  /** RealtimeSession 报来的一次 disconnected 片段（结束时报） */
  function disconnectEnded(e: DisconnectEpisode): void {
    // 两次断开之间可能来不及采样。下一段的第一拍不能把中间恢复时收到的包算进去。
    prevDisconnected[e.connection] = false
    for (const counter of [disconnects, byDirection[e.connection]]) {
      counter.count++
      if (e.recovered) counter.recovered++
      if (mediaDuring[e.connection]) counter.withMedia++
      counter.longestMs = Math.max(counter.longestMs, Math.max(0, Math.round(e.durationMs)))
    }
    mediaDuring[e.connection] = false
  }

  function report(at = lastAt ?? 0): CallStatsSummary {
    const pendingGap = gapSince === null ? 0 : Math.max(0, at - gapSince)
    const hasAudio = audioMs > 0 || loss.samples > 0 || outages > 0 || pendingGap > 0
    return {
      path: sampled || disconnects.count
        ? {
            pub: path.pub ? { ...path.pub } : null, sub: path.sub ? { ...path.sub } : null, rttMs: stat(rtt),
            ...(segments.length ? { segments: segments.map(({ pub, sub, ms }) => ({ pub, sub, seconds: Math.round(ms / 1000) })) } : {}),
            disconnects: { ...disconnects }, publishDisconnects: { ...byDirection.publish }, subscribeDisconnects: { ...byDirection.subscribe },
          }
        : null,
      audio: hasAudio
        ? {
            seconds: Math.round(audioMs / 1000),
            lossPermille: stat(loss),
            concealPermille: stat(conceal),
            jitterBufferMs: stat(jitterBuffer),
            concealmentEvents,
            outages: outages + (pendingGap > 0 && !outageRun ? 1 : 0),
            outageMsTotal: Math.round(outageMsTotal + pendingGap),
            longestOutageMs: Math.round(Math.max(longestOutageMs, outageRun + pendingGap)),
            rebuildGapMs: Math.round(rebuildGapMs + pendingGap),
          }
        : null,
      video: video.report(),
      screen: screen.report(),
      micEverHadEnergy: micEnergySeen ? micEverHadEnergy : null,
      micSilentLongestMs: micEnergySeen ? (micSilentLongest >= MIC_SILENT_MIN_MS ? Math.round(micSilentLongest) : 0) : null,
    }
  }

  function packetSnapshot(at: number) {
    if (lastAt === null || !lastPackets || at < lastAt || at - lastAt > FROZEN_WINDOW_MS) return undefined
    return { ...lastPackets, ageMs: Math.round(at - lastAt) }
  }

  return { sample, beginRebuild, disconnectEnded, report, packetSnapshot }
}

export type CallStats = ReturnType<typeof createCallStats>
