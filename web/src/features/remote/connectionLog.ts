// 管理员"诊断"里的连接记录：拉数据、算最近 24 小时的汇总、把每条事件写成一句话。看的是这台电脑网络好不好
// （老掉线、连不上、更新下到一半断了）。

import { RemoteApiError } from './api'
import { formatBytes } from './format'
import type { ConnectionEventDto, DeviceConnectionLogDto } from './telemetry'
import { telemetryApi } from './telemetryApi'

/** 一次最多拉几条、列表里最多显示几条 */
export const CONNECTION_LIMIT = 200
export const CONNECTION_SHOWN = 50

const DAY_MS = 24 * 3600_000
const STAGES = ['dns', 'tcp', 'tls', 'proxy', 'negotiate', 'websocket', 'handshake']
const ERRORS = ['timeout', 'refused', 'reset', 'unreachable', 'dns', 'tls', 'proxy', 'http401', 'http403', 'http404', 'http5xx', 'httpOther', 'cancelled', 'other']
const TRANSPORTS = ['bundled', 'system']

export type ConnectionLogState =
  | { status: 'loading' }
  | { status: 'unsupported' }
  | { status: 'failed'; message: string }
  | { status: 'ready'; log: DeviceConnectionLogDto }

/** 不抛出：老版本服务器没有这个接口（404）和别的失败都变成状态 */
export async function fetchConnectionLog(deviceId: string): Promise<ConnectionLogState> {
  try {
    const log = await telemetryApi.connections(deviceId, CONNECTION_LIMIT)
    return { status: 'ready', log }
  } catch (e) {
    if (e instanceof RemoteApiError && e.status === 404) return { status: 'unsupported' }
    return { status: 'failed', message: (e as Error).message }
  }
}

/** 按事发时间排，新的在前（补传的事件在服务器那边的先后不一定是事发的先后） */
export function newestFirst(events: ConnectionEventDto[]): ConnectionEventDto[] {
  return [...events].sort((a, b) => Date.parse(b.lastAt ?? b.at) - Date.parse(a.lastAt ?? a.at))
}

/** 这一条代表几次（连续一样的失败会合成一条） */
const times = (e: ConnectionEventDto): number => (e.count != null && e.count > 1 ? e.count : 1)

export interface ConnectionSummary {
  /** 最近 24 小时里的事件条数 */
  count: number
  online: number
  drops: number
  timeouts: number
  medianOnlineMs: number | null
  longestOnlineMs: number | null
  /** 次数，不是条数：合并的条目按它代表的次数算 */
  connectFailed: number
  /** 按原因分，多的在前 */
  failures: { error: string; count: number }[]
  updateOk: number
  updateFailed: number
  updateCancelled: number
  /** 没下完的（失败、取消）里最远下到百分之几；不知道是 null */
  furthestPercent: number | null
  /** 拉到的条数到了上限、最早那条还在 24 小时以内：次数比实际少 */
  truncated: boolean
}

function median(sorted: number[]): number | null {
  if (!sorted.length) return null
  const mid = Math.floor(sorted.length / 2)
  return sorted.length % 2 ? sorted[mid]! : (sorted[mid - 1]! + sorted[mid]!) / 2
}

export function summarizeConnections(events: ConnectionEventDto[], now = Date.now(), limit = CONNECTION_LIMIT): ConnectionSummary {
  const since = now - DAY_MS
  // 合并的条目看最后一次：第一次早于 24 小时、最后一次还在里面的，整条的次数都算上（不拆，简单够用）
  const recent = events.filter((e) => Date.parse(e.lastAt ?? e.at) >= since)
  const offline = recent.filter((e) => e.source === 'server' && e.kind === 'offline')
  const durations = offline.map((e) => e.durationMs).filter((n): n is number => typeof n === 'number').sort((a, b) => a - b)
  const failed = recent.filter((e) => e.source === 'agent' && e.kind === 'connect' && e.outcome === 'failed')
  const byError = new Map<string, number>()
  for (const e of failed) byError.set(e.error || 'other', (byError.get(e.error || 'other') ?? 0) + times(e))
  const updates = recent.filter((e) => e.source === 'agent' && e.kind === 'update')
  const percents = updates
    .filter((e) => e.outcome !== 'ok' && e.bytes != null && !!e.totalBytes)
    .map((e) => Math.min(100, Math.floor((e.bytes! / e.totalBytes!) * 100)))
  return {
    count: recent.length,
    online: recent.filter((e) => e.source === 'server' && e.kind === 'online').length,
    drops: offline.length,
    timeouts: offline.filter((e) => e.outcome === 'timeout').length,
    medianOnlineMs: median(durations),
    longestOnlineMs: durations.length ? durations[durations.length - 1]! : null,
    connectFailed: failed.reduce((sum, e) => sum + times(e), 0),
    failures: [...byError].map(([error, count]) => ({ error, count })).sort((a, b) => b.count - a.count),
    updateOk: updates.filter((e) => e.outcome === 'ok').length,
    updateFailed: updates.filter((e) => e.outcome === 'failed').length,
    updateCancelled: updates.filter((e) => e.outcome === 'cancelled').length,
    furthestPercent: percents.length ? Math.max(...percents) : null,
    truncated: events.length >= limit && recent.length === events.length,
  }
}

type Translate = (key: string, named?: Record<string, unknown>) => string

const K = 'remote.diagnostics.connections.'

