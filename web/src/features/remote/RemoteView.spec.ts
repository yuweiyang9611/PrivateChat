import { createApp, nextTick, ref } from 'vue'
import ElementPlus, { ElMessageBox } from 'element-plus'
import { expect, it, vi } from 'vitest'
import { i18n } from '@/i18n'
import { DesktopKind, DesktopReason, Features, FrameType, StatusCode, type DesktopState } from './protocol'
import type { RemoteClientEvents } from './RemoteClient'
import { telemetryApi } from './telemetryApi'
import { ViewerTelemetry } from './viewerTelemetry'
import { requestedSessionRoute } from './viewerStartup'
import { DEVICE_LINES_KEY, LEGACY_LINE_KEY, loadSavedLine, saveLine } from './savedLine'
import RemoteView from './RemoteView.vue'

let events: RemoteClientEvents
let clientTelemetry: ViewerTelemetry
const send = vi.fn()
const selectMonitor = vi.fn()
const setAudio = vi.fn((on: boolean) => events.audio(on ? 'playing' : 'off'))
const setTransport = vi.fn()
const dismissLineSuggestion = vi.fn()
const end = vi.fn(async () => {})
const getSession = vi.fn(async () => {})
const startSession = vi.fn(async () => ({ id: 'next', mode: 'Control', state: 'Active', targetDeviceId: 'target' }))
const routerReplace = vi.fn(async () => {})
let leave: () => void
const devices = ref<{ id: string; online: boolean; agentMode: string; agentFeatures: string[] | null }[]>([])
const sessions = ref<Record<string, { mode: string; state: string; targetDeviceId: string; consent?: string; endedAt?: string | null; endReason?: string | null }>>({
  demo: { mode: 'Control', state: 'Active', targetDeviceId: 'target' },
})
const load = vi.fn(async () => {})
vi.mock('@/stores/remote', () => ({ useRemoteStore: () => ({
  get sessions() { return sessions.value },
  get: getSession, start: startSession, end, load,
  get devices() { return devices.value },
}) }))
vi.mock('@/stores/family', () => ({ useFamilyStore: () => ({ load: vi.fn() }) }))
vi.mock('vue-router', () => ({ useRouter: () => ({ replace: routerReplace, push: vi.fn() }), onBeforeRouteLeave: (guard: () => void) => { leave = guard } }))
vi.mock('./RemoteAudio', () => ({ audioSupported: () => true }))
vi.mock('./RemoteClient', () => ({
  webCodecsSupported: () => true,
  RemoteClient: class {
    private readonly data: ViewerTelemetry
    constructor(_id: string, _canvas: HTMLCanvasElement, on: RemoteClientEvents, data: ViewerTelemetry) {
      events = on
      this.data = data
      clientTelemetry = data
    }
    connect() { events.state('streaming') }
    selectMonitor = selectMonitor
    send = send
    setAudio = setAudio
    setVideo() {}
    setTransport = setTransport
    dismissLineSuggestion = dismissLineSuggestion
    resumeAudio() {}
    close() { this.data.stop(performance.now()) }
  },
}))

it('刷新后接着累计遥测，定时报中途汇总；关闭客户端后报最后一份并收掉页面监听', async () => {
  vi.useFakeTimers()
  const root = document.body.appendChild(document.createElement('div'))
  const app = createApp(RemoteView, { id: 'demo' }).use(i18n).use(ElementPlus)
  const viewer = vi.spyOn(telemetryApi, 'viewer').mockResolvedValue(true)
  const savedKey = 'remote.telemetry.demo'
  const previous = new ViewerTelemetry()
  previous.keyFrameRequest(0)
  sessionStorage.setItem(savedKey, JSON.stringify(previous.save(0)))
  try {
    app.mount(root)
    await nextTick()
    expect(sessionStorage.getItem(savedKey)).toBeNull()
    const stopped = vi.spyOn(clientTelemetry, 'stop')
    clientTelemetry.update(performance.now(), { visible: true, connected: true, line: 'relay' })
    clientTelemetry.keyFrameRequest(performance.now())
    await vi.advanceTimersByTimeAsync(60_000)
    expect(viewer).toHaveBeenLastCalledWith('demo', expect.objectContaining({ final: false, keyFrameRequests: 2, pageLoads: 2 }), false)

    window.dispatchEvent(new Event('pagehide'))
    expect(viewer).toHaveBeenLastCalledWith('demo', expect.objectContaining({ final: false }), true)
    expect(JSON.parse(sessionStorage.getItem(savedKey)!)).toMatchObject({ keyFrameRequests: 2 })
    leave()
    expect(end).toHaveBeenCalledWith('demo')
    app.unmount()
    expect(sessionStorage.getItem(savedKey)).toBeNull()
    expect(viewer).toHaveBeenLastCalledWith('demo', expect.objectContaining({ final: true, keyFrameRequests: 2 }), true)
    expect(stopped.mock.invocationCallOrder[0]!).toBeLessThan(viewer.mock.invocationCallOrder.at(-1)!)

    window.dispatchEvent(new Event('pagehide'))
    await vi.advanceTimersByTimeAsync(60_000)
    expect(viewer).toHaveBeenCalledTimes(3)
  } finally {
    if (root.childNodes.length) app.unmount()
    root.remove()
    sessionStorage.removeItem(savedKey)
    viewer.mockRestore()
    end.mockClear()
    vi.useRealTimers()
  }
})

