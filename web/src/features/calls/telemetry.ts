import { createCallStats, type CallAudioQuality, type CallPathTelemetry, type CallVideoQuality } from './callStats'

/**
 * 通话的重连遥测：每次重新加入 / 重新发布是什么触发的、花了多久、结果如何，以及怎么离开的。
 * 线上弱网那一方十几分钟里重连好几次，事后只剩 call_participants.replaces_id 一串，看不出原因——这里补上。
 * 只记固定的代码和数字，不带地址、候选、设备名。服务端（CallTelemetrySanitizer）按同一份白名单再清洗一遍，两边要一起改。
 */

/** 触发重建的来源 */
export type RebuildReason =
  /** RealtimeSession：ICE 失败 / 断开超过宽限期 / 对端关了传输 */
  | 'ice-failed' | 'ice-disconnected' | 'transport-closed'
  /** RealtimeSession：发布 / 订阅的信令走到一半结果不明 */
  | 'publish-error' | 'subscribe-error'
  /** 进入通话时第一次发布就失败，且连接没报断 */
  | 'first-publish'
  /** 在后台待久了、采集被暂停过，回到前台重新发布 */
  | 'background'
  /** 和服务器对账时发现自己已经不在通话里（心跳 410、断网太久被清理） */
  | 'server-removed'
  /** 服务器广播自己离开：心跳超时被清理 / 其它原因 */
  | 'server-timeout' | 'server-left'
  /** 麦克风拔掉又找回来了，旧的音频轨道可能被 Cloudflare 回收，重新发布 */
  | 'mic-restored'
  /** RealtimeSession 报了没见过的原因（代码改了这里没跟上） */
  | 'session-other'

export type RebuildConnection = 'publish' | 'subscribe'
/** pending：还在重连；ok：重新发布成功；failed：多轮都不行，放弃；ended：重连途中发现通话结束 / 被别的设备顶掉；aborted：重连途中自己收场了 */
export type RebuildOutcome = 'pending' | 'ok' | 'failed' | 'ended' | 'aborted'
/** hangup：自己挂断；unload：关页面 / 刷新；ended：通话结束了（对方挂断、发起人结束、被服务器结束）；replaced：被自己别的设备顶掉；
 * lost：重连多次放弃；setup-failed：加入后本地建不起通话；dispose：页面上的通话模块被销毁；
 * update / stale-chunk / reauth：关页面是我们自己发起的——点了更新、旧分片自动刷新、登录过期跳去重新验证（pwa/navigationReason） */
export type LeaveMode = 'hangup' | 'unload' | 'ended' | 'replaced' | 'lost' | 'setup-failed' | 'dispose' | 'update' | 'stale-chunk' | 'reauth'

/** 这台设备是怎么进这通通话的：自己打的 / 应用里的来电窗 / 点通知打开后在来电窗里接 / 点通知上的“接听” / 客厅 */
export type CallEntry = 'caller' | 'dialog' | 'notification' | 'notification-answer' | 'room'

export interface CallEnvironment { browser: string; platform: string; build: string; standalone: boolean }

/** 第一次进入这通通话的分段耗时（毫秒）。micMs / joinMs / publishMs 是那一步本身的耗时，其余从进入（点下去）算起 */
export interface CallStartupTelemetry {
  entry: CallEntry | null
  micMs: number | null
  joinMs: number | null
  publishMs: number | null
  pubConnectedMs: number | null
  subConnectedMs: number | null
  firstRemoteTrackMs: number | null
  firstAudioPacketMs: number | null
  firstVideoFrameMs: number | null
  firstAudioPlayingMs: number | null
  ringMs: number | null
}
export type StartupStage = 'micMs' | 'joinMs' | 'publishMs'
export type StartupMark = 'pubConnectedMs' | 'subConnectedMs' | 'firstRemoteTrackMs' | 'firstAudioPacketMs' | 'firstVideoFrameMs' | 'firstAudioPlayingMs' | 'ringMs'

