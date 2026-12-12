// "立即更新"：正忙时不刷新、保留提示；不忙时照常切换并刷新
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

const ctl = vi.hoisted(() => ({
  busy: false,
  updateSW: vi.fn(async () => {}),
  waiting: null as unknown,
  listeners: [] as (() => void)[],
}))

vi.mock('./busy', () => ({ isPageBusy: () => ctl.busy }))

import { applyUpdate, needRefresh, onActivatedElsewhere, pageNavigation, setUpdateSW } from './updateFlow'
import { pendingNavigation, resetNavigationForTest } from './navigationReason'

let reload: ReturnType<typeof vi.fn<() => void>>
let assign: ReturnType<typeof vi.fn<(url: string) => void>>

beforeEach(() => {
  ctl.busy = false
  ctl.waiting = null
  ctl.listeners = []
  resetNavigationForTest()
  sessionStorage.clear()
  ctl.updateSW.mockClear()
  needRefresh.value = true
  reload = vi.fn<() => void>()
  assign = vi.fn<(url: string) => void>()
  pageNavigation.reload = reload
  pageNavigation.assign = assign
  Object.defineProperty(navigator, 'serviceWorker', {
    configurable: true,
    value: {
      getRegistration: async () => ({ waiting: ctl.waiting }),
      addEventListener: (type: string, cb: () => void) => { if (type === 'controllerchange') ctl.listeners.push(cb) },
    },
  })
  setUpdateSW(ctl.updateSW)
})

afterEach(() => {
  delete (navigator as { serviceWorker?: unknown }).serviceWorker
})

describe('applyUpdate', () => {
  it('正忙：不刷新、不切换，"有新版本"留着', async () => {
    ctl.busy = true
    ctl.waiting = {}
    expect(await applyUpdate()).toBe(false)
    expect(needRefresh.value).toBe(true)
    expect(reload).not.toHaveBeenCalled()
    expect(ctl.updateSW).not.toHaveBeenCalled()
  })

  it('不忙、新版本已被别的窗口切过去：直接刷新', async () => {
    expect(await applyUpdate()).toBe(true)
    expect(needRefresh.value).toBe(false)
    expect(reload).toHaveBeenCalledOnce()
  })

  it('带地址：刷新到那个地址', async () => {
    await applyUpdate('/drive/my')
    expect(assign).toHaveBeenCalledWith('/drive/my')
    expect(reload).not.toHaveBeenCalled()
  })

  it('不忙、有等待中的新版本：让它接管，接管后刷新一次', async () => {
    ctl.waiting = {}
    expect(await applyUpdate()).toBe(true)
    expect(ctl.updateSW).toHaveBeenCalledWith(true)
    expect(reload).not.toHaveBeenCalled()
    // 插件随后报"新 SW 接管了"：点更新的就是本窗口，不用再亮提示
    onActivatedElsewhere()
    expect(needRefresh.value).toBe(false)
    ctl.listeners.forEach((cb) => cb())
    ctl.listeners.forEach((cb) => cb())
    expect(reload).toHaveBeenCalledOnce()
  })

  it('刷新前标了原因：默认是 update，旧分片传 stale-chunk；被拦住的不标', async () => {
    ctl.busy = true
    await applyUpdate()
    expect(pendingNavigation()).toBeNull()
    ctl.busy = false
    await applyUpdate()
    expect(pendingNavigation()).toBe('update')
    resetNavigationForTest()
    await applyUpdate('/calls', 'stale-chunk')
    expect(pendingNavigation()).toBe('stale-chunk')
    expect(assign).toHaveBeenCalledWith('/calls')
  })

  it('等新版本接管的路径也标原因；接管时正忙没刷新，这个标记 15 秒后自己过期', async () => {
    vi.useFakeTimers()
    try {
      ctl.waiting = {}
      await applyUpdate(undefined, 'stale-chunk')
      expect(pendingNavigation()).toBe('stale-chunk')
      ctl.busy = true
      ctl.listeners.forEach((cb) => cb())
      expect(reload).not.toHaveBeenCalled()
      vi.advanceTimersByTime(15_001)
      expect(pendingNavigation()).toBeNull()
    } finally {
      vi.useRealTimers()
    }
  })

  it('等接管的这一会儿忙起来了：不刷新，提示留着', async () => {
    ctl.waiting = {}
    await applyUpdate()
    ctl.busy = true
    ctl.listeners.forEach((cb) => cb())
    expect(reload).not.toHaveBeenCalled()
    expect(needRefresh.value).toBe(true)
    needRefresh.value = false
    onActivatedElsewhere()
    expect(needRefresh.value).toBe(true)
  })
})