it('同页重建和被接手后再接回保留首帧与累计，空档不计时，真正切页才报 final', async () => {
  vi.useFakeTimers()
  const root = document.body.appendChild(document.createElement('div'))
  const mount = () => createApp(RemoteView, { id: 'demo' }).use(i18n).use(ElementPlus)
  const viewer = vi.spyOn(telemetryApi, 'viewer').mockResolvedValue(true)
  const key = 'remote.telemetry.demo'
  const state = { visible: true, connected: true, line: 'relay' } as const
  const historyState = history.state
  let app = mount()
  try {
    history.replaceState(requestedSessionRoute('demo', performance.now()).state, '')
    app.mount(root)
    await nextTick()
    clientTelemetry.startup.connecting(performance.now())
    clientTelemetry.update(performance.now(), state)
    vi.advanceTimersByTime(150)
    clientTelemetry.startup.painted(performance.now(), 'relay')
    clientTelemetry.keyFrameRequest(performance.now())
    vi.advanceTimersByTime(59_850)
    expect(JSON.parse(sessionStorage.getItem(key)!)).toMatchObject({ totalMs: 60_000, pageLoads: 1 })
    // 没有新增帧率样本，仍应按累计秒数上报。
    clientTelemetry.tick(performance.now(), state)
    vi.advanceTimersByTime(60_000)
    expect(viewer).toHaveBeenLastCalledWith('demo', expect.objectContaining({ final: false, seconds: 120 }), false)
    clientTelemetry.tick(performance.now(), state)
    vi.advanceTimersByTime(4000)
    app.unmount()
    expect(viewer).toHaveBeenLastCalledWith('demo', expect.objectContaining({ final: false, seconds: 124 }), true)

    sessionStorage.removeItem(key) // 即使读不到存档，同一文档也能继续。
    app = mount()
    app.mount(root)
    await nextTick()
    clientTelemetry.startup.connecting(performance.now())
    clientTelemetry.update(performance.now(), state)
    vi.advanceTimersByTime(1000)
    clientTelemetry.stop(performance.now()) // RemoteClient 在发 replaced 事件前已关闭
    events.ended('replaced')
    await nextTick()
    expect(viewer).toHaveBeenLastCalledWith('demo', expect.objectContaining({ final: false, seconds: 125 }), true)
    expect(JSON.parse(sessionStorage.getItem(key)!)).toMatchObject({ totalMs: 125_000 })
    viewer.mockClear()
    window.dispatchEvent(new Event('pagehide'))
    window.dispatchEvent(new Event('offline'))
    vi.advanceTimersByTime(48 * 60_000)
    expect(viewer).not.toHaveBeenCalled()
    root.querySelector<HTMLButtonElement>('[data-testid=remote-take-over]')!.click()
    await nextTick()
    clientTelemetry.startup.connecting(performance.now())
    clientTelemetry.update(performance.now(), state)
    vi.advanceTimersByTime(4000)
    clientTelemetry.startup.painted(performance.now(), 'realtime')
    leave()
    app.unmount()
    expect(viewer).toHaveBeenCalledExactlyOnceWith('demo', expect.objectContaining({
      final: true, seconds: 129, visibleSeconds: 129, pageLoads: 1, keyFrameRequests: 1,
      network: expect.objectContaining({ offline: 0 }),
      reloadReasons: { update: 0, staleChunk: 0, reauth: 0, other: 0 },
      startup: expect.objectContaining({ firstFrameLine: 'relay', requestToFirstFrameMs: 150, connectToFirstFrameMs: 150 }),
    }), true)
    expect(sessionStorage.getItem(key)).toBeNull()
  } finally {
    if (root.childNodes.length) app.unmount()
    root.remove()
    history.replaceState(historyState, '')
    sessionStorage.removeItem(key)
    viewer.mockRestore()
    end.mockClear()
    vi.useRealTimers()
  }
})

it('安全桌面上暂停正在排队和新来的输入，仍可静音、结束，普通桌面回来后才恢复输入', async () => {
  const root = document.body.appendChild(document.createElement('div'))
  const app = createApp(RemoteView, { id: 'demo' }).use(i18n).use(ElementPlus)
  const byId = (id: string) => root.querySelector<HTMLElement>(`[data-testid="${id}"]`)
  try {
    app.mount(root)
    await nextTick()
    events.config({ width: 640, height: 480, fps: 30, monitor: 0, features: Features.Audio })
    await nextTick()
    const stage = byId('remote-stage')!
    const canvas = byId('remote-canvas')!
    const clearRect = vi.fn()
    Object.defineProperty(canvas, 'getContext', { value: () => ({ clearRect }) })
    const key = (code: string, ctrlKey = false) => stage.dispatchEvent(new KeyboardEvent('keydown', { code, ctrlKey }))
    key('KeyV', true) // paste 事件还没到，页面上有一条待发送的按键
    events.status(StatusCode.SecureDesktop, '')
    events.status(StatusCode.CaptureFailed, '')
    await nextTick()

    expect(byId('remote-blocked')?.textContent).toContain('远程画面与操作已暂停')
    expect(canvas.style.display).toBe('none')
    expect(byId('remote-type')).toBeNull()
    key('KeyA')
    canvas.dispatchEvent(new WheelEvent('wheel', { deltaY: 120 }))
    stage.focus()
    const paste = new Event('paste', { cancelable: true })
    Object.defineProperty(paste, 'clipboardData', { value: { getData: () => '本机文字' } })
    document.dispatchEvent(paste)
    byId('remote-sound')!.click()
    byId('remote-end')!.click()
    expect(setAudio.mock.calls).toEqual([[true], [false]])
    expect(end).toHaveBeenCalledWith('demo')

    events.status(StatusCode.Ok, '')
    await nextTick()
    await new Promise((resolve) => setTimeout(resolve, 175)) // 恢复后也不能补发旧的 Ctrl+V
    expect(send).not.toHaveBeenCalled()
    expect(byId('remote-blocked')).toBeNull()
    expect(canvas.style.display).not.toBe('none')
    expect(clearRect).toHaveBeenCalledOnce()
    key('KeyA')
    expect(send.mock.calls[0]?.[0][0]).toBe(FrameType.Key)
  } finally {
    app.unmount()
    root.remove()
    localStorage.removeItem('remote.sound')
  }
})

it('管理员确认可看时保留画布，只允许切到主显示器', async () => {
  const root = document.body.appendChild(document.createElement('div'))
  const app = createApp(RemoteView, { id: 'demo' }).use(i18n).use(ElementPlus)
  try {
    app.mount(root)
    await nextTick()
    events.config({ width: 640, height: 480, fps: 30, monitor: 1, features: 0 })
    events.monitors([{ index: 0, width: 640, height: 480, primary: true }, { index: 1, width: 640, height: 480, primary: false }])
    events.desktop({ epoch: 3, kind: DesktopKind.SecurePrompt, see: true, operate: false, fresh: true, sas: false, reason: 0, fromTimestamp: 20 })
    await nextTick()
    expect(root.querySelector('[data-testid=remote-secure-prompt]')?.textContent).toContain('现在只能看')
    // 没认出是 UAC 提示（Ctrl+Alt+Del 之类）：不写"管理员确认"
    expect(root.querySelector('[data-testid=remote-secure-prompt]')?.textContent).toContain('Windows 安全界面（Ctrl+Alt+Del 等）')
    events.desktop({ epoch: 3, kind: DesktopKind.SecurePrompt, see: true, operate: false, fresh: true, sas: false, reason: 0, fromTimestamp: 20, uac: true })
    await nextTick()
    expect(root.querySelector('[data-testid=remote-secure-prompt]')?.textContent).toContain('Windows 安全提示（管理员确认）')
    expect(root.querySelector<HTMLElement>('[data-testid=remote-canvas]')?.style.display).not.toBe('none')
    expect(root.querySelector('[data-testid=remote-type]')).toBeNull()
    root.querySelector<HTMLButtonElement>('[data-testid=remote-primary]')!.click()
    expect(selectMonitor).toHaveBeenCalledWith(0)
  } finally {
    app.unmount()
    root.remove()
  }
})

