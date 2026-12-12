/**
 * 页面马上要被我们自己整页刷新 / 跳走时，先在这里记下原因。
 * 线上复盘时通话里只有一个 leave=unload、远程里只有"页面加载了两次"，分不清是用户关的、点了更新、
 * 旧分片自动刷新，还是登录过期跳去重新验证——只能翻 nginx 日志去猜。
 * 两个读法：正要卸载的这个页面读 pendingNavigation()（通话的离开方式）；刷新回来的新页面读 previousNavigation()（远程的重载原因）。
 */
export type NavigationReason = 'update' | 'stale-chunk' | 'reauth'

const KEY = 'pc.navReason'
/** 记下原因之后这么久还没真的走（被拦住了、用户取消了），就不再算数 */
const PENDING_MS = 15_000
/** 新页面认上一个页面留下的原因的时限：跳去重新验证要过一遍 Cloudflare，给得宽一点 */
const PREVIOUS_MS = 120_000

const REASONS: readonly string[] = ['update', 'stale-chunk', 'reauth']

let pending: { reason: NavigationReason; at: number } | null = null
let previous: NavigationReason | null | undefined

/** 在调用 location.reload / assign 之前调 */
export function markNavigation(reason: NavigationReason): void {
  pending = { reason, at: Date.now() }
  try {
    sessionStorage.setItem(KEY, JSON.stringify(pending))
  } catch {
    // 存不了：新页面就当不知道原因
  }
}

/** 这个页面正要因为什么被我们自己刷新 / 跳走；不是我们发起的（用户关页面、手动刷新）是 null */
export function pendingNavigation(): NavigationReason | null {
  return pending && Date.now() - pending.at < PENDING_MS ? pending.reason : null
}

/** 这个页面是上一个页面因为什么刷新 / 跳转之后加载出来的；不知道（用户自己刷新、新开的）是 null。只在第一次调用时读一次并清掉 */
export function previousNavigation(): NavigationReason | null {
  if (previous !== undefined) return previous
  previous = null
  try {
    const raw = sessionStorage.getItem(KEY)
    sessionStorage.removeItem(KEY)
    const saved = raw ? JSON.parse(raw) as { reason?: unknown; at?: unknown } : null
    if (saved && typeof saved.reason === 'string' && REASONS.includes(saved.reason)
      && typeof saved.at === 'number' && Date.now() - saved.at < PREVIOUS_MS) {
      previous = saved.reason as NavigationReason
    }
  } catch {
    // 读不了、内容坏了：当不知道
  }
  return previous
}

/** 测试用 */
export function resetNavigationForTest(): void {
  pending = null
  previous = undefined
}
