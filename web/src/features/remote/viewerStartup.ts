import type { IceCandidateType, ViewerFastAttemptTelemetry, ViewerStartupTelemetry } from './telemetry'

export function candidateType(value: unknown): IceCandidateType | null {
  return value === 'host' || value === 'srflx' || value === 'prflx' || value === 'relay' ? value : null
}

// 与 TelemetryPrivacy.ScrubDiagnostic 一致。带 IPv4 后缀的 IPv6 由点分地址规则识别。
const privateDetail = /[\\/]|(?:^|\s)[a-z]=|candidate:|\.\p{L}|\b[a-z]:[^\s\\/:]|\b(?:\d{1,3}\.){3}\d{1,3}\b/iu
const ipv6Candidate = /(?:^|\W)((?:[\da-f]{0,4}:){2,8}[\da-f]{0,4})(?![\w:])/giu

export function diagnosticNote(value: unknown): string | undefined {
  if (typeof value !== 'string') return undefined
  const text = value.replace(/[\p{Cc}\p{Cf}\s]+/gu, ' ').trim()
  if (!text) return undefined
  if (privateDetail.test(text.replaceAll('ICE/DTLS', 'ICE DTLS'))) return '<已脱敏>'
  for (const [, address] of text.matchAll(ipv6Candidate)) {
    try {
      new URL('http://[' + address + ']')
      return '<已脱敏>'
    } catch {
      // URL 的 IPv6 解析器会拒绝时间戳、组数错误等合法诊断文本中的片段。
    }
  }
  return Array.from(text).slice(0, 160).join('')
}

/** 出第一帧之前的经过（时长、计数），见 FastAttemptProgress */
const PROGRESS_FIELDS = ['answerMs', 'iceMs', 'connectedMs', 'firstPacketMs', 'packets', 'packetsLost', 'bytes', 'nacks', 'plis', 'framesDecoded', 'rttMs'] as const
type ProgressField = typeof PROGRESS_FIELDS[number]

type AttemptDetails = Pick<ViewerFastAttemptTelemetry, 'gatherMs' | 'localCandidateType' | 'remoteCandidateType' | 'failureReason' | ProgressField>

type Line = NonNullable<ViewerStartupTelemetry['firstFrameLine']>
type Outcome = ViewerFastAttemptTelemetry['outcome']
const MAX_ATTEMPTS = 8
const elapsed = (start: number | null, end: number): number | null =>
  start !== null && end >= start ? Math.round(end - start) : null
const duration = (v: unknown): number | null => typeof v === 'number' && Number.isSafeInteger(v) && v >= 0 ? v : null

// history.state 在返回、组件重建后仍然存在。只有刚发起的那次导航能领取一次点击时刻。
let pendingRequest: { id: string; at: number } | null = null
// 留出输 PIN、等待同意（30 秒）和导航的时间，过久就不再归因给这次点击。
const REQUEST_WINDOW_MS = 120_000

export function requestedSessionRoute(id: string, requestedAt: number) {
  pendingRequest = { id, at: requestedAt }
  return { path: `/remote/${id}`, state: { remoteRequestSession: id, remoteRequestAt: requestedAt, remoteRequestOrigin: performance.timeOrigin } }
}

export function requestTimeInDocument(state: { remoteRequestSession?: unknown; remoteRequestAt?: unknown; remoteRequestOrigin?: unknown } | null, id: string, origin: number, now = performance.now()): number | null {
  const at = state?.remoteRequestAt
  if (state?.remoteRequestSession !== id || state.remoteRequestOrigin !== origin || pendingRequest?.id !== id || pendingRequest.at !== at) return null
  pendingRequest = null
  return typeof at === 'number' && at >= 0 && at <= now && now - at <= REQUEST_WINDOW_MS ? at : null
}

/** 页面内用同一个单调时钟，向服务器和刷新前的快照只交付时长。 */
export class ViewerStartup {
  private requestedAt: number | null = null
  // undefined 表示还没连接，null 表示首次连接所属的客户端已经关闭或页面已刷新。
  private connectedAt: number | null | undefined
  private firstLine: Line | null = null
  private requestMs: number | null = null
  private connectMs: number | null = null
  private attempts: ViewerFastAttemptTelemetry[] = []
  private pending: { attempt: number; start: number; requested: boolean; pull: number | null; details: AttemptDetails } | null = null
  private readonly changed: () => void

  constructor(changed: () => void) { this.changed = changed }

  get started(): boolean { return this.connectedAt !== undefined || this.firstLine !== null || this.attempts.length > 0 }

  requested(at: number | null): void { this.requestedAt ??= at }

