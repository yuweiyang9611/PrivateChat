import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import {
  MAX_CODES, MAX_PER_SESSION, QUEUE_KEY, SEND_INTERVAL_MS,
  reportClientEvent, resetClientEventsForTest, startClientEvents,
} from './clientEvents'

const queue = () => JSON.parse(localStorage.getItem(QUEUE_KEY) ?? '{}') as Record<string, number>

describe('clientEvents', () => {
  beforeEach(() => {
    localStorage.clear()
    resetClientEventsForTest()
    vi.useFakeTimers()
  })
  afterEach(() => {
    vi.useRealTimers()
    vi.unstubAllGlobals()
  })

  it('累加同一个代码，detail 拼在类别后面', () => {
    reportClientEvent('pwa', 'applied')
    reportClientEvent('pwa', 'applied')
    reportClientEvent('js-error')
    expect(queue()).toEqual({ 'pwa:applied': 2, 'js-error': 1 })
  })

  it('不同的代码最多 50 个，已有的照常累加', () => {
    for (let i = 0; i < MAX_CODES + 10; i++) reportClientEvent('js-error', `E${i}`)
    expect(Object.keys(queue())).toHaveLength(MAX_CODES)
    reportClientEvent('js-error', 'E0')
    expect(queue()['js-error:E0']).toBe(2)
  })

  it('同一个代码每个页面会话最多计 20 次', () => {
    for (let i = 0; i < 100; i++) reportClientEvent('pwa', 'stale-reload')
    expect(queue()['pwa:stale-reload']).toBe(MAX_PER_SESSION)
  })

  it('存不了 localStorage 也不抛错', () => {
    vi.spyOn(Storage.prototype, 'setItem').mockImplementation(() => { throw new Error('quota') })
    expect(() => reportClientEvent('pwa', 'applied')).not.toThrow()
    vi.restoreAllMocks()
  })

  it('入队时不发请求', () => {
    const fetchMock = vi.fn()
    vi.stubGlobal('fetch', fetchMock)
    reportClientEvent('pwa', 'applied')
    expect(fetchMock).not.toHaveBeenCalled()
  })

  describe('发送', () => {
    it('启动几秒后发一次，成功清队列，带 build / browser / platform', async () => {
      const fetchMock = vi.fn(async () => new Response(null, { status: 204 }))
      vi.stubGlobal('fetch', fetchMock)
      reportClientEvent('js-error', 'TypeError')
      reportClientEvent('js-error', 'TypeError')
      startClientEvents()
      expect(fetchMock).not.toHaveBeenCalled()
      await vi.advanceTimersByTimeAsync(6_000)
      expect(fetchMock).toHaveBeenCalledTimes(1)
      const [url, init] = fetchMock.mock.calls[0] as unknown as [string, RequestInit]
      expect(url).toBe('/api/telemetry/client-events')
      expect(init.credentials).toBe('include')
      const body = JSON.parse(init.body as string)
      expect(body.events).toEqual([{ code: 'js-error:TypeError', count: 2 }])
      expect(typeof body.build).toBe('string')
      expect(typeof body.browser).toBe('string')
      expect(typeof body.platform).toBe('string')
      expect(queue()).toEqual({})
    })

    it('失败（网络不通、401、500）保留，下一轮再发；发的过程中新攒的不丢', async () => {
      let status = 401
      let during: (() => void) | null = null
      const fetchMock = vi.fn(async () => {
        during?.()
        if (status === 0) throw new TypeError('Failed to fetch')
        return new Response(null, { status })
      })
      vi.stubGlobal('fetch', fetchMock)
      reportClientEvent('pwa', 'applied')
      startClientEvents()
      await vi.advanceTimersByTimeAsync(6_000)
      expect(queue()).toEqual({ 'pwa:applied': 1 })
      status = 0
      await vi.advanceTimersByTimeAsync(SEND_INTERVAL_MS)
      expect(queue()).toEqual({ 'pwa:applied': 1 })
      status = 500
      await vi.advanceTimersByTimeAsync(SEND_INTERVAL_MS)
      expect(queue()).toEqual({ 'pwa:applied': 1 })
      status = 204
      during = () => { reportClientEvent('pwa', 'applied'); reportClientEvent('pwa', 'stale-busy') }
      await vi.advanceTimersByTimeAsync(SEND_INTERVAL_MS)
      expect(queue()).toEqual({ 'pwa:applied': 1, 'pwa:stale-busy': 1 })
      expect(fetchMock).toHaveBeenCalledTimes(4)
    })

    it('服务器说格式不对（400）就丢掉，免得一直发', async () => {
      vi.stubGlobal('fetch', vi.fn(async () => new Response(null, { status: 400 })))
      reportClientEvent('pwa', 'applied')
      startClientEvents()
      await vi.advanceTimersByTimeAsync(6_000)
      expect(queue()).toEqual({})
    })

    it('队列空的时候不发请求', async () => {
      const fetchMock = vi.fn()
      vi.stubGlobal('fetch', fetchMock)
      startClientEvents()
      await vi.advanceTimersByTimeAsync(SEND_INTERVAL_MS * 2)
      expect(fetchMock).not.toHaveBeenCalled()
    })

    it('pagehide 用 sendBeacon 再发一次，发出去就清；sendBeacon 失败留着', () => {
      const beacon = vi.fn(() => true)
      vi.stubGlobal('navigator', { ...navigator, sendBeacon: beacon })
      reportClientEvent('pwa', 'applied')
      startClientEvents()
      window.dispatchEvent(new Event('pagehide'))
      expect(beacon).toHaveBeenCalledTimes(1)
      const [url, blob] = beacon.mock.calls[0] as unknown as [string, Blob]
      expect(url).toBe('/api/telemetry/client-events')
      expect(blob.type).toBe('application/json')
      expect(queue()).toEqual({})

      beacon.mockImplementation(() => false)
      reportClientEvent('pwa', 'stale-busy')
      window.dispatchEvent(new Event('pagehide'))
      expect(queue()).toEqual({ 'pwa:stale-busy': 1 })
    })

    it('fetch 同步抛错也不抛出来', async () => {
      vi.stubGlobal('fetch', () => { throw new Error('boom') })
      reportClientEvent('pwa', 'applied')
      startClientEvents()
      await expect(vi.advanceTimersByTimeAsync(6_000)).resolves.not.toThrow()
      expect(queue()).toEqual({ 'pwa:applied': 1 })
    })
  })
})
