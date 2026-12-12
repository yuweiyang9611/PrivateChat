import { describeBrowser } from '@/features/remote/viewerTelemetry'
import { APP_BUILD } from './build'

/**
 * 页面事件：网页上出了事（报错、进不了通话、更新 / 旧分片刷新）记一个固定代码，攒起来报给服务器按天计数。
 * 只有代码，没有报错正文、页面地址、文件名。
 *
 * 这个文件的两个导出是别的模块调用的入口，签名不要改：
 * - reportClientEvent(kind, detail?)：随处可调，只入队，绝不抛错、绝不发请求；
 * - startClientEvents()：main.ts 启动时调一次，之后才会真的往服务器发。
 *
 * 队列同时放在内存和 localStorage：页面刷新、关掉、没登录时攒着的不丢，下次发成功才清。
 * 遥测出任何错都吞掉，不能影响页面本身。
 */
export type ClientEventKind = 'js-error' | 'unhandled-rejection' | 'call-prejoin' | 'pwa'

export const QUEUE_KEY = 'pc.clientEvents'
/** 队列里最多这么多个不同的代码（服务器一次也只收 50 条） */
export const MAX_CODES = 50
/** 同一个代码每个页面会话最多计这么多次：死循环里反复报错不会刷爆 */
export const MAX_PER_SESSION = 20
/** 单个代码攒着的次数上限（和服务器的夹取一致） */
const MAX_COUNT = 10_000
const FIRST_SEND_DELAY_MS = 5_000
export const SEND_INTERVAL_MS = 10 * 60 * 1000
const ENDPOINT = '/api/telemetry/client-events'

type Queue = Record<string, number>

/** localStorage 不可用（隐私模式）时的退路 */
let memory: Queue = {}
/** 这个页面会话里每个代码已经计了几次 */
const sessionCounts = new Map<string, number>()
let started = false
let sending = false

function load(): Queue {
  try {
    const raw = localStorage.getItem(QUEUE_KEY)
    if (raw === null) return memory
    const parsed: unknown = JSON.parse(raw)
    if (typeof parsed !== 'object' || parsed === null || Array.isArray(parsed)) return {}
    const queue: Queue = {}
    for (const [code, count] of Object.entries(parsed)) {
      if (typeof count === 'number' && Number.isFinite(count) && count > 0) queue[code] = Math.min(Math.floor(count), MAX_COUNT)
    }
    return queue
  } catch {
    return memory
  }
}

function save(queue: Queue): void {
  memory = queue
  try {
    if (Object.keys(queue).length === 0) localStorage.removeItem(QUEUE_KEY)
    else localStorage.setItem(QUEUE_KEY, JSON.stringify(queue))
  } catch {
    // 存不了就只留内存
  }
}

export function reportClientEvent(kind: ClientEventKind, detail?: string): void {
  try {
    const code = detail ? `${kind}:${detail}` : kind
    const seen = sessionCounts.get(code) ?? 0
    if (seen >= MAX_PER_SESSION) return
    const queue = load()
    if (!(code in queue) && Object.keys(queue).length >= MAX_CODES) return
    sessionCounts.set(code, seen + 1)
    queue[code] = Math.min((queue[code] ?? 0) + 1, MAX_COUNT)
    save(queue)
  } catch {
    // 遥测不能影响页面
  }
}

function payload(queue: Queue): string {
  const { browser, platform } = describeBrowser(navigator)
  return JSON.stringify({
    build: APP_BUILD,
    browser,
    platform,
    events: Object.entries(queue).map(([code, count]) => ({ code, count })),
  })
}

/** 发出去的那几个数从队列里减掉；发的过程中新攒的保留 */
function clearSent(sent: Queue): void {
  const queue = load()
  for (const [code, count] of Object.entries(sent)) {
    const left = (queue[code] ?? 0) - count
    if (left > 0) queue[code] = left
    else delete queue[code]
  }
  save(queue)
}

/** 服务器明确说"这份格式不对 / 太大 / 不是 JSON"：再发也一样，丢掉；没登录、服务器出错、网络不通都留着下次发 */
const DROP_STATUS = new Set([400, 413, 415])

async function flush(): Promise<void> {
  if (sending) return
  const sent = load()
  if (Object.keys(sent).length === 0) return
  sending = true
  try {
    const res = await fetch(ENDPOINT, {
      method: 'POST',
      credentials: 'include',
      redirect: 'manual',
      keepalive: true,
      headers: { 'Content-Type': 'application/json' },
      body: payload(sent),
    })
    if (res.ok || DROP_STATUS.has(res.status)) clearSent(sent)
  } catch {
    // 网络不通：留着
  } finally {
    sending = false
  }
}

/** 关页面时：sendBeacon 不等响应，发出去就当成功；有一次发送正在路上就不重复发 */
function flushOnHide(): void {
  try {
    if (sending) return
    const sent = load()
    if (Object.keys(sent).length === 0) return
    if (navigator.sendBeacon?.(ENDPOINT, new Blob([payload(sent)], { type: 'application/json' }))) clearSent(sent)
  } catch {
    // 有的浏览器不让 sendBeacon 发 JSON：留着下次
  }
}

export function startClientEvents(): void {
  try {
    if (started) return
    started = true
    setTimeout(() => void flush(), FIRST_SEND_DELAY_MS)
    setInterval(() => void flush(), SEND_INTERVAL_MS)
    window.addEventListener('pagehide', flushOnHide)
  } catch {
    // 遥测不能影响页面
  }
}

/** 单元测试用：清掉内存里的状态 */
export function resetClientEventsForTest(): void {
  memory = {}
  sessionCounts.clear()
  started = false
  sending = false
}