it('新画面发过回执前不传键鼠，安全界面上的粘贴不读剪贴板也不补发按键', async () => {
  const root = document.body.appendChild(document.createElement('div'))
  const app = createApp(RemoteView, { id: 'demo' }).use(i18n).use(ElementPlus)
  try {
    app.mount(root)
    await nextTick()
    const stage = root.querySelector<HTMLElement>('[data-testid=remote-stage]')!
    stage.focus()
    const key = (code: string, ctrlKey = false) => stage.dispatchEvent(new KeyboardEvent('keydown', { code, ctrlKey, cancelable: true }))
    const screen = { epoch: 5, kind: DesktopKind.SecurePrompt, see: true, operate: true, sas: false, fresh: false, reason: 0, fromTimestamp: 0 }
    send.mockClear()
    key('KeyV', true)
    events.desktop(screen)
    events.desktopSeen(4)
    key('KeyA')
    events.desktop({ ...screen, fresh: true, fromTimestamp: 20 })
    key('KeyA')
    expect(send).not.toHaveBeenCalled()
    events.desktopSeen(5)
    expect(key('KeyV', true)).toBe(false)
    const paste = new Event('paste', { cancelable: true })
    const getData = vi.fn()
    Object.defineProperty(paste, 'clipboardData', { value: { getData } })
    expect(document.dispatchEvent(paste)).toBe(false)
    expect(getData).not.toHaveBeenCalled()
    await new Promise(resolve => setTimeout(resolve, 175))
    expect(send).not.toHaveBeenCalled()
    key('KeyA')
    expect(send).toHaveBeenCalledTimes(1)
    events.desktop({ ...screen, epoch: 6, fresh: true })
    events.desktopSeen(5)
    key('KeyA')
    expect(send).toHaveBeenCalledTimes(1)
  } finally {
    app.unmount()
    root.remove()
  }
})

it('只有对方发了功能位并且当前画面已回执才显示安全界面的 Ctrl+Alt+Del', async () => {
  const root = document.body.appendChild(document.createElement('div'))
  const app = createApp(RemoteView, { id: 'demo' }).use(i18n).use(ElementPlus)
  const button = () => root.querySelector<HTMLButtonElement>('[data-testid=secure-prompt-sas]')
  try {
    app.mount(root)
    await nextTick()
    const config = { width: 640, height: 480, fps: 30, monitor: 0, features: 0 }
    events.config(config)
    events.desktop({ epoch: 5, kind: DesktopKind.SecurePrompt, see: true, operate: true, sas: false, fresh: true, reason: 0, fromTimestamp: 10 })
    await nextTick()
    expect(button()).toBeNull()
    events.config({ ...config, features: Features.SecureAttention })
    await nextTick()
    expect(button()).toBeNull()
    events.desktopSeen(5)
    await nextTick()
    expect(button()).not.toBeNull()
    send.mockClear()
    button()!.click()
    expect(send).toHaveBeenCalledWith(new Uint8Array([FrameType.SpecialKey, 1]))
    events.config(config)
    await nextTick()
    expect(button()).toBeNull()
  } finally {
    app.unmount()
    root.remove()
  }
})

it('暂停的遮罩按对方电脑说的原因提示；没说过（老被控端）就是默认的提示、没有 data-desktop-kind；不认识的原因也用默认的', async () => {
  const root = document.body.appendChild(document.createElement('div'))
  const app = createApp(RemoteView, { id: 'demo' }).use(i18n).use(ElementPlus)
  const cover = () => root.querySelector<HTMLElement>('[data-testid="remote-blocked"]')
  const hint = () => root.querySelector<HTMLElement>('[data-testid="remote-blocked-hint"]')?.textContent ?? ''
  const paused = (d: Partial<DesktopState>): DesktopState =>
    ({ epoch: 1, kind: DesktopKind.SecurePrompt, see: false, operate: false, sas: false, fresh: false, reason: DesktopReason.NotYet, fromTimestamp: 0, ...d })
  try {
    app.mount(root)
    await nextTick()
    const canvas = root.querySelector<HTMLElement>('[data-testid="remote-canvas"]')!
    Object.defineProperty(canvas, 'getContext', { value: () => ({ clearRect: vi.fn() }) })
    events.config({ width: 640, height: 480, fps: 30, monitor: 0, features: 0 })
    events.status(StatusCode.SecureDesktop, '对方电脑在锁屏或系统安全提示界面')
    await nextTick()
    // 老被控端（不发 Desktop 帧）：和以前一样
    expect(cover()?.hasAttribute('data-desktop-kind')).toBe(false)
    expect(cover()?.hasAttribute('data-desktop-reason')).toBe(false)
    expect(hint()).toContain('请对方在电脑上解锁或处理 Windows 安全提示')

    events.desktop(paused({ reason: DesktopReason.LocalOff }))
    await nextTick()
    expect(cover()?.dataset.desktopKind).toBe('SecurePrompt')
    expect(cover()?.dataset.desktopReason).toBe('LocalOff')
    expect(hint()).toContain('这台电脑没打开「锁屏和管理员确认时也能远程」')

    events.desktop(paused({ kind: DesktopKind.LockScreen, reason: DesktopReason.LockNeedsPin }))
    await nextTick()
    expect(cover()?.dataset.desktopKind).toBe('LockScreen')
    expect(hint()).toContain('锁屏时只有输了 PIN')

    events.desktop(paused({ reason: DesktopReason.CannotFollow }))
    await nextTick()
    expect(hint()).toContain('正在重试')

    events.desktop(paused({ reason: DesktopReason.NotYet }))
    await nextTick()
    expect(hint()).toContain('这个版本还不支持')
    events.desktop(paused({ reason: DesktopReason.ServerOff }))
    await nextTick()
    expect(hint()).toContain('主人在网页上关掉了')
    // 认不出来、登录界面也说清楚（以前和不认识的原因一样只有那句笼统的话）
    events.desktop(paused({ reason: DesktopReason.Unknown }))
    await nextTick()
    expect(hint()).toContain('认不出来的 Windows 界面')
    events.desktop(paused({ reason: DesktopReason.SignIn }))
    await nextTick()
    expect(hint()).toContain('登录界面')
    events.desktop(paused({ reason: 99 }))
    await nextTick()
    expect(hint()).toContain('请对方在电脑上解锁或处理 Windows 安全提示')
    expect(cover()?.dataset.desktopReason).toBe('99')
    events.desktop(paused({ kind: 42, reason: DesktopReason.Unknown }))
    await nextTick()
    expect(cover()?.dataset.desktopKind).toBe('42')
    expect(cover()?.dataset.desktopReason).toBe('Unknown')

    // 状态说能看了：遮罩收起
    events.desktop(paused({ kind: DesktopKind.Normal, see: true, operate: true, reason: DesktopReason.None }))
    events.status(StatusCode.Ok, '')
    await nextTick()
    expect(cover()).toBeNull()
  } finally {
    app.unmount()
    root.remove()
  }
})

