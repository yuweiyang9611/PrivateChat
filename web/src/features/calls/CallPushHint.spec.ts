import { createApp, defineComponent, h, nextTick, type App } from 'vue'
import { createMemoryHistory, createRouter, type Router } from 'vue-router'
import { createI18n } from 'vue-i18n'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import en from '@/i18n/en'
import zhCN from '@/i18n/zh-CN'
import type { PushState } from '@/push'
import {
  detectCallPushStatus,
  isIosBrowserNeedsInstall,
  probeBrowserSubscription,
  type SubscriptionProbeResult,
} from './pushHint'

const mocked = vi.hoisted(() => ({
  supported: true,
  enablePush: vi.fn<() => Promise<boolean>>(),
  refreshPushState: vi.fn<() => Promise<void>>(),
  warn: vi.fn<(msg: string) => void>(),
}))

vi.mock('@/push', async () => {
  const { ref } = await import('vue')
  return {
    pushState: ref<PushState>('default'),
    pushSupported: () => mocked.supported,
    enablePush: () => mocked.enablePush(),
    refreshPushState: () => mocked.refreshPushState(),
  }
})

vi.mock('@/pwa/install', async () => {
  const { ref } = await import('vue')
  return {
    isIos: false,
    isStandalone: ref(false),
  }
})

vi.mock('@/net/online', async () => {
  const { ref } = await import('vue')
  return {
    online: ref(true),
  }
})

vi.mock('element-plus', () => ({
  ElMessage: {
    warning: (msg: string) => mocked.warn(msg),
  },
}))

import { pushState } from '@/push'
import { isStandalone } from '@/pwa/install'
import { online } from '@/net/online'
import CallPushHint from './CallPushHint.vue'

const ElButtonStub = defineComponent({
  name: 'ElButton',
  props: {
    loading: Boolean,
    disabled: Boolean,
    type: String,
    size: String,
    plain: Boolean,
    round: Boolean,
  },
  setup(props, { slots }) {
    return () => h('button', { type: 'button', disabled: props.disabled || props.loading }, slots.default?.())
  },
})

const ElIconStub = defineComponent({
  name: 'ElIcon',
  props: { size: Number },
  setup(_props, { slots }) {
    return () => h('span', slots.default?.())
  },
})

const ElDialogStub = defineComponent({
  name: 'ElDialog',
  props: { modelValue: Boolean, title: String },
  setup(props, { slots }) {
    return () => (props.modelValue ? h('div', { 'data-testid': 'ios-guide-dialog' }, slots.default?.()) : null)
  },
})

const EmptyRoute = defineComponent({
  name: 'EmptyRoute',
  setup: () => () => h('div'),
})

const origSecureContext = Object.getOwnPropertyDescriptor(window, 'isSecureContext')
const origNotification = Object.getOwnPropertyDescriptor(globalThis, 'Notification')
const origServiceWorker = Object.getOwnPropertyDescriptor(navigator, 'serviceWorker')

function restoreDescriptor(target: object, key: string, desc: PropertyDescriptor | undefined): void {
  if (desc) Object.defineProperty(target, key, desc)
  else delete (target as Record<string, unknown>)[key]
}

interface BrowserEnvOptions {
  secure?: boolean
  supported?: boolean
  permission?: NotificationPermission | 'missing'
  registration?: unknown | 'throw' | 'missing-api'
}

function setupBrowserEnv(opts: BrowserEnvOptions = {}): { requestPermission: ReturnType<typeof vi.fn<() => Promise<NotificationPermission>>> } {
  const requestPermission = vi.fn<() => Promise<NotificationPermission>>(async () => 'default')
  mocked.supported = opts.supported ?? true

  Object.defineProperty(window, 'isSecureContext', {
    configurable: true,
    value: opts.secure ?? true,
  })

  if (opts.permission === 'missing') {
    delete (globalThis as Record<string, unknown>).Notification
  } else {
    Object.defineProperty(globalThis, 'Notification', {
      configurable: true,
      writable: true,
      value: {
        permission: opts.permission ?? 'default',
        requestPermission,
      },
    })
  }

  if (opts.registration === 'missing-api') {
    Object.defineProperty(navigator, 'serviceWorker', {
      configurable: true,
      value: {},
    })
  } else if (opts.registration === 'throw') {
    Object.defineProperty(navigator, 'serviceWorker', {
      configurable: true,
      value: {
        getRegistration: vi.fn(async () => { throw new Error('sw failed') }),
      },
    })
  } else {
    Object.defineProperty(navigator, 'serviceWorker', {
      configurable: true,
      value: {
        getRegistration: vi.fn(async () => opts.registration),
      },
    })
  }

  return { requestPermission }
}

