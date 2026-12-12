import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { copyCallDiagnostics, fetchCallDiagnostics } from './telemetryApi'

describe('通话诊断数据', () => {
  const get = vi.fn<typeof fetch>()
  const writeText = vi.fn<(text: string) => Promise<void>>()
  const original = Object.getOwnPropertyDescriptor(navigator, 'clipboard')
  const body = { generatedAt: '2026-12-12T00:00:00Z', calls: [{ id: 'c1', devices: [] }, { id: 'c2', devices: [] }] }

  beforeEach(() => {
    vi.stubGlobal('fetch', get.mockReset())
    Object.defineProperty(navigator, 'clipboard', { configurable: true, value: { writeText: writeText.mockReset().mockResolvedValue(undefined) } })
  })

  afterEach(() => {
    vi.unstubAllGlobals()
    if (original) Object.defineProperty(navigator, 'clipboard', original)
    else Reflect.deleteProperty(navigator, 'clipboard')
  })

  it('取最近 20 通，带 Cookie、不跟随重定向，原样整理成 JSON 文本', async () => {
    get.mockResolvedValue(new Response(JSON.stringify(body), { status: 200 }))
    const { text, count } = await fetchCallDiagnostics()
    expect(get.mock.calls[0]![0]).toBe('/api/telemetry/calls?limit=20')
    expect(get.mock.calls[0]![1]).toMatchObject({ credentials: 'include', redirect: 'manual' })
    expect(count).toBe(2)
    expect(JSON.parse(text)).toEqual(body)
  })

  it('复制进剪贴板，返回通话数', async () => {
    get.mockResolvedValue(new Response(JSON.stringify(body), { status: 200 }))
    await expect(copyCallDiagnostics()).resolves.toBe(2)
    expect(JSON.parse(writeText.mock.calls[0]![0])).toEqual(body)
  })

  it.each([403, 401, 500])('服务器返回 %i 时抛错，不碰剪贴板', async (status) => {
    get.mockResolvedValue(new Response('{}', { status }))
    await expect(copyCallDiagnostics()).rejects.toThrow()
    expect(writeText).not.toHaveBeenCalled()
  })

  it('网络不通、没有剪贴板时都抛错', async () => {
    get.mockRejectedValueOnce(new TypeError('network'))
    await expect(copyCallDiagnostics()).rejects.toThrow()
    get.mockResolvedValue(new Response(JSON.stringify(body), { status: 200 }))
    Object.defineProperty(navigator, 'clipboard', { configurable: true, value: undefined })
    await expect(copyCallDiagnostics()).rejects.toThrow()
  })
})
