// 旧页面打不开新分片：不忙就刷新一次（防来回刷），正忙就提示、忙完再刷
import { nextTick, ref } from 'vue'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'

const ctl = vi.hoisted(() => ({
  busy: null as unknown as { value: boolean },
  needRefresh: null as unknown as { value: boolean },
  applyUpdate: vi.fn(async (_url?: string, _reason?: string) => true),
  message: vi.fn(),
}))

vi.mock('./busy', async () => {
  const { computed } = await import('vue')
  return { isPageBusy: () => ctl.busy.value, usePageBusy: () => computed(() => ctl.busy.value) }
})
vi.mock('./updateFlow', () => ({
  get needRefresh() { return ctl.needRefresh },
  applyUpdate: ctl.applyUpdate,
}))
vi.mock('element-plus', () => ({ ElMessage: ctl.message }))

import {
  AFTER_BUSY_DELAY_MS, STALE_RELOAD_COOLDOWN_MS, STALE_RELOAD_KEY,
  handleStaleChunk, installStaleChunkHandlers, isChunkLoadError, resetStaleChunkForTest,
} from './staleChunk'
import { pendingNavigation, resetNavigationForTest } from './navigationReason'

beforeEach(() => {
  vi.useFakeTimers()
  ctl.busy = ref(false)
  ctl.needRefresh = ref(false)
  ctl.applyUpdate.mockReset()
  ctl.applyUpdate.mockResolvedValue(true)
  ctl.message.mockReset()
  sessionStorage.clear()
  resetStaleChunkForTest()
  resetNavigationForTest()
})

afterEach(() => {
  vi.useRealTimers()
})

describe('isChunkLoadError', () => {
  it.each([
    'Failed to fetch dynamically imported module: https://x/assets/ChatPage-abc.js',
    'error loading dynamically imported module: https://x/assets/a.js',
    'Importing a module script failed.',
    'Unable to preload CSS for /assets/a.css',
  ])('认出：%s', (m) => {
    expect(isChunkLoadError(new TypeError(m))).toBe(true)
  })

  it('别的错误不算', () => {
    expect(isChunkLoadError(new Error('Navigation cancelled'))).toBe(false)
    expect(isChunkLoadError(null)).toBe(false)
  })
})

