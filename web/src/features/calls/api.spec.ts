import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { callsApi } from './api'

describe('callsApi.leave', () => {
  const post = vi.fn<typeof fetch>()
  const request = ['/api/calls/call-1/leave?participantId=p%2B1', { method: 'POST', credentials: 'include', keepalive: true }]

  beforeEach(() => {
    vi.useFakeTimers()
    vi.stubGlobal('fetch', post.mockReset())
  })

  afterEach(() => {
    vi.unstubAllGlobals()
    vi.useRealTimers()
  })

  it.each([[500, 204], [503, 500]])('首次返回 %i，短暂等待后重试一次，返回 %i 时结束', async (first, second) => {
    post.mockResolvedValueOnce(new Response(null, { status: first }))
      .mockResolvedValueOnce(new Response(null, { status: second }))

    const leaving = callsApi.leave('call-1', 'p+1')
    await vi.advanceTimersByTimeAsync(0)
    expect(post.mock.calls).toEqual([request])
    await vi.runAllTimersAsync()
    await expect(leaving).resolves.toBeUndefined()
    expect(post.mock.calls).toEqual([request, request])
  })

  it.each([204, 404])('首次返回 %i 时只发一次', async (status) => {
    post.mockResolvedValueOnce(new Response(null, { status }))
    const leaving = callsApi.leave('call-1', 'p+1')
    await vi.runAllTimersAsync()
    await expect(leaving).resolves.toBeUndefined()
    expect(post.mock.calls).toEqual([request])
  })

  it('网络错误时正常结束，只发一次', async () => {
    post.mockRejectedValueOnce(new TypeError('network'))
    const leaving = callsApi.leave('call-1', 'p+1')
    await vi.runAllTimersAsync()
    await expect(leaving).resolves.toBeUndefined()
    expect(post.mock.calls).toEqual([request])
  })
})