it('从空设备列表加载运行方式，暂停时只给在线的按用户运行电脑提示', async () => {
  const root = document.body.appendChild(document.createElement('div'))
  const app = createApp(RemoteView, { id: 'demo' }).use(i18n).use(ElementPlus)
  const userLine = () => root.querySelector('[data-testid="remote-blocked-user-mode"]')
  const switchLine = () => root.querySelector('[data-testid="remote-blocked-service-switch"]')
  const switchingLine = () => root.querySelector('[data-testid="remote-blocked-switching"]')
  const userDevice = { id: 'target', online: true, agentMode: 'user', agentFeatures: [] }
  load.mockClear()
  try {
    app.mount(root)
    await nextTick()
    expect(load).toHaveBeenCalledOnce()
    const canvas = root.querySelector<HTMLCanvasElement>('[data-testid="remote-canvas"]')!
    Object.defineProperty(canvas, 'getContext', { value: () => ({ clearRect: vi.fn() }) })
    events.config({ width: 640, height: 480, fps: 30, monitor: 0, features: 0 })
    events.status(StatusCode.SecureDesktop, '')
    await nextTick()
    expect(userLine()).toBeNull()

    devices.value = [{ ...userDevice, id: 'other', agentFeatures: ['serviceSwitch'] }, userDevice]
    await nextTick()
    expect(userLine()?.textContent).toContain('这边看不到，也点不了')
    expect(switchLine()).toBeNull()

    devices.value = [{ ...userDevice, agentFeatures: ['serviceSwitch'] }]
    await nextTick()
    expect(switchLine()?.textContent).toContain('装成系统服务')

    // 对方正在装成系统服务：说正在装，不再叫人去点「装成系统服务…」
    devices.value = [{ ...userDevice, agentFeatures: ['serviceSwitching'] }]
    await nextTick()
    expect(switchingLine()?.textContent).toContain('正在把这台电脑的远程协助装成系统服务')
    expect(userLine()).toBeNull()
    expect(switchLine()).toBeNull()

    devices.value = [{ ...userDevice, agentFeatures: ['serviceSwitch'] }]
    await nextTick()
    expect(switchingLine()).toBeNull()
    expect(switchLine()?.textContent).toContain('装成系统服务')

    devices.value = [{ ...userDevice, online: false, agentFeatures: null }]
    await nextTick()
    expect(userLine()).toBeNull()
    expect(switchLine()).toBeNull()

    devices.value = [{ ...userDevice, agentMode: 'service', agentFeatures: ['serviceSwitch'] }]
    await nextTick()
    expect(userLine()).toBeNull()
    expect(switchLine()).toBeNull()
  } finally {
    app.unmount()
    root.remove()
    devices.value = []
  }
})

it('锁屏上能看时显示锁屏标签和 Ctrl+Alt+Del，输入文字时不显示打的字；电脑前有人在用时说明为什么停了', async () => {
  const root = document.body.appendChild(document.createElement('div'))
  const app = createApp(RemoteView, { id: 'demo' }).use(i18n).use(ElementPlus)
  const label = () => root.querySelector<HTMLElement>('[data-testid=remote-lock-screen]')
  const lock = (d: Partial<DesktopState>): DesktopState =>
    ({ epoch: 7, kind: DesktopKind.LockScreen, see: true, operate: true, sas: false, fresh: true, reason: DesktopReason.None, fromTimestamp: 30, ...d })
  try {
    app.mount(root)
    await nextTick()
    events.config({ width: 640, height: 480, fps: 30, monitor: 0, features: Features.SecureAttention })
    events.desktop(lock({}))
    events.desktopSeen(7)
    await nextTick()
    expect(label()?.textContent).toContain('对方电脑：锁屏')
    expect(root.querySelector('[data-testid=remote-secure-prompt]')).toBeNull()
    expect(root.querySelector('[data-testid=secure-prompt-sas]')).not.toBeNull()
    root.querySelector<HTMLButtonElement>('[data-testid=remote-type]')!.click()
    await nextTick()
    await nextTick()
    const input = root.querySelector<HTMLInputElement>('[data-testid=remote-text] input') ?? root.querySelector<HTMLInputElement>('input[data-testid=remote-text]')
    expect(input?.type).toBe('password')
    // 电脑前有人动了键鼠：还能看，不能操作，标签上说明
    events.desktop(lock({ epoch: 8, operate: false, reason: DesktopReason.LocalUser }))
    await nextTick()
    expect(label()?.textContent).toContain('电脑前有人在用')
    expect(label()?.getAttribute('data-desktop-reason')).toBe('LocalUser')
    expect(root.querySelector('[data-testid=secure-prompt-sas]')).toBeNull()
    expect(root.querySelector('[data-testid=remote-type]')).toBeNull()
  } finally {
    app.unmount()
    root.remove()
  }
})

it('回到平常桌面那一段还没回执时不显示 Ctrl+Alt+Del（被控端这时也不会按）', async () => {
  const root = document.body.appendChild(document.createElement('div'))
  const app = createApp(RemoteView, { id: 'demo' }).use(i18n).use(ElementPlus)
  const item = () => root.querySelector('[data-testid=remote-sas]')
  const normal = (d: Partial<DesktopState>): DesktopState =>
    ({ epoch: 9, kind: DesktopKind.Normal, see: true, operate: true, sas: false, fresh: false, reason: DesktopReason.None, fromTimestamp: 0, ...d })
  try {
    app.mount(root)
    await nextTick()
    events.config({ width: 640, height: 480, fps: 30, monitor: 0, features: Features.SecureAttention })
    events.desktop(normal({}))
    await nextTick()
    expect(item()).toBeNull()
    events.desktop(normal({ fresh: true, fromTimestamp: 40 }))
    await nextTick()
    expect(item()).toBeNull()
    events.desktopSeen(9)
    await nextTick()
    expect(item()).not.toBeNull()
    expect(root.querySelector('[data-testid=secure-prompt-sas]')).toBeNull()
  } finally {
    app.unmount()
    root.remove()
  }
})