/** 用诊断里已有的"几秒 / 几分几秒 / 几小时几分" */
export function durationMsText(ms: number, t: Translate): string {
  const s = Math.max(0, Math.round(ms / 1000))
  if (s < 60) return t('remote.diagnostics.seconds', { n: s })
  if (s < 3600) return t('remote.diagnostics.minutes', { m: Math.floor(s / 60), s: s % 60 })
  return t('remote.diagnostics.hours', { h: Math.floor(s / 3600), m: Math.floor((s % 3600) / 60) })
}

/** 认得的取值翻成话，认不得的（新版本多出来的）原样显示 */
const named = (group: string, known: string[], value: string, t: Translate): string => (known.includes(value) ? t(`${K}${group}.${value}`) : value)

export const errorName = (error: string, t: Translate): string => named('errors', ERRORS, error, t)
export const transportName = (transport: string, t: Translate): string => named('transports', TRANSPORTS, transport, t)

/** "24.4 / 62.4 MB"；两边单位不一样就各带各的 */
function progressText(bytes: number | null, total: number | null): string {
  if (bytes == null) return ''
  if (!total) return formatBytes(bytes)
  const a = formatBytes(bytes)
  const b = formatBytes(total)
  const unit = b.slice(b.indexOf(' '))
  return `${a.endsWith(unit) ? a.slice(0, -unit.length) : a} / ${b}`
}

/** 一条事件写成一句话；合并的条目在后面接上次数和起止时间 */
export function eventSentence(e: ConnectionEventDto, t: Translate, now = new Date()): string {
  const text = singleSentence(e, t)
  const n = times(e)
  if (n === 1) return text
  if (!e.lastAt) return t(`${K}event.times`, { text, n })
  const first = new Date(e.at)
  const last = new Date(e.lastAt)
  // 结束时间和开始不是同一天就带上日期（哪怕它是今天）
  const to = last.toDateString() === first.toDateString() ? clockText(last) : datedText(last, now)
  return t(`${K}event.repeated`, { text, n, from: eventTime(e.at, now), to })
}

function singleSentence(e: ConnectionEventDto, t: Translate): string {
  const ev = (key: string, args?: Record<string, unknown>) => t(`${K}event.${key}`, args)
  const withNotes = (text: string, notes: string[]) => (notes.length ? ev('paren', { text, notes: notes.join(ev('separator')) }) : text)
  const duration = e.durationMs != null ? durationMsText(e.durationMs, t) : ''
  const lasted = duration ? [ev('lasted', { t: duration })] : []
  const reconnect = e.attempt ? [ev('reconnect', { n: e.attempt })] : []
  const error = e.error ? errorName(e.error, t) : ''

  switch (e.kind) {
    case 'online':
      return ev('online')
    case 'offline': {
      const why = ['closed', 'timeout', 'error', 'replaced'].includes(e.outcome) ? ev(e.outcome) : e.outcome
      return withNotes(why ? ev('offlineBecause', { why }) : ev('offline'), lasted)
    }
    case 'connect': {
      const notes = duration ? [...reconnect, duration] : reconnect
      if (e.outcome === 'ok') return withNotes(ev('connected'), notes)
      if (e.outcome === 'cancelled') return withNotes(ev('connectCancelled'), notes)
      const what = [e.stage ? named('stages', STAGES, e.stage, t) : '', error].filter(Boolean).join(' ')
      return withNotes(ev('connectFailed', { what: what || errorName('other', t) }), notes)
    }
    case 'disconnect': {
      let why = ['serverClosed', 'local', 'error'].includes(e.outcome) ? ev(e.outcome) : e.outcome
      // 带上具体原因（有的话）
      if (error) why = [why, error].filter(Boolean).join(ev('separator'))
      return withNotes(why ? ev('disconnectedBecause', { why }) : ev('disconnected'), lasted)
    }
    case 'update': {
      const detail = (text: string, value: string) => (value ? ev('withDetail', { text, detail: value }) : text)
      if (e.outcome === 'ok') {
        const size = e.totalBytes ?? e.bytes
        return withNotes(detail(ev('downloadOk'), size != null ? formatBytes(size) : ''), duration ? [ev('took', { t: duration })] : [])
      }
      const notes = error ? [error] : []
      // 清单、校验阶段出的错和下载进度无关
      if (e.outcome === 'failed' && e.stage === 'manifest') return withNotes(ev('manifestFailed'), notes)
      if (e.outcome === 'failed' && e.stage === 'verify') return withNotes(ev('verifyFailed'), notes)
      const progress = progressText(e.bytes, e.totalBytes)
      if (e.outcome === 'cancelled') return detail(ev('downloadCancelled'), progress)
      return withNotes(detail(ev('downloadFailed'), progress), notes)
    }
    default:
      return `${e.kind} ${e.outcome}`.trim()
  }
}

const pad = (n: number) => String(n).padStart(2, '0')

const clockText = (d: Date) => `${pad(d.getHours())}:${pad(d.getMinutes())}:${pad(d.getSeconds())}`

/** 带日期的时间；不是今年的带上年份 */
function datedText(d: Date, now: Date): string {
  const date = `${pad(d.getMonth() + 1)}-${pad(d.getDate())}`
  return `${d.getFullYear() === now.getFullYear() ? date : `${d.getFullYear()}-${date}`} ${clockText(d)}`
}

/** 本地时间，带秒（掉线常常隔几十秒一次）；不是今天的带上日期，不是今年的带上年份 */
export function eventTime(iso: string, now = new Date()): string {
  const d = new Date(iso)
  return d.toDateString() === now.toDateString() ? clockText(d) : datedText(d, now)
}
