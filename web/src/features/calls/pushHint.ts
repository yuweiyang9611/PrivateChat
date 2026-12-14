import { pushSupported, type PushState } from '@/push'

/** 当前浏览器来电推送提示的状态：subscribed 表示已开启（不打扰），其余四种状态分别对应不同提示 */
export type CallPushHintStatus = 'subscribed' | 'unsubscribed' | 'denied' | 'unsupported' | 'unknown'

export type SubscriptionProbeResult =
  | { kind: 'subscribed' }
  | { kind: 'unsubscribed' }
  | { kind: 'unsupported' }
  | { kind: 'unknown' }

export interface CallPushProbeEnv {
  supported: boolean
  storeState: PushState
  /** 当前浏览器 Notification.permission；读取失败或不存在时为 null */
  permission: NotificationPermission | null
  /** 仅在权限为 granted 时被动读取当前浏览器订阅状态（绝不请求权限） */
  probeSubscription: () => Promise<SubscriptionProbeResult>
}

const DEFAULT_PROBE_TIMEOUT_MS = 3000

async function raceTimeout<T>(promise: Promise<T>, timeoutMs: number): Promise<{ ok: true; value: T } | { ok: false }> {
  let timer: ReturnType<typeof setTimeout> | undefined
  const safe = promise.then(
    (value): { ok: true; value: T } => ({ ok: true, value }),
    (): { ok: false } => ({ ok: false }),
  )
  try {
    return await Promise.race([
      safe,
      new Promise<{ ok: false }>((resolve) => {
        timer = setTimeout(() => resolve({ ok: false }), timeoutMs)
      }),
    ])
  } finally {
    if (timer !== undefined) clearTimeout(timer)
  }
}

export function isPushSupportedNow(): boolean {
  try {
    return typeof window !== 'undefined' && pushSupported()
  } catch {
    return false
  }
}

export function readNotificationPermission(): NotificationPermission | null {
  try {
    if (typeof Notification === 'undefined') return null
    const permission = Notification.permission
    return permission === 'granted' || permission === 'denied' || permission === 'default' ? permission : null
  } catch {
    return null
  }
}

export function isIosBrowserNeedsInstall(isIosDevice: boolean, standalone: boolean): boolean {
  try {
    return typeof window !== 'undefined' && window.isSecureContext && isIosDevice && !standalone
  } catch {
    return false
  }
}

/** 被动检查当前浏览器 Service Worker 的推送订阅，绝不等待永不返回的 ready，也不请求权限 */
export async function probeBrowserSubscription(timeoutMs = DEFAULT_PROBE_TIMEOUT_MS): Promise<SubscriptionProbeResult> {
  try {
    if (typeof navigator === 'undefined' || typeof navigator.serviceWorker?.getRegistration !== 'function') {
      return { kind: 'unknown' }
    }
    const regResult = await raceTimeout(navigator.serviceWorker.getRegistration(), timeoutMs)
    if (!regResult.ok || !regResult.value) return { kind: 'unknown' }

    const pushManager = regResult.value.pushManager
    if (!pushManager || typeof pushManager.getSubscription !== 'function') {
      return { kind: 'unsupported' }
    }

    const subResult = await raceTimeout(pushManager.getSubscription(), timeoutMs)
    if (!subResult.ok) return { kind: 'unknown' }
    return subResult.value ? { kind: 'subscribed' } : { kind: 'unsubscribed' }
  } catch {
    return { kind: 'unknown' }
  }
}

/**
 * 根据当前浏览器能力、权限与 Service Worker 订阅状态，判定应显示的来电通知提示状态。
 * 全程只做被动探测，绝不触发 Notification.requestPermission()。
 */
export async function detectCallPushStatus(env: CallPushProbeEnv): Promise<CallPushHintStatus> {
  if (!env.supported || env.storeState === 'unsupported') return 'unsupported'

  if (env.permission === 'denied') return 'denied'
  if (env.permission === 'default') return 'unsubscribed'

  if (env.permission === 'granted') {
    let probed: SubscriptionProbeResult
    try {
      probed = await env.probeSubscription()
    } catch {
      return 'unknown'
    }
    if (probed.kind === 'subscribed') return 'subscribed'
    if (probed.kind === 'unsubscribed') return 'unsubscribed'
    if (probed.kind === 'unsupported') return 'unsupported'
    // 浏览器侧未能确认订阅状态：若此前已明确退订过（如设置页手动关闭）仍按未开启；其余按状态未知，避免误报
    return env.storeState === 'unsubscribed' ? 'unsubscribed' : 'unknown'
  }

  // permission 无法读取或返回了非标准值：仅在共享状态明确给出结论时沿用，否则按状态未知
  if (env.storeState === 'denied') return 'denied'
  if (env.storeState === 'subscribed') return 'subscribed'
  if (env.storeState === 'unsubscribed') return 'unsubscribed'
  return 'unknown'
}

export async function detectBrowserCallPushStatus(
  storeState: PushState,
  timeoutMs = DEFAULT_PROBE_TIMEOUT_MS,
): Promise<CallPushHintStatus> {
  return await detectCallPushStatus({
    supported: isPushSupportedNow(),
    storeState,
    permission: readNotificationPermission(),
    probeSubscription: () => probeBrowserSubscription(timeoutMs),
  })
}