it('UAC 提示上输入文字的框也不显示打的字；换了界面、关上框，没发的字都清掉', async () => {
  const root = document.body.appendChild(document.createElement('div'))
  const app = createApp(RemoteView, { id: 'demo' }).use(i18n).use(ElementPlus)
  const input = () => root.querySelector<HTMLInputElement>('[data-testid=remote-text] input') ?? root.querySelector<HTMLInputElement>('input[data-testid=remote-text]')
  const uac = (d: Partial<DesktopState>): DesktopState =>
    ({ epoch: 11, kind: DesktopKind.SecurePrompt, see: true, operate: true, sas: false, fresh: true, reason: DesktopReason.None, fromTimestamp: 50, ...d })
  try {
    app.mount(root)
    await nextTick()
    events.config({ width: 640, height: 480, fps: 30, monitor: 0, features: 0 })
    events.desktop(uac({}))
    events.desktopSeen(11)
    await nextTick()
    root.querySelector<HTMLButtonElement>('[data-testid=remote-type]')!.click()
    await nextTick()
    await nextTick()
    expect(input()?.type).toBe('password')
    expect(document.activeElement).toBe(input())
    input()!.value = '管理员密码'
    input()!.dispatchEvent(new Event('input'))
    await nextTick()
    expect(input()?.value).toBe('管理员密码')
    // 回到平常桌面：框收起来、没发的字清掉；再打开是明文、空的
    events.desktop({ epoch: 12, kind: DesktopKind.Normal, see: true, operate: true, sas: false, fresh: true, reason: DesktopReason.None, fromTimestamp: 60 })
    events.desktopSeen(12)
    await nextTick()
    await nextTick()
    expect(input()).toBeNull()
    root.querySelector<HTMLButtonElement>('[data-testid=remote-type]')!.click()
    await nextTick()
    await nextTick()
    expect(input()?.type).toBe('text')
    expect(input()?.value).toBe('')
    input()!.value = '草稿'
    input()!.dispatchEvent(new Event('input'))
    await nextTick()
    root.querySelector<HTMLButtonElement>('[data-testid=remote-type]')!.click()
    await nextTick()
    root.querySelector<HTMLButtonElement>('[data-testid=remote-type]')!.click()
    await nextTick()
    await nextTick()
    expect(input()?.value).toBe('')
  } finally {
    app.unmount()
    root.remove()
  }
})

it('鼠标移动合并着发，按键、滚轮之前先发；对方的指针：控制时换成它的形状，鼠标离开画面后叠在它报的位置上', async () => {
  const root = document.body.appendChild(document.createElement('div'))
  const app = createApp(RemoteView, { id: 'demo' }).use(i18n).use(ElementPlus)
  const byId = (id: string) => root.querySelector<HTMLElement>(`[data-testid="${id}"]`)
  try {
    app.mount(root)
    await nextTick()
    events.config({ width: 300, height: 150, fps: 30, monitor: 0, features: Features.LocalCursor })
    await nextTick()
    const stage = byId('remote-stage')!
    const canvas = byId('remote-canvas')! as HTMLCanvasElement
    // jsdom 不排版：画布按 300×150 摆在 (0, 0)，和它的像素一样大
    canvas.getBoundingClientRect = () => ({ left: 0, top: 0, width: 300, height: 150, right: 300, bottom: 150, x: 0, y: 0, toJSON: () => ({}) })
    send.mockClear()
    const move = (x: number, y: number) => canvas.dispatchEvent(new MouseEvent('pointermove', { clientX: x, clientY: y }))
    move(30, 15)
    move(150, 75)
    expect(send).not.toHaveBeenCalled()
    stage.dispatchEvent(new KeyboardEvent('keydown', { code: 'KeyA' }))
    expect(send.mock.calls.map(([frame]) => (frame as Uint8Array)[0])).toEqual([FrameType.MouseMove, FrameType.Key])
    const sentMove = new DataView((send.mock.calls[0]![0] as Uint8Array).buffer)
    expect([sentMove.getFloat32(1, true), sentMove.getFloat32(5, true)]).toEqual([0.5, 0.5]) // 只发了最后那个
    send.mockClear()
    move(75, 75)
    canvas.dispatchEvent(new WheelEvent('wheel', { deltaY: 120 }))
    expect(send.mock.calls.map(([frame]) => (frame as Uint8Array)[0])).toEqual([FrameType.MouseMove, FrameType.Wheel])

    // 对方发来指针的形状和位置：鼠标在画面上、正在控制 → 画布的 CSS cursor 就是它（画面 1:1 显示，原图原样用）
    expect(canvas.dataset.localCursor).toBe('off')
    events.cursor({ type: 'cursorShape', id: 5, hotX: 1, hotY: 2, width: 12, height: 19, png: Uint8Array.of(1, 2, 3) })
    events.cursor({ type: 'cursorPosition', id: 5, x: 150, y: 75, frameWidth: 300, frameHeight: 150, visible: true, inVideo: false })
    await nextTick()
    expect(canvas.dataset.localCursor).toBe('local')
    expect(canvas.style.cursor).toContain('data:image/png;base64,AQID')
    expect(byId('remote-cursor')).toBeNull() // 这边刚动过：不叠
    // 鼠标离开画面：叠在对方报的位置上（热点对准 (150, 75)）
    canvas.dispatchEvent(new MouseEvent('pointerleave'))
    await nextTick()
    const overlay = byId('remote-cursor') as HTMLImageElement
    expect(overlay.getAttribute('src')).toBe('data:image/png;base64,AQID')
    expect(overlay.style.transform).toBe('translate(149px, 73px)')
    expect([overlay.style.width, overlay.style.height]).toEqual(['12px', '19px'])
    // 对方的指针藏起来了：不叠；回到画面上时用普通箭头（不跟着藏，弱网上要等一个往返对方才重新显示）
    events.cursor({ type: 'cursorPosition', id: 0, x: 0, y: 0, frameWidth: 300, frameHeight: 150, visible: false, inVideo: false })
    move(100, 100)
    await nextTick()
    expect(byId('remote-cursor')).toBeNull()
    expect(canvas.style.cursor).toBe('default')
    // 指针画在画面里了（Windows 安全界面等）：这边什么都不画
    events.cursor({ type: 'cursorPosition', id: 0, x: 0, y: 0, frameWidth: 300, frameHeight: 150, visible: false, inVideo: true })
    await nextTick()
    expect(canvas.dataset.localCursor).toBe('video')
    expect(canvas.style.cursor).toBe('')
    // 对端换了连接：作废
    events.cursor({ type: 'cursorPosition', id: 5, x: 1, y: 1, frameWidth: 300, frameHeight: 150, visible: true, inVideo: false })
    events.cursor(null)
    await nextTick()
    expect(canvas.dataset.localCursor).toBe('off')
  } finally {
    app.unmount()
    root.remove()
  }
})