async function flush(): Promise<void> {
  // 等订阅读取、路由和 Vue 本轮排队的微任务全部完成。
  await new Promise(resolve => setTimeout(resolve, 0))
  await nextTick()
}

describe('detectCallPushStatus', () => {
  const unusedProbe = async (): Promise<SubscriptionProbeResult> => {
    throw new Error('should not probe subscription')
  }

  afterEach(() => {
    restoreDescriptor(window, 'isSecureContext', origSecureContext)
    restoreDescriptor(globalThis, 'Notification', origNotification)
    restoreDescriptor(navigator, 'serviceWorker', origServiceWorker)
  })

  it('区分不支持、权限拒绝、未开启、已开启、状态未知', async () => {
    expect(await detectCallPushStatus({
      supported: false,
      storeState: 'unsupported',
      permission: null,
      probeSubscription: unusedProbe,
    })).toBe('unsupported')

    expect(await detectCallPushStatus({
      supported: true,
      storeState: 'default',
      permission: 'denied',
      probeSubscription: unusedProbe,
    })).toBe('denied')

    expect(await detectCallPushStatus({
      supported: true,
      storeState: 'default',
      permission: 'default',
      probeSubscription: unusedProbe,
    })).toBe('unsubscribed')

    expect(await detectCallPushStatus({
      supported: true,
      storeState: 'default',
      permission: 'granted',
      probeSubscription: async () => ({ kind: 'subscribed' }),
    })).toBe('subscribed')

    expect(await detectCallPushStatus({
      supported: true,
      storeState: 'default',
      permission: 'granted',
      probeSubscription: async () => ({ kind: 'unsubscribed' }),
    })).toBe('unsubscribed')

    expect(await detectCallPushStatus({
      supported: true,
      storeState: 'default',
      permission: 'granted',
      probeSubscription: async () => ({ kind: 'unknown' }),
    })).toBe('unknown')

    expect(await detectCallPushStatus({
      supported: true,
      storeState: 'default',
      permission: 'granted',
      probeSubscription: async () => { throw new Error('probe failed') },
    })).toBe('unknown')

    expect(await detectCallPushStatus({
      supported: true,
      storeState: 'unsubscribed',
      permission: 'granted',
      probeSubscription: async () => ({ kind: 'unknown' }),
    })).toBe('unsubscribed')
  })

  it('probeBrowserSubscription 在超时或无 Service Worker 注册时返回 unknown', async () => {
    Object.defineProperty(navigator, 'serviceWorker', {
      configurable: true,
      value: {
        getRegistration: () => new Promise<never>(() => undefined),
      },
    })
    expect(await probeBrowserSubscription(20)).toEqual({ kind: 'unknown' })

    Object.defineProperty(navigator, 'serviceWorker', {
      configurable: true,
      value: {
        getRegistration: async () => undefined,
      },
    })
    expect(await probeBrowserSubscription(20)).toEqual({ kind: 'unknown' })
  })

  it('isIosBrowserNeedsInstall 仅在 HTTPS 下的非独立模式 iOS 浏览器返回 true', () => {
    Object.defineProperty(window, 'isSecureContext', { configurable: true, value: true })
    expect(isIosBrowserNeedsInstall(true, false)).toBe(true)
    expect(isIosBrowserNeedsInstall(true, true)).toBe(false)
    expect(isIosBrowserNeedsInstall(false, false)).toBe(false)

    Object.defineProperty(window, 'isSecureContext', { configurable: true, value: false })
    expect(isIosBrowserNeedsInstall(true, false)).toBe(false)
  })
})