describe('handleStaleChunk', () => {
  it('不忙：刷新到要去的地址，并记下时间', () => {
    handleStaleChunk('/drive/my')
    // 原因要带过去，否则 applyUpdate 会把这次刷新记成"用户点了更新"
    expect(ctl.applyUpdate).toHaveBeenCalledExactlyOnceWith('/drive/my', 'stale-chunk')
    expect(Number(sessionStorage.getItem(STALE_RELOAD_KEY))).toBe(Date.now())
    expect(ctl.message).not.toHaveBeenCalled()
  })

  it('同一次失败报了两遍（预加载 + 路由）：只刷一次', () => {
    handleStaleChunk('/drive/my')
    handleStaleChunk()
    expect(ctl.applyUpdate).toHaveBeenCalledOnce()
  })

  it('刚自动刷新过还是打不开：不再刷，改成亮出更新提示让用户点', () => {
    sessionStorage.setItem(STALE_RELOAD_KEY, String(Date.now() - 1000))
    handleStaleChunk('/drive/my')
    expect(ctl.applyUpdate).not.toHaveBeenCalled()
    expect(ctl.needRefresh.value).toBe(true)
    // 没刷新就不能留下"刷新原因"，否则之后别的原因的页面加载会被误认
    expect(pendingNavigation()).toBeNull()
  })

  it('上次自动刷新已经过了冷却时间：照常刷', () => {
    sessionStorage.setItem(STALE_RELOAD_KEY, String(Date.now() - STALE_RELOAD_COOLDOWN_MS - 1))
    handleStaleChunk()
    expect(ctl.applyUpdate).toHaveBeenCalledOnce()
  })

  it('正忙：不刷新，提示一句；忙完稍等再自动刷新一次', async () => {
    ctl.busy.value = true
    handleStaleChunk('/drive/my')
    handleStaleChunk()
    expect(ctl.applyUpdate).not.toHaveBeenCalled()
    expect(ctl.message).toHaveBeenCalled()
    expect(ctl.message.mock.calls[0]![0]).toMatchObject({ type: 'info', grouping: true })
    expect(ctl.needRefresh.value).toBe(true)

    vi.advanceTimersByTime(60_000)
    expect(ctl.applyUpdate).not.toHaveBeenCalled()

    ctl.busy.value = false
    await nextTick()
    vi.advanceTimersByTime(AFTER_BUSY_DELAY_MS - 1)
    expect(ctl.applyUpdate).not.toHaveBeenCalled()
    vi.advanceTimersByTime(1)
    expect(ctl.applyUpdate).toHaveBeenCalledOnce()

    // 之后再忙再闲，不会再刷第二次
    ctl.busy.value = true
    await nextTick()
    ctl.busy.value = false
    await nextTick()
    vi.advanceTimersByTime(AFTER_BUSY_DELAY_MS * 2)
    expect(ctl.applyUpdate).toHaveBeenCalledOnce()
  })

  it('忙完后的等待里又忙起来（挂断后马上又接了电话）：接着等', async () => {
    ctl.busy.value = true
    handleStaleChunk()
    ctl.busy.value = false
    await nextTick()
    vi.advanceTimersByTime(AFTER_BUSY_DELAY_MS / 2)
    ctl.busy.value = true
    await nextTick()
    vi.advanceTimersByTime(AFTER_BUSY_DELAY_MS * 2)
    expect(ctl.applyUpdate).not.toHaveBeenCalled()
    ctl.busy.value = false
    await nextTick()
    vi.advanceTimersByTime(AFTER_BUSY_DELAY_MS)
    expect(ctl.applyUpdate).toHaveBeenCalledOnce()
  })

  it('忙完时刚自动刷新过：不刷，留着提示', async () => {
    sessionStorage.setItem(STALE_RELOAD_KEY, String(Date.now()))
    ctl.busy.value = true
    handleStaleChunk()
    ctl.busy.value = false
    await nextTick()
    vi.advanceTimersByTime(AFTER_BUSY_DELAY_MS)
    expect(ctl.applyUpdate).not.toHaveBeenCalled()
    expect(ctl.needRefresh.value).toBe(true)
  })

  it('刷新被 applyUpdate 挡下（那一刻忙起来了）：之后还能再试', async () => {
    ctl.applyUpdate.mockResolvedValueOnce(false)
    handleStaleChunk()
    await Promise.resolve()
    await Promise.resolve()
    sessionStorage.clear()
    handleStaleChunk()
    expect(ctl.applyUpdate).toHaveBeenCalledTimes(2)
  })
})

describe('installStaleChunkHandlers', () => {
  function fakeRouter() {
    let handler: ((err: unknown, to: { fullPath: string }) => void) | undefined
    return {
      router: { onError: (h: typeof handler) => { handler = h } },
      fail: (err: unknown, fullPath: string) => handler!(err, { fullPath }),
    }
  }

  it('路由懒加载失败：带上要去的地址刷新；别的路由错误不管', () => {
    const r = fakeRouter()
    installStaleChunkHandlers(r.router as never)
    r.fail(new Error('boom'), '/calls')
    expect(ctl.applyUpdate).not.toHaveBeenCalled()
    r.fail(new TypeError('Failed to fetch dynamically imported module: /assets/CallsPage.js'), '/calls')
    expect(ctl.applyUpdate).toHaveBeenCalledExactlyOnceWith('/calls', 'stale-chunk')
  })

  it('非路由的懒加载失败（vite:preloadError）：延后一拍再处理，让路由先带地址', () => {
    const r = fakeRouter()
    installStaleChunkHandlers(r.router as never)
    window.dispatchEvent(new Event('vite:preloadError'))
    expect(ctl.applyUpdate).not.toHaveBeenCalled()
    vi.advanceTimersByTime(0)
    expect(ctl.applyUpdate).toHaveBeenCalledExactlyOnceWith(undefined, 'stale-chunk')
  })
})