  connecting(now: number): void {
    if (this.connectedAt !== undefined || this.firstLine !== null) return
    this.connectedAt = now
    this.changed()
  }

  /** 客户端被接手或销毁。保留已测得的首帧；没出图时，空档不能算进原来的等待。 */
  stopped(now: number): void {
    this.finish(now, 'cancelled')
    this.requestedAt = null
    if (this.connectedAt !== undefined) this.connectedAt = null
  }

  fastRequested(now: number): void { this.begin(now, true) }

  private begin(now: number, requested: boolean): void {
    this.finish(now, 'cancelled')
    const attempt = (this.attempts.at(-1)?.attempt ?? 0) + 1
    if (this.attempts.length === MAX_ATTEMPTS) this.attempts.shift()
    this.pending = { attempt, start: now, requested, pull: null, details: {} }
    this.changed()
  }

  pulling(now: number): number {
    // 对端可能重新发布了一代新轨道，这次拉流没有对应的请求时刻。
    if (!this.pending || this.pending.pull !== null) this.begin(now, false)
    this.pending!.pull = now
    this.changed()
    return this.pending!.attempt
  }

  // getStats 可能在首帧之后才返回。按尝试序号填回原记录。
  details(attempt: number, update: AttemptDetails): void {
    const row = this.pending?.attempt === attempt ? this.pending.details : this.attempts.find(a => a.attempt === attempt)
    if (!row) return
    if (update.gatherMs != null) row.gatherMs = duration(update.gatherMs)
    if (update.localCandidateType !== undefined) row.localCandidateType = candidateType(update.localCandidateType)
    if (update.remoteCandidateType !== undefined) row.remoteCandidateType = candidateType(update.remoteCandidateType)
    if (update.failureReason) row.failureReason = diagnosticNote(update.failureReason)
    for (const field of PROGRESS_FIELDS) {
      const v = duration(update[field])
      if (v !== null) row[field] = v
    }
    this.changed()
  }

  painted(now: number, line: Line): void {
    if (line === 'realtime') this.finish(now, 'firstFrame')
    if (this.firstLine !== null) return
    this.firstLine = line
    this.requestMs = elapsed(this.requestedAt, now)
    this.connectMs = elapsed(this.connectedAt ?? null, now)
    this.changed()
  }

  finish(now: number, outcome: 'failed' | 'cancelled' | 'firstFrame', reason?: string): void {
    if (!this.pending) return
    if (outcome === 'failed' && reason) this.pending.details.failureReason = diagnosticNote(reason)
    this.attempts.push(this.measure(now, outcome))
    this.pending = null
    this.changed()
  }

  private measure(now: number, outcome: Outcome): ViewerFastAttemptTelemetry {
    const { attempt, start, requested, pull } = this.pending!
    return { attempt, outcome, totalMs: elapsed(start, now) ?? 0,
      publisherWaitMs: requested ? elapsed(start, pull ?? now) : null,
      pullToFirstFrameMs: elapsed(pull, now), ...this.pending!.details }
  }

  snapshot(now: number): ViewerStartupTelemetry | null {
    if (!this.started && !this.pending) return null
    const attempts = this.attempts.map(a => ({ ...a }))
    if (this.pending) attempts.push(this.measure(now, 'pending'))
    return { firstFrameLine: this.firstLine, requestToFirstFrameMs: this.requestMs, connectToFirstFrameMs: this.connectMs, attempts }
  }

  restore(saved?: ViewerStartupTelemetry | null): void {
    if (!saved) return
    this.connectedAt = null
    if (saved.firstFrameLine === 'relay' || saved.firstFrameLine === 'realtime') {
      this.firstLine = saved.firstFrameLine
      this.requestMs = duration(saved.requestToFirstFrameMs)
      this.connectMs = duration(saved.connectToFirstFrameMs)
    }
    if (!Array.isArray(saved.attempts)) return
    for (const a of saved.attempts.slice(-MAX_ATTEMPTS)) {
      if (!a || !Number.isSafeInteger(a.attempt) || a.attempt <= (this.attempts.at(-1)?.attempt ?? 0)
        || !['firstFrame', 'failed', 'cancelled', 'pending'].includes(a.outcome)) continue
      this.attempts.push({ attempt: a.attempt, outcome: a.outcome === 'pending' ? 'cancelled' : a.outcome,
        totalMs: duration(a.totalMs) ?? 0, publisherWaitMs: duration(a.publisherWaitMs),
        pullToFirstFrameMs: duration(a.pullToFirstFrameMs) })
      this.details(a.attempt, a)
    }
  }
}
