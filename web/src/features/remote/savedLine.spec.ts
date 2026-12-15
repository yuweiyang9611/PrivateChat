import { beforeEach, describe, expect, it, vi } from 'vitest'
import { DEVICE_LINES_KEY, LEGACY_LINE_KEY, loadSavedLine, saveLine } from './savedLine'

describe('savedLine：按目标 deviceId 记忆线路偏好，旧全局键只读兜底', () => {
  beforeEach(() => {
    localStorage.clear()
  })

  it('未存过时默认快速线路；按设备分别记住标准或快速，互不干扰', () => {
    expect(loadSavedLine('dev-a')).toBe('realtime')
    expect(loadSavedLine('dev-b')).toBe('realtime')

    expect(saveLine('dev-a', 'relay')).toBe(true)
    expect(loadSavedLine('dev-a')).toBe('relay')
    expect(loadSavedLine('dev-b')).toBe('realtime')
    expect(localStorage.getItem(LEGACY_LINE_KEY)).toBeNull()

    expect(saveLine('dev-b', 'realtime')).toBe(true)
    expect(loadSavedLine('dev-a')).toBe('relay')
    expect(loadSavedLine('dev-b')).toBe('realtime')
  })

  it('旧全局 remote.transport 仅作为只读兜底，单设备覆盖为快速后不影响其它未配置设备', () => {
    localStorage.setItem(LEGACY_LINE_KEY, 'relay')
    expect(loadSavedLine('dev-a')).toBe('relay')
    expect(loadSavedLine('dev-b')).toBe('relay')

    // 把 dev-a 手动改回快速线路：只写 per-device 映射，不改旧全局键
    expect(saveLine('dev-a', 'realtime')).toBe(true)
    expect(localStorage.getItem(LEGACY_LINE_KEY)).toBe('relay')
    expect(loadSavedLine('dev-a')).toBe('realtime')
    expect(loadSavedLine('dev-b')).toBe('relay')
  })

  it('忽略空 deviceId、非法值、损坏 JSON 及原型键名，不污染旧全局键', () => {
    localStorage.setItem(LEGACY_LINE_KEY, 'relay')
    expect(saveLine('', 'realtime')).toBe(false)
    expect(saveLine('   ', 'realtime')).toBe(false)
    expect(saveLine(null, 'realtime')).toBe(false)
    expect(localStorage.getItem(DEVICE_LINES_KEY)).toBeNull()

    localStorage.setItem(DEVICE_LINES_KEY, '{broken')
    expect(loadSavedLine('dev-a')).toBe('relay')

    localStorage.setItem(DEVICE_LINES_KEY, JSON.stringify({ 'dev-a': 'bogus' }))
    expect(loadSavedLine('dev-a')).toBe('relay')

    expect(loadSavedLine('constructor')).toBe('relay')
    expect(saveLine('__proto__', 'realtime')).toBe(true)
    expect(loadSavedLine('__proto__')).toBe('realtime')
    expect(loadSavedLine('dev-b')).toBe('relay')
  })

  it('localStorage 不可用时安全回退且不抛错', () => {
    const getSpy = vi.spyOn(Storage.prototype, 'getItem').mockImplementation(() => { throw new Error('blocked') })
    const setSpy = vi.spyOn(Storage.prototype, 'setItem').mockImplementation(() => { throw new Error('blocked') })
    try {
      expect(loadSavedLine('dev-a')).toBe('realtime')
      expect(saveLine('dev-a', 'relay')).toBe(false)
    } finally {
      getSpy.mockRestore()
      setSpy.mockRestore()
    }
  })
})