it('快速线路出问题：原因一直摆着并说明在第几次重试，正在接时不摆"重试"，停下来后工具栏不再写"正在接"；英文界面原因也是英文', async () => {
  vi.stubGlobal('RTCPeerConnection', class {})
  const root = document.body.appendChild(document.createElement('div'))
  const app = createApp(RemoteView, { id: 'demo' }).use(i18n).use(ElementPlus)
  const byId = (id: string) => root.querySelector<HTMLElement>(`[data-testid="${id}"]`)
  const problem = (phase: 'waiting' | 'trying' | 'manual' | 'stopped', attempt = 2) =>
    ({ reason: '14 秒没有出画面（画面包停了）', kind: { code: 'firstFrameStalled' as const, seconds: 14 }, retrying: phase !== 'stopped', phase, attempt, max: 5 })
  const locale = i18n.global.locale.value
  try {
    app.mount(root)
    await nextTick()
    events.config({ width: 640, height: 480, fps: 30, monitor: 0, features: Features.Realtime })
    events.line('connecting')
    await nextTick()
    expect(byId('remote-line-problem')).toBeNull()
    expect(byId('remote-line-retry')).toBeNull()
    expect(byId('remote-line-fast')?.textContent).toContain('正在接快速线路')

    events.line('connecting', problem('waiting'))
    await nextTick()
    expect(byId('remote-line-problem')?.textContent).toBe('上次没接上（14 秒没有出画面（画面包停了））。稍后进行第 2/5 次自动重试。')
    expect(byId('remote-line-problem')?.dataset).toMatchObject({ phase: 'waiting', attempt: '2', retrying: 'true' })
    expect(byId('remote-line-retry')).not.toBeNull()

    // 自动重试发出去了：原因还在，"重试"收起来（握手中点了没反应）
    events.line('connecting', problem('trying'))
    await nextTick()
    expect(byId('remote-line-problem')?.textContent).toBe('上次没接上（14 秒没有出画面（画面包停了））。正在进行第 2/5 次自动重试。')
    expect(byId('remote-line-retry')).toBeNull()
    expect(byId('remote-line-use-standard')).not.toBeNull()

    events.line('connecting', problem('manual'))
    await nextTick()
    expect(byId('remote-line-problem')?.textContent).toBe('上次没接上（14 秒没有出画面（画面包停了））。正在重新连接快速线路。')
    expect(byId('remote-line-retry')).toBeNull()

    // 自动重试用完：说明停了、能做什么；工具栏不再写"正在接"
    events.line('connecting', problem('stopped', 5))
    await nextTick()
    expect(byId('remote-line-problem')?.textContent).toBe('快速线路接不上（14 秒没有出画面（画面包停了））。自动重试已停止。你可以重试或切到标准线路。')
    expect(byId('remote-line-problem')?.dataset.retrying).toBe('false')
    expect(byId('remote-line-retry')).not.toBeNull()
    expect(byId('remote-line-fast')?.textContent?.trim()).toBe('快速线路')

    // 英文界面：原因按种类翻译；对方电脑给的原文（中文）换成一句通用的
    i18n.global.locale.value = 'en'
    await nextTick()
    expect(byId('remote-line-problem')?.textContent).toBe('Fast connection failed (no picture after 14 seconds, and video data stopped). Automatic retries have stopped. Retry, or use the standard connection.')
    events.line('connecting', { reason: '控制端没有接上快速线路', kind: { code: 'agent' }, retrying: true, phase: 'trying', attempt: 1, max: 5 })
    await nextTick()
    expect(byId('remote-line-problem')?.textContent).toBe('Last attempt failed (the other computer could not connect). Automatic retry 1 of 5 is in progress.')
    i18n.global.locale.value = 'zh-CN'
    await nextTick()
    expect(byId('remote-line-problem')?.textContent).toBe('上次没接上（控制端没有接上快速线路）。正在进行第 1/5 次自动重试。')
    // 没有种类的原因（老写法）照原文
    events.line('connecting', { reason: '别的原因', retrying: true, phase: 'waiting', attempt: 1, max: 5 })
    await nextTick()
    expect(byId('remote-line-problem')?.textContent).toContain('上次没接上（别的原因）')

    // 出画面：提示撤掉
    events.line('realtime')
    await nextTick()
    expect(byId('remote-line-problem')).toBeNull()
    expect(byId('remote-line-wait')).toBeNull()
  } finally {
    i18n.global.locale.value = locale
    app.unmount()
    root.remove()
    vi.unstubAllGlobals()
  }
})

it('对方暂时没响应：提示条带着秒数、不挡操作；和快速线路的问题提示同时摆着时把中间那块往下让；暂停、等对方连上来时不摆', async () => {
  vi.stubGlobal('RTCPeerConnection', class {})
  const root = document.body.appendChild(document.createElement('div'))
  const app = createApp(RemoteView, { id: 'demo' }).use(i18n).use(ElementPlus)
  const byId = (id: string) => root.querySelector<HTMLElement>(`[data-testid="${id}"]`)
  const locale = i18n.global.locale.value
  try {
    app.mount(root)
    await nextTick()
    const canvas = byId('remote-canvas')!
    Object.defineProperty(canvas, 'getContext', { value: () => ({ clearRect: vi.fn() }) })
    events.config({ width: 640, height: 480, fps: 30, monitor: 0, features: Features.Realtime })
    await nextTick()
    expect(byId('remote-peer-quiet')).toBeNull()

    events.quiet(5)
    await nextTick()
    const bar = byId('remote-peer-quiet')!
    expect(bar.dataset.seconds).toBe('5')
    expect(bar.textContent?.trim()).toBe('对方电脑暂时没有响应（已 5 秒）。连接还在，恢复后会自动继续。')
    expect(bar.className).toContain('pointer-events-none')
    events.quiet(12)
    await nextTick()
    expect(byId('remote-peer-quiet')?.dataset.seconds).toBe('12')

    // 和快速线路的问题提示一起：两句都在，中间那块往下让出提示条的位置
    events.line('connecting', { reason: '收不到对方的数据', kind: { code: 'noData' }, retrying: true, phase: 'waiting', attempt: 1, max: 5 })
    await nextTick()
    expect(byId('remote-line-problem')).not.toBeNull()
    expect(byId('remote-peer-quiet')).not.toBeNull()
    expect(byId('remote-line-wait')?.classList.contains('pt-16')).toBe(true)

    i18n.global.locale.value = 'en'
    await nextTick()
    expect(byId('remote-peer-quiet')?.textContent?.trim()).toBe('The other computer isn’t responding right now (12 s). The connection is still open and will pick up again once it recovers.')
    i18n.global.locale.value = locale
    await nextTick()

    // 暂停（安全桌面）、截屏失败时那些遮罩说得更准：不摆
    events.status(StatusCode.SecureDesktop, '')
    await nextTick()
    expect(byId('remote-peer-quiet')).toBeNull()
    events.status(StatusCode.Ok, '')
    await nextTick()
    expect(byId('remote-peer-quiet')).not.toBeNull()
    events.state('waiting-agent')
    await nextTick()
    expect(byId('remote-peer-quiet')).toBeNull()
    events.state('streaming')
    await nextTick()

    // 又收到了对方的帧：收起，让出来的位置也还回去
    events.quiet(0)
    await nextTick()
    expect(byId('remote-peer-quiet')).toBeNull()
    expect(byId('remote-line-wait')?.classList.contains('pt-16')).toBe(false)
  } finally {
    i18n.global.locale.value = locale
    app.unmount()
    root.remove()
    vi.unstubAllGlobals()
  }
})

