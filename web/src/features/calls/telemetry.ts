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
 * lost：重连多次放弃；setup-failed：加入后本地建不起通话；dispose：页面上的通话模块被销毁 */
export type LeaveMode = 'hangup' | 'unload' | 'ended' | 'replaced' | 'lost' | 'setup-failed' | 'dispose'

export interface RebuildEvent {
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
}

export const MAX_REBUILD_EVENTS = 32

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
  let awaitingRemote: { event: RebuildEvent; startedAt: number } | null = null

  function end(outcome: Exclude<RebuildOutcome, 'pending'>): void {
    if (!current) return
    current.event.outcome = outcome
    if (outcome === 'ok') current.event.readyMs = Math.max(0, Math.round(now() - current.startedAt))
    else if (awaitingRemote === current) awaitingRemote = null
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
      current = awaitingRemote = null
    },

    begin(reason: RebuildReason, connection: RebuildConnection | null = null): void {
      const t = now()
      const event: RebuildEvent = {
        reason, connection, atSec: joinedAt ? Math.max(0, Math.round((t - joinedAt) / 1000)) : 0, outcome: 'pending',
        attempts: 0, joinMs: null, publishMs: null, readyMs: null, firstRemoteMs: null, pullRetries: 0,
      }
      rebuilds++
      reasons[reason] = (reasons[reason] ?? 0) + 1
      events.push(event)
      if (events.length > MAX_REBUILD_EVENTS) events.splice(0, events.length - MAX_REBUILD_EVENTS)
      current = { event, startedAt: t }
      // 上一轮还没等到对方的媒体就又断了：那一条的 firstRemoteMs 就留空
      awaitingRemote = current
    },

    attempt(): void {
      if (current) current.event.attempts++
    },

    joined(ms: number): void {
      if (current) current.event.joinMs = Math.max(0, Math.round(ms))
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
      if (!awaitingRemote) return false
      awaitingRemote.event.firstRemoteMs = Math.max(0, Math.round(now() - awaitingRemote.startedAt))
      const done = awaitingRemote !== current
      awaitingRemote = null
      return done
    },

    pullRetry(): void {
      pullRetries++
      if (awaitingRemote) awaitingRemote.event.pullRetries++
    },

    left(mode: LeaveMode | null): void {
      leave = mode
    },

    /** 还在进行中的重建：收场时把它标成 aborted，免得上报里一直挂着 pending */
    abortPending(): void {
      end('aborted')
    },

    report(): CallTelemetryReport {
      return {
        seconds: joinedAt ? Math.max(0, Math.round((now() - joinedAt) / 1000)) : 0,
        rebuilds,
        reasons: { ...reasons },
        events: events.map((e) => ({ ...e })),
        pullRetries,
        leave,
      }
    },
  }
}

export type CallTelemetry = ReturnType<typeof createCallTelemetry>