export interface CallCaptureTelemetry {
  micEverHadEnergy: boolean | null
  micSilentLongestMs: number | null
  micEnded: number
  micRecovered: number
  micRecoverFailed: number
  camEnded: number
  camFailed: number
}
export interface CallPlaybackTelemetry { blocked: number }
export interface CallPageTelemetry {
  hiddenSeconds: number
  hiddenCount: number
  frozenCount: number
  mutedWhileHiddenCount: number
  heartbeatFailed: number
  maxHeartbeatGapMs: number
}
export type CallCounter = 'micEnded' | 'micRecovered' | 'micRecoverFailed' | 'camEnded' | 'camFailed' | 'blocked'
  | 'frozenCount' | 'mutedWhileHiddenCount' | 'heartbeatFailed'

type PacketSnapshot = { sent: boolean | null; received: boolean | null; ageMs: number }
export interface RebuildEvent {
  repair?: 'pending' | 'ok' | 'fallback' | 'cancelled'
  pubState?: RTCPeerConnectionState
  subState?: RTCPeerConnectionState
  before?: PacketSnapshot
  after?: PacketSnapshot
  reason: RebuildReason
  /** 哪条连接先出的问题；从服务器、后台恢复等来源触发的不知道，为 null */
  connection: RebuildConnection | null
  /** 加入通话后第几秒开始的 */
  atSec: number
  outcome: RebuildOutcome
  /** 这一轮里调了几次 join（第一次就成功是 1） */
  attempts: number
  /** 成功的那次 join 请求本身的耗时 */
  joinMs: number | null
  /** 成功的那次发布（新连接上把本地轨道发出去）耗时 */
  publishMs: number | null
  /** 从开始重建到重新发布成功（含各次等待） */
  readyMs: number | null
  /** 从开始重建到收到对方的第一条媒体轨道；对方没在发布时一直为 null */
  firstRemoteMs: number | null
  /** 从本轮开始到新连接首次连通、收到话音包、解码视频帧。大报告省略没有观测值的媒体字段。 */
  pubConnectedMs: number | null
  subConnectedMs: number | null
  firstAudioPacketMs?: number | null
  firstVideoFrameMs?: number | null
  /** 这一轮到拿到对方媒体之前，订阅拉不到、重试了几次 */
  pullRetries: number
}

export interface CallTelemetryReport {
  /** 第一次加入到现在的秒数 */
  seconds: number
  /** 重建总次数（events 只留最近的 MAX_REBUILD_EVENTS 条） */
  rebuilds: number
  /** 各原因的总次数 */
  reasons: Partial<Record<RebuildReason, number>>
  events: RebuildEvent[]
  /** 整通通话里订阅拉不到、重试的总次数 */
  pullRetries: number
  leave: LeaveMode | null
  env?: CallEnvironment | null
  startup?: CallStartupTelemetry | null
  path?: CallPathTelemetry | null
  audio?: CallAudioQuality | null
  video?: CallVideoQuality | null
  screen?: CallVideoQuality | null
  capture?: CallCaptureTelemetry | null
  playback?: CallPlaybackTelemetry | null
  page?: CallPageTelemetry | null
}

export const MAX_REBUILD_EVENTS = 32
/** 单份报告的上限：超了从最早的重建事件开始扔（服务器收 64 KiB，关页面时 keepalive 请求共用 64 KB 的配额） */
export const MAX_REPORT_BYTES = 8 * 1024

const SESSION_REASONS: Record<string, RebuildReason> = {
  'ice-failed': 'ice-failed',
  'ice-disconnected': 'ice-disconnected',
  'transport-closed': 'transport-closed',
  publish: 'publish-error',
  subscribe: 'subscribe-error',
}

/** RealtimeSession.onConnectionLost 的原因 → 原因代码 */
export function sessionLossReason(reason: string): RebuildReason {
  return SESSION_REASONS[reason] ?? 'session-other'
}