it.each([
  ['上次选了标准线路', 'relay', true],
  ['上次选了快速线路', 'realtime', false],
  ['从没选过', null, false],
] as const)('%s：线路按钮旁说明"沿用上次的选择"，自己在菜单里选过一次就不再说', async (_name, saved, shown) => {
  vi.stubGlobal('RTCPeerConnection', class {})
  if (saved) localStorage.setItem('remote.transport', saved)
  else localStorage.removeItem('remote.transport')
  const root = document.body.appendChild(document.createElement('div'))
  const app = createApp(RemoteView, { id: 'demo' }).use(i18n).use(ElementPlus)
  const byId = (id: string) => root.querySelector<HTMLElement>(`[data-testid="${id}"]`)
  try {
    app.mount(root)
    await nextTick()
    // 还不知道对方支不支持快速线路（没有线路按钮）：也不说
    expect(byId('remote-line-remembered')).toBeNull()
    events.config({ width: 640, height: 480, fps: 30, monitor: 0, features: Features.Realtime })
    await nextTick()
    expect(byId('remote-line-remembered')?.textContent?.trim()).toBe(shown ? '上次选的是标准线路，这次沿用' : undefined)
    if (!shown) return
    byId('remote-line-fast')!.querySelector('input')!.click()
    await nextTick()
    expect(byId('remote-line-remembered')).toBeNull()
    // 再切回标准线路：这是这次自己选的，不再说"沿用上次"
    byId('remote-line-standard')!.querySelector('input')!.click()
    await nextTick()
    expect(localStorage.getItem('remote.transport')).toBe('relay')
    expect(loadSavedLine('target')).toBe('relay')
    expect(byId('remote-line-remembered')).toBeNull()
  } finally {
    app.unmount()
    root.remove()
    localStorage.clear()
    vi.unstubAllGlobals()
  }
})

it('按目标 deviceId 独立记忆线路偏好，刷新异步加载会话与接手保持一致，不改写旧全局键', async () => {
  vi.stubGlobal('RTCPeerConnection', class {})
  localStorage.clear()
  localStorage.setItem(LEGACY_LINE_KEY, 'relay')
  saveLine('dev-fast', 'realtime')
  saveLine('dev-std', 'relay')
  setTransport.mockClear()

  // 模拟刷新页面：挂载时 store 里还没有该会话，由 remote.get 异步带回 targetDeviceId
  sessions.value = {}
  getSession.mockImplementationOnce(async () => {
    sessions.value = { refresh1: { mode: 'Control', state: 'Active', targetDeviceId: 'dev-fast' } }
  })
  const root = document.body.appendChild(document.createElement('div'))
  const app = createApp(RemoteView, { id: 'refresh1' }).use(i18n).use(ElementPlus)
  const byId = (id: string) => root.querySelector<HTMLElement>(`[data-testid="${id}"]`)
  try {
    app.mount(root)
    await vi.waitFor(() => expect(setTransport).toHaveBeenCalledWith(true))
    expect(byId('remote-line-remembered')).toBeNull()
    expect(localStorage.getItem(LEGACY_LINE_KEY)).toBe('relay')

    // 另一标签页把这个设备切成了标准线路，本页被顶掉后再点“在这里继续”接手：沿用该设备最新偏好
    saveLine('dev-fast', 'relay')
    events.ended('replaced')
    await nextTick()
    setTransport.mockClear()
    byId('remote-take-over')!.click()
    await nextTick()
    expect(setTransport).toHaveBeenCalledWith(false)
    events.config({ width: 640, height: 480, fps: 30, monitor: 0, features: Features.Realtime })
    await nextTick()
    expect(byId('remote-line-remembered')).not.toBeNull()
    // 切换 dev-fast 回快速：只更新 dev-fast，dev-std 与旧全局键不受影响
    byId('remote-line-fast')!.querySelector('input')!.click()
    await nextTick()
    expect(loadSavedLine('dev-fast')).toBe('realtime')
    expect(loadSavedLine('dev-std')).toBe('relay')
    expect(localStorage.getItem(LEGACY_LINE_KEY)).toBe('relay')
  } finally {
    app.unmount()
    root.remove()
    sessions.value = { demo: { mode: 'Control', state: 'Active', targetDeviceId: 'target' } }
    getSession.mockReset().mockResolvedValue(undefined)
    localStorage.clear()
    vi.unstubAllGlobals()
  }
})

it('快速线路不可用（旧被控端 / 无 WebRTC / 服务端未开启 serverOff）时，不得误覆盖用户偏好', async () => {
  localStorage.clear()
  saveLine('target', 'realtime')
  setTransport.mockClear()

  const root = document.body.appendChild(document.createElement('div'))
  let app = createApp(RemoteView, { id: 'demo' }).use(i18n).use(ElementPlus)
  const byId = (id: string) => root.querySelector<HTMLElement>(`[data-testid="${id}"]`)
  try {
    // 1. 浏览器无 RTCPeerConnection / 对方老版本不支持 Features.Realtime：不显示切线按钮，不覆写偏好
    app.mount(root)
    await nextTick()
    events.config({ width: 640, height: 480, fps: 30, monitor: 0, features: 0 })
    await nextTick()
    expect(byId('remote-line-fast')).toBeNull()
    expect(loadSavedLine('target')).toBe('realtime')
    app.unmount()

    // 2. 服务端关闭快速线路（serverOff）：用户点遮罩上的“切到标准线路”只切本次会话，不覆盖偏好
    vi.stubGlobal('RTCPeerConnection', class {})
    app = createApp(RemoteView, { id: 'demo' }).use(i18n).use(ElementPlus)
    app.mount(root)
    await nextTick()
    events.config({ width: 640, height: 480, fps: 30, monitor: 0, features: Features.Realtime })
    events.line('connecting', { reason: '服务器没有开快速线路', kind: { code: 'serverOff' }, retrying: false, phase: 'stopped', attempt: 1, max: 5 })
    await nextTick()
    setTransport.mockClear()
    byId('remote-line-use-standard')!.click()
    await nextTick()
    expect(setTransport).toHaveBeenCalledWith(false)
    expect(loadSavedLine('target')).toBe('realtime')
    expect(JSON.parse(localStorage.getItem(DEVICE_LINES_KEY)!)).toEqual({ target: 'realtime' })
    leave()
  } finally {
    if (root.childNodes.length) app.unmount()
    root.remove()
    localStorage.clear()
    end.mockClear()
    vi.unstubAllGlobals()
  }
})

