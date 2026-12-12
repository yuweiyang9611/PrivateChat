// 刷新 / 跳走原因：旧页面 pending 15 秒过期；新页面 previous 只读一次；坏数据当不知道
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { markNavigation, pendingNavigation, previousNavigation, resetNavigationForTest } from './navigationReason'

beforeEach(() => {
  vi.useFakeTimers()
  vi.setSystemTime(1_000_000)
  sessionStorage.clear()
  resetNavigationForTest()
})

afterEach(() => {
  vi.useRealTimers()
})

describe('pendingNavigation', () => {
  it('没标过是 null；标了就是那个原因；15 秒后（没真的走）不再算数', () => {
    expect(pendingNavigation()).toBeNull()
    markNavigation('reauth')
    expect(pendingNavigation()).toBe('reauth')
    vi.advanceTimersByTime(14_999)
    expect(pendingNavigation()).toBe('reauth')
    vi.advanceTimersByTime(2)
    expect(pendingNavigation()).toBeNull()
  })

  it('再标一次以后一次为准', () => {
    markNavigation('update')
    markNavigation('stale-chunk')
    expect(pendingNavigation()).toBe('stale-chunk')
  })
})

describe('previousNavigation', () => {
  it('新页面读到上一个页面留下的原因，并且只读一次（之后再调同一个结果，存的清掉）', () => {
    markNavigation('update')
    resetNavigationForTest() // 新页面：模块状态没了
    expect(previousNavigation()).toBe('update')
    expect(sessionStorage.getItem('pc.navReason')).toBeNull()
    expect(previousNavigation()).toBe('update')
  })

  it('没有记号（用户自己刷新、新开的页面）是 null', () => {
    expect(previousNavigation()).toBeNull()
  })

  it('过了 2 分钟还没回来：不认', () => {
    markNavigation('reauth')
    resetNavigationForTest()
    vi.advanceTimersByTime(120_001)
    expect(previousNavigation()).toBeNull()
  })

  it.each([
    ['不是 JSON', 'not json'],
    ['不认识的原因', JSON.stringify({ reason: 'whatever', at: 1_000_000 })],
    ['时间不是数字', JSON.stringify({ reason: 'update', at: 'x' })],
    ['空对象', '{}'],
    ['null', 'null'],
  ])('坏数据当不知道：%s', (_name, raw) => {
    sessionStorage.setItem('pc.navReason', raw)
    expect(previousNavigation()).toBeNull()
    expect(sessionStorage.getItem('pc.navReason')).toBeNull()
  })

  it('sessionStorage 用不了：标记不抛错，新页面当不知道', () => {
    const set = vi.spyOn(Storage.prototype, 'setItem').mockImplementation(() => { throw new Error('denied') })
    const get = vi.spyOn(Storage.prototype, 'getItem').mockImplementation(() => { throw new Error('denied') })
    try {
      expect(() => markNavigation('update')).not.toThrow()
      expect(pendingNavigation()).toBe('update')
      resetNavigationForTest()
      expect(previousNavigation()).toBeNull()
    } finally {
      set.mockRestore()
      get.mockRestore()
    }
  })
})