/** 服务器广播的自己离开的原因（replaced / ended 由调用方收场，不会走到这里） */
export function serverLeftReason(reason: string): RebuildReason {
  return reason === 'timeout' ? 'server-timeout' : 'server-left'
}

/** 收场的提示 → 离开方式；没有提示的（自己点挂断）由调用方给出 */
export function leaveModeFor(noticeKey: string | undefined): LeaveMode {
  if (noticeKey === 'calls.replaced') return 'replaced'
  if (noticeKey === 'calls.lost') return 'lost'
  if (noticeKey) return 'ended'
  return 'hangup'
}

export function createCallTelemetry(now: () => number = () => Date.now()) {
  let joinedAt = 0
  let rebuilds = 0
  let pullRetries = 0
  let leave: LeaveMode | null = null
  const reasons: Partial<Record<RebuildReason, number>> = {}
  const events: RebuildEvent[] = []
  /** 正在进行的那次重建 */
  let current: { event: RebuildEvent; startedAt: number } | null = null
  /**
   * 还没等到对方媒体的那次重建。订阅和发布同时进行，对方的轨道可能在重新发布完成之前就到了，
   * 所以从重建一开始就等，不等 end('ok')
   */
  let recovery: { event: RebuildEvent; startedAt: number } | null = null

  /** 第一次进入：从点下去开始计时；第一次重建一开始就封住，之后的事记在重建事件上，不往这里写 */
  let enteredAt = 0
  let startup: CallStartupTelemetry | null = null
  let startupOpen = false
  let env: CallEnvironment | null = null
  let stats = createCallStats()
  const counters: Record<CallCounter, number> = emptyCounters()
  let maxHeartbeatGapMs = 0
  let hiddenMs = 0
  let hiddenCount = 0
  let hiddenSince: number | null = null

  function begin(reason: RebuildReason, connection: RebuildConnection | null = null, expectingVoice = false): void {
    const t = now()
    stats.beginRebuild(t, expectingVoice)
    const event: RebuildEvent = {
      reason, connection, atSec: joinedAt ? Math.max(0, Math.round((t - joinedAt) / 1000)) : 0, outcome: 'pending',
      attempts: 0, joinMs: null, publishMs: null, readyMs: null, firstRemoteMs: null, pullRetries: 0,
      pubConnectedMs: null, subConnectedMs: null, firstAudioPacketMs: null, firstVideoFrameMs: null,
    }
    const packets = stats.packetSnapshot(t)
    if (packets) event.before = packets
    rebuilds++
    startupOpen = false
    reasons[reason] = (reasons[reason] ?? 0) + 1
    events.push(event)
    if (events.length > MAX_REBUILD_EVENTS) events.splice(0, events.length - MAX_REBUILD_EVENTS)
    current = { event, startedAt: t }
    // 上一轮还没等到对方的媒体就又断了：那一条的 firstRemoteMs 就留空
    recovery = current
  }

  function end(outcome: Exclude<RebuildOutcome, 'pending'>): void {
    if (!current) return
    if (current.event.repair === 'pending') current.event.repair = 'cancelled'
    current.event.outcome = outcome
    if (outcome === 'ok') current.event.readyMs = Math.max(0, Math.round(now() - current.startedAt))
    else recovery = null
    current = null
  }

  return {
    /** 每进一通通话从头记 */
    reset(): void {
      joinedAt = now()
      rebuilds = pullRetries = 0
      leave = null
      for (const k of Object.keys(reasons)) delete reasons[k as RebuildReason]
      events.length = 0
      current = recovery = null
      // startup 不清：它从 entering() 起算，比加入早
      env = null
      stats = createCallStats()
      Object.assign(counters, emptyCounters())
      maxHeartbeatGapMs = hiddenMs = hiddenCount = 0
      hiddenSince = null
    },

    /** 开始进入一通通话（拿麦克风之前）：startup 从这里起算 */
    entering(entry: CallEntry | null): void {
      enteredAt = now()
      startupOpen = true
      startup = {
        entry, micMs: null, joinMs: null, publishMs: null, pubConnectedMs: null, subConnectedMs: null,
        firstRemoteTrackMs: null, firstAudioPacketMs: null, firstVideoFrameMs: null, firstAudioPlayingMs: null, ringMs: null,
      }
    },

    /** 第一次进入时某一步本身的耗时 */
    stage(name: StartupStage, ms: number): void {
      if (startupOpen && startup && startup[name] === null) startup[name] = Math.max(0, Math.round(ms))
    },

    /** 第一次进入后某件事第一次发生：记从进入到现在 */
    mark(name: StartupMark): boolean {
      if (startupOpen && startup && startup[name] === null) startup[name] = Math.max(0, Math.round(now() - enteredAt))
      if (!recovery || name === 'firstRemoteTrackMs' || name === 'firstAudioPlayingMs' || name === 'ringMs') return false
      if (recovery.event[name] !== null) return false
      recovery.event[name] = Math.max(0, Math.round(now() - recovery.startedAt))
      return current === null
    },

    /** 第一次进入已经收到对方声音的包 */
    hasFirstAudioPacket(): boolean {
      return startup?.firstAudioPacketMs != null
    },

    /** 从进入到现在（没进入过是 0） */
    sinceEntered(): number {
      return enteredAt ? Math.max(0, now() - enteredAt) : 0
    },

    setEnv(value: CallEnvironment | null): void {
      env = value
    },

    get stats() {
      return stats
    },

    count(name: CallCounter): void {
      counters[name]++
    },

    heartbeatGap(ms: number): void {
      if (Number.isFinite(ms)) maxHeartbeatGapMs = Math.max(maxHeartbeatGapMs, Math.round(ms))
    },

    hidden(isHidden: boolean): void {
      const t = now()
      if (isHidden) {
        if (hiddenSince !== null) return
        hiddenSince = t
        hiddenCount++
      } else if (hiddenSince !== null) {
        hiddenMs += Math.max(0, t - hiddenSince)
        hiddenSince = null
      }
    },

    begin,

    beginSubscriptionRepair(reason: RebuildReason, expectingVoice: boolean): void {
      begin(reason, 'subscribe', expectingVoice)
      if (current) {
        current.event.repair = 'pending'
        current.event.attempts = 1
      }
    },

    endSubscriptionRepair(outcome: 'ok' | 'fallback' | 'cancelled'): void {
      if (current?.event.repair !== 'pending') return
      current.event.repair = outcome
      end(outcome === 'ok' ? 'ok' : outcome === 'fallback' ? 'failed' : 'aborted')
    },

    /** 故障瞬间的浏览器状态，与前一拍收发包增量区分。 */
    failureState(pub: RTCPeerConnectionState, sub: RTCPeerConnectionState): void {
      if (!current) return
      current.event.pubState = pub
      current.event.subState = sub
    },

    sampled(): void {
      if (!recovery || recovery.event.after) return
      const snapshot = stats.packetSnapshot(now())
      if (snapshot && snapshot.received !== null) recovery.event.after = snapshot
    },

    attempt(): void {
      if (current) current.event.attempts++
    },

    joined(ms: number): void {
      if (!current) return
      // 一轮里若换过多对连接，不能把一次失败的连接时间算到最终的那对上。
      current.event.joinMs = Math.max(0, Math.round(ms))
      current.event.pubConnectedMs = current.event.subConnectedMs = null
      current.event.firstRemoteMs = current.event.firstAudioPacketMs = current.event.firstVideoFrameMs = null
    },

    published(ms: number): void {
      if (current) current.event.publishMs = Math.max(0, Math.round(ms))
    },

    end,

    /**
     * 收到对方的一条媒体轨道。返回 true 表示重建已经完成、刚补上它的 firstRemoteMs（完成时已经报过一次，值得再报）；
     * 重建还没完成时补上的，随完成时那次一起报
     */
    remoteTrack(): boolean {
      if (!recovery || recovery.event.firstRemoteMs !== null) return false
      recovery.event.firstRemoteMs = Math.max(0, Math.round(now() - recovery.startedAt))
      return recovery !== current
    },

    pullRetry(): void {
      pullRetries++
      if (recovery && recovery.event.firstRemoteMs === null) recovery.event.pullRetries++
    },

    left(mode: LeaveMode | null): void {
      leave = mode
    },

    /** 还在进行中的重建：收场时把它标成 aborted，免得上报里一直挂着 pending */
    abortPending(): void {
      end('aborted')
    },

    report(): CallTelemetryReport {
      const t = now()
      let quality: ReturnType<typeof stats.report> | null = null
      try {
        quality = stats.report(t)
      } catch {
        // 汇总出错也不能让上报失败：质量那几块就空着
      }
      const report: CallTelemetryReport = {
        seconds: joinedAt ? Math.max(0, Math.round((t - joinedAt) / 1000)) : 0,
        rebuilds,
        reasons: { ...reasons },
        events: events.map((e) => ({ ...e })),
        pullRetries,
        leave,
        env: env ? { ...env } : null,
        startup: startup ? { ...startup } : null,
        path: quality?.path ?? null,
        audio: quality?.audio ?? null,
        video: quality?.video ?? null,
        screen: quality?.screen ?? null,
        capture: joinedAt
          ? {
              micEverHadEnergy: quality?.micEverHadEnergy ?? null,
              micSilentLongestMs: quality?.micSilentLongestMs ?? null,
              micEnded: counters.micEnded, micRecovered: counters.micRecovered, micRecoverFailed: counters.micRecoverFailed,
              camEnded: counters.camEnded, camFailed: counters.camFailed,
            }
          : null,
        playback: joinedAt ? { blocked: counters.blocked } : null,
        page: joinedAt
          ? {
              hiddenSeconds: Math.round((hiddenMs + (hiddenSince !== null ? Math.max(0, t - hiddenSince) : 0)) / 1000),
              hiddenCount,
              frozenCount: counters.frozenCount,
              mutedWhileHiddenCount: counters.mutedWhileHiddenCount,
              heartbeatFailed: counters.heartbeatFailed,
              maxHeartbeatGapMs,
            }
          : null,
      }
      return fitReport(report)
    },
  }
}