describe('CallPushHint', () => {
  let app: App | null = null
  let container: HTMLDivElement | null = null

  beforeEach(() => {
    pushState.value = 'default'
    isStandalone.value = false
    online.value = true
    mocked.supported = true
    mocked.enablePush.mockReset()
    mocked.refreshPushState.mockReset()
    mocked.refreshPushState.mockResolvedValue(undefined)
    mocked.warn.mockReset()
  })

  function unmountHint(): void {
    app?.unmount()
    app = null
    container?.remove()
    container = null
  }

  afterEach(() => {
    unmountHint()
    restoreDescriptor(window, 'isSecureContext', origSecureContext)
    restoreDescriptor(globalThis, 'Notification', origNotification)
    restoreDescriptor(navigator, 'serviceWorker', origServiceWorker)
  })

  async function mountHint(locale: 'zh-CN' | 'en' = 'zh-CN'): Promise<{ root: HTMLDivElement; router: Router }> {
    const router = createRouter({
      history: createMemoryHistory(),
      routes: [
        { path: '/calls', component: EmptyRoute },
        { path: '/settings', component: EmptyRoute },
      ],
    })
    await router.push('/calls')
    await router.isReady()

    const i18n = createI18n({
      legacy: false,
      locale,
      fallbackLocale: 'zh-CN',
      messages: { 'zh-CN': zhCN, en },
    })

    container = document.createElement('div')
    document.body.appendChild(container)

    app = createApp(CallPushHint)
    app.use(router)
    app.use(i18n)
    app.component('ElButton', ElButtonStub)
    app.component('ElIcon', ElIconStub)
    app.component('ElDialog', ElDialogStub)
    app.mount(container)

    await flush()
    return { root: container, router }
  }

  it('当前浏览器已开启订阅时不展示提示，也不自动请求权限', async () => {
    const { requestPermission } = setupBrowserEnv({
      permission: 'granted',
      registration: {
        pushManager: {
          getSubscription: vi.fn(async () => ({ endpoint: 'https://push.example/sub' })),
        },
      },
    })

    const { root } = await mountHint('zh-CN')
    expect(root.querySelector('[data-testid="call-push-hint"]')).toBeNull()
    expect(requestPermission).not.toHaveBeenCalled()
    expect(mocked.enablePush).not.toHaveBeenCalled()
    expect(mocked.refreshPushState).toHaveBeenCalledTimes(1)
  })

  it('未开启状态显示当前浏览器提示、开启按钮和设置入口，且挂载时不自动请求权限', async () => {
    const { requestPermission } = setupBrowserEnv({ permission: 'default' })
    const { root, router } = await mountHint('zh-CN')

    const hint = root.querySelector('[data-testid="call-push-hint"]')
    expect(hint?.getAttribute('data-state')).toBe('unsubscribed')
    expect(root.querySelector('[data-testid="call-push-hint-title"]')?.textContent).toBe(zhCN.calls.pushHint.unsubscribedTitle)
    expect(root.querySelector('[data-testid="call-push-hint-enable"]')).not.toBeNull()
    expect(requestPermission).not.toHaveBeenCalled()
    expect(mocked.enablePush).not.toHaveBeenCalled()

    const settingsBtn = root.querySelector<HTMLButtonElement>('[data-testid="call-push-hint-settings"]')
    settingsBtn?.click()
    await flush()
    expect(router.currentRoute.value.path).toBe('/settings')
  })

  it('点击开启通知后成功后隐藏提示；被拒绝时切到权限拒绝态', async () => {
    setupBrowserEnv({ permission: 'default' })
    mocked.enablePush.mockImplementationOnce(async () => {
      Object.defineProperty(globalThis, 'Notification', {
        configurable: true,
        writable: true,
        value: { permission: 'granted', requestPermission: vi.fn() },
      })
      Object.defineProperty(navigator, 'serviceWorker', {
        configurable: true,
        value: {
          getRegistration: vi.fn(async () => ({
            pushManager: {
              getSubscription: vi.fn(async () => ({ endpoint: 'https://push.example/sub' })),
            },
          })),
        },
      })
      pushState.value = 'subscribed'
      return true
    })

    const { root } = await mountHint('en')
    expect(root.querySelector('[data-testid="call-push-hint-title"]')?.textContent).toBe(en.calls.pushHint.unsubscribedTitle)

    root.querySelector<HTMLButtonElement>('[data-testid="call-push-hint-enable"]')?.click()
    await flush()
    expect(mocked.enablePush).toHaveBeenCalledTimes(1)
    expect(root.querySelector('[data-testid="call-push-hint"]')).toBeNull()

    // 模拟在设置页关闭后重新检测，再点开启却在浏览器弹窗里被拒绝
    unmountHint()

    pushState.value = 'default'
    setupBrowserEnv({ permission: 'default' })
    mocked.enablePush.mockImplementationOnce(async () => {
      Object.defineProperty(globalThis, 'Notification', {
        configurable: true,
        writable: true,
        value: { permission: 'denied', requestPermission: vi.fn() },
      })
      pushState.value = 'denied'
      return false
    })

    const second = await mountHint('en')
    second.root.querySelector<HTMLButtonElement>('[data-testid="call-push-hint-enable"]')?.click()
    await flush()
    const deniedHint = second.root.querySelector('[data-testid="call-push-hint"]')
    expect(deniedHint?.getAttribute('data-state')).toBe('denied')
    expect(second.root.querySelector('[data-testid="call-push-hint-title"]')?.textContent).toBe(en.calls.pushHint.deniedTitle)
    expect(second.root.querySelector('[data-testid="call-push-hint-enable"]')).toBeNull()
  })

  it('权限拒绝、不支持、状态未知均展示对应提示且绝不自动请求权限', async () => {
    // 1. 权限拒绝
    const deniedEnv = setupBrowserEnv({ permission: 'denied' })
    pushState.value = 'denied'
    const deniedView = await mountHint('zh-CN')
    expect(deniedView.root.querySelector('[data-testid="call-push-hint"]')?.getAttribute('data-state')).toBe('denied')
    expect(deniedView.root.querySelector('[data-testid="call-push-hint-title"]')?.textContent).toBe(zhCN.calls.pushHint.deniedTitle)
    expect(deniedView.root.querySelector('[data-testid="call-push-hint-enable"]')).toBeNull()
    expect(deniedEnv.requestPermission).not.toHaveBeenCalled()

    unmountHint()

    // 2. 不支持（英文）
    const unsupportedEnv = setupBrowserEnv({ supported: false, permission: 'missing' })
    pushState.value = 'unsupported'
    const unsupportedView = await mountHint('en')
    expect(unsupportedView.root.querySelector('[data-testid="call-push-hint"]')?.getAttribute('data-state')).toBe('unsupported')
    expect(unsupportedView.root.querySelector('[data-testid="call-push-hint-title"]')?.textContent).toBe(en.calls.pushHint.unsupportedTitle)
    expect(unsupportedView.root.querySelector('[data-testid="call-push-hint-enable"]')).toBeNull()
    expect(unsupportedEnv.requestPermission).not.toHaveBeenCalled()

    unmountHint()

    // 3. 状态未知（granted 但读取 SW 注册失败），支持重新检查而不请求权限
    const unknownEnv = setupBrowserEnv({ permission: 'granted', registration: 'throw' })
    pushState.value = 'default'
    const unknownView = await mountHint('zh-CN')
    expect(unknownView.root.querySelector('[data-testid="call-push-hint"]')?.getAttribute('data-state')).toBe('unknown')
    expect(unknownView.root.querySelector('[data-testid="call-push-hint-title"]')?.textContent).toBe(zhCN.calls.pushHint.unknownTitle)
    expect(unknownView.root.querySelector('[data-testid="call-push-hint-retry"]')).not.toBeNull()
    expect(unknownEnv.requestPermission).not.toHaveBeenCalled()

    // 恢复为已订阅后点击重新检查，提示应自动消失
    Object.defineProperty(navigator, 'serviceWorker', {
      configurable: true,
      value: {
        getRegistration: vi.fn(async () => ({
          pushManager: {
            getSubscription: vi.fn(async () => ({ endpoint: 'https://push.example/sub' })),
          },
        })),
      },
    })
    unknownView.root.querySelector<HTMLButtonElement>('[data-testid="call-push-hint-retry"]')?.click()
    await flush()
    expect(unknownView.root.querySelector('[data-testid="call-push-hint"]')).toBeNull()
    expect(unknownEnv.requestPermission).not.toHaveBeenCalled()
  })

  it('离线时点击开启通知仅提示离线，不发起订阅请求', async () => {
    setupBrowserEnv({ permission: 'default' })
    online.value = false
    const { root } = await mountHint('zh-CN')

    root.querySelector<HTMLButtonElement>('[data-testid="call-push-hint-enable"]')?.click()
    await flush()
    expect(mocked.enablePush).not.toHaveBeenCalled()
    expect(mocked.warn).toHaveBeenCalledWith(zhCN.chat.offlineAction)
  })

  it('权限已同意但服务端订阅失败时转为状态未知并提示失败，不误报为已开启', async () => {
    setupBrowserEnv({ permission: 'default' })
    mocked.enablePush.mockImplementationOnce(async () => {
      Object.defineProperty(globalThis, 'Notification', {
        configurable: true,
        writable: true,
        value: { permission: 'granted', requestPermission: vi.fn() },
      })
      pushState.value = 'default'
      return false
    })

    const { root } = await mountHint('zh-CN')
    root.querySelector<HTMLButtonElement>('[data-testid="call-push-hint-enable"]')?.click()
    await flush()

    expect(root.querySelector('[data-testid="call-push-hint"]')?.getAttribute('data-state')).toBe('unknown')
    expect(mocked.warn).toHaveBeenCalledWith(zhCN.calls.pushHint.enableFailed)
  })
})