it('Ended 页“再试一次”（含 PIN 会话）按原 targetDeviceId 发起新会话', async () => {
  startSession.mockClear()
  routerReplace.mockClear()
  const prompt = vi.spyOn(ElMessageBox, 'prompt').mockResolvedValue({ value: '246810', action: 'confirm' } as never)
  sessions.value = { endedPin: { mode: 'Control', state: 'Ended', targetDeviceId: 'dev-pin', consent: 'Unattended', endedAt: '2026-12-15T00:00:00Z', endReason: 'disconnected' } }
  const root = document.body.appendChild(document.createElement('div'))
  const app = createApp(RemoteView, { id: 'endedPin' }).use(i18n).use(ElementPlus)
  try {
    app.mount(root)
    await nextTick()
    const buttons = Array.from(root.querySelectorAll<HTMLButtonElement>('[data-testid="remote-ended"] button'))
    buttons[1]!.click()
    await vi.waitFor(() => expect(startSession).toHaveBeenCalledWith('dev-pin', 'Control', '246810'))
    expect(routerReplace).toHaveBeenCalledOnce()
  } finally {
    prompt.mockRestore()
    app.unmount()
    root.remove()
    sessions.value = { demo: { mode: 'Control', state: 'Active', targetDeviceId: 'target' } }
  }
})

it('快速线路持续高丢包或卡顿提示：中英文齐全、可手动切线并记住偏好、可忽略、恢复后消失且仅提示一次、不干扰暂停与失败重试', async () => {
  vi.stubGlobal('RTCPeerConnection', class {})
  localStorage.clear()
  setTransport.mockClear()
  dismissLineSuggestion.mockClear()
  const locale = i18n.global.locale.value

  const root = document.body.appendChild(document.createElement('div'))
  let app = createApp(RemoteView, { id: 'demo' }).use(i18n).use(ElementPlus)
  const byId = (id: string) => root.querySelector<HTMLElement>(`[data-testid="${id}"]`)
  try {
    // 场景 A：提示出现 → 权限暂停 / 失败重试时不显示 → 英文文案 → 手动点击切到标准线路接入原逻辑
    app.mount(root)
    await nextTick()
    const canvas = byId('remote-canvas')!
    Object.defineProperty(canvas, 'getContext', { value: () => ({ clearRect: vi.fn() }) })
    events.config({ width: 640, height: 480, fps: 30, monitor: 0, features: Features.Realtime })
    events.line('realtime')
    events.lineSuggestion('loss')
    await nextTick()
    expect(byId('remote-line-suggest')?.dataset.reason).toBe('loss')
    expect(byId('remote-line-suggest-text')?.textContent).toBe('快速线路持续丢包较多，可以切到标准线路试试')

    // 权限暂停（安全桌面）与快速线路重连等待时，不干扰已有遮罩
    events.status(StatusCode.SecureDesktop, '')
    await nextTick()
    expect(byId('remote-line-suggest')).toBeNull()
    events.status(StatusCode.Ok, '')
    await nextTick()
    expect(byId('remote-line-suggest')).not.toBeNull()
    events.line('connecting', { reason: '连接断开', kind: { code: 'disconnected' }, retrying: true, phase: 'waiting', attempt: 1, max: 5 })
    await nextTick()
    expect(byId('remote-line-suggest')).toBeNull()
    expect(byId('remote-line-problem')).not.toBeNull()
    events.line('realtime')
    await nextTick()

    // 英文文案检查
    i18n.global.locale.value = 'en'
    await nextTick()
    expect(byId('remote-line-suggest-text')?.textContent).toBe('The fast connection has sustained packet loss. Try switching to the standard connection.')
    expect(byId('remote-line-suggest-standard')?.textContent?.trim()).toBe('Use standard connection')
    expect(byId('remote-line-suggest-dismiss')?.textContent?.trim()).toBe('Dismiss')
    i18n.global.locale.value = 'zh-CN'
    await nextTick()

    // 点击手动按钮：切到标准线路、记住该设备偏好、记入 overlayToRelay 遥测、收起提示
    const env = { browser: 'Edge 158', platform: 'Windows', screenWidth: 1920, screenHeight: 1080, devicePixelRatio: 1, hardwareConcurrency: 8 }
    const beforeOverlay = clientTelemetry.snapshot(performance.now(), env, false).lines?.overlayToRelay ?? 0
    setTransport.mockClear()
    byId('remote-line-suggest-standard')!.click()
    await nextTick()
    expect(setTransport).toHaveBeenCalledWith(false)
    expect(loadSavedLine('target')).toBe('relay')
    expect(byId('remote-line-suggest')).toBeNull()
    expect(clientTelemetry.snapshot(performance.now(), env, false).lines?.overlayToRelay).toBe(beforeOverlay + 1)
    leave()
    app.unmount()

    // 场景 B：stutter 提示 → 恢复后消失 → 同一会话再次触发（含接手后）不再弹出
    localStorage.clear()
    app = createApp(RemoteView, { id: 'demo' }).use(i18n).use(ElementPlus)
    app.mount(root)
    await nextTick()
    events.config({ width: 640, height: 480, fps: 30, monitor: 0, features: Features.Realtime })
    events.line('realtime')
    events.lineSuggestion('stutter')
    await nextTick()
    expect(byId('remote-line-suggest-text')?.textContent).toBe('快速线路持续卡顿，可以切到标准线路试试')
    i18n.global.locale.value = 'en'
    await nextTick()
    expect(byId('remote-line-suggest-text')?.textContent).toBe('The fast connection keeps stuttering. Try switching to the standard connection.')
    i18n.global.locale.value = 'zh-CN'
    await nextTick()

    // 恢复后消失
    events.lineSuggestion(null)
    await nextTick()
    expect(byId('remote-line-suggest')).toBeNull()
    // 同一会话（包括被顶掉再接手后）不再弹出第二次
    events.lineSuggestion('loss')
    await nextTick()
    expect(byId('remote-line-suggest')).toBeNull()
    events.ended('replaced')
    await nextTick()
    byId('remote-take-over')!.click()
    await nextTick()
    events.config({ width: 640, height: 480, fps: 30, monitor: 0, features: Features.Realtime })
    events.line('realtime')
    events.lineSuggestion('loss')
    await nextTick()
    expect(byId('remote-line-suggest')).toBeNull()
    app.unmount()

    // 场景 C：点击忽略立即收起并通知客户端，不再弹出
    app = createApp(RemoteView, { id: 'demo' }).use(i18n).use(ElementPlus)
    app.mount(root)
    await nextTick()
    events.config({ width: 640, height: 480, fps: 30, monitor: 0, features: Features.Realtime })
    events.line('realtime')
    events.lineSuggestion('loss')
    await nextTick()
    expect(byId('remote-line-suggest')).not.toBeNull()
    byId('remote-line-suggest-dismiss')!.click()
    await nextTick()
    expect(byId('remote-line-suggest')).toBeNull()
    expect(dismissLineSuggestion).toHaveBeenCalledOnce()
    events.lineSuggestion('stutter')
    await nextTick()
    expect(byId('remote-line-suggest')).toBeNull()
    leave()
  } finally {
    i18n.global.locale.value = locale
    if (root.childNodes.length) app.unmount()
    root.remove()
    localStorage.clear()
    end.mockClear()
    vi.unstubAllGlobals()
  }
})