export type CallTelemetry = ReturnType<typeof createCallTelemetry>

function emptyCounters(): Record<CallCounter, number> {
  return { micEnded: 0, micRecovered: 0, micRecoverFailed: 0, camEnded: 0, camFailed: 0, blocked: 0, frozenCount: 0, mutedWhileHiddenCount: 0, heartbeatFailed: 0 }
}

/** 报告控制在 MAX_REPORT_BYTES 以内：超了从最早的重建事件扔起（总数、各原因的次数照旧，只是少了明细） */
export function fitReport(report: CallTelemetryReport): CallTelemetryReport {
  // 按 UTF-8 字节算：系统名里可能有中文（“（手机）”）
  const bytes = (): number => new TextEncoder().encode(JSON.stringify(report)).length
  if (bytes() <= MAX_REPORT_BYTES) return report
  // 语音通话没有视频帧。先省去可选的空字段，服务端缺省仍为 null，再考虑裁剪整条记录。
  report.events = report.events.map(event => {
    const copy = { ...event }
    if (copy.firstVideoFrameMs == null) delete copy.firstVideoFrameMs
    if (copy.firstAudioPacketMs == null) delete copy.firstAudioPacketMs
    return copy
  })
  // 保留最新一条重建及首包数据。分段是补充信息，过大时先保留最后两段。
  if (report.path?.segments && report.path.segments.length > 2 && bytes() > MAX_REPORT_BYTES)
    report.path = { ...report.path, segments: report.path.segments.slice(-2) }
  while (report.events.length > 0 && bytes() > MAX_REPORT_BYTES) report.events.shift()
  return report
}
