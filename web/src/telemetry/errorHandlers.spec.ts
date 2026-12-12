import { beforeEach, describe, expect, it, vi } from 'vitest'

const report = vi.hoisted(() => vi.fn())
vi.mock('./clientEvents', () => ({ reportClientEvent: report }))
vi.mock('@/pwa/staleChunk', () => ({
  isChunkLoadError: (e: unknown) => e instanceof Error && /dynamically imported module/.test(e.message),
}))

import { errorName, firstOwnFrame, installErrorHandlers, jsErrorDetail } from './errorHandlers'

describe('firstOwnFrame', () => {
  it('V8（Chrome / Edge）', () => {
    const stack = `TypeError: x is undefined
    at foo (https://chat.example.test/assets/index-Ab3_x.js:12:345)
    at https://chat.example.test/assets/vendor-1.js:1:2`
    expect(firstOwnFrame(stack)).toBe('index-Ab3_x.js:12:345')
  })
  it('V8 匿名帧、带查询串', () => {
    expect(firstOwnFrame('Error\n    at https://h.test/assets/a-1.js?v=3:7:9')).toBe('a-1.js:7:9')
  })
  it('Firefox / Safari', () => {
    expect(firstOwnFrame('foo@https://h.test/assets/main-Qw.js:10:20\nbar@https://h.test/assets/main-Qw.js:1:1')).toBe('main-Qw.js:10:20')
    expect(firstOwnFrame('foo@https://h.test/assets/main-Qw.js:10:20')).toBe('main-Qw.js:10:20')
  })
  it('跳过不是我们自己的帧（扩展、第三方），取后面第一个自己的', () => {
    const stack = `Error\n    at x (chrome-extension://abc/content.js:1:1)\n    at y (https://cdn.test/lib.js:2:2)\n    at z (https://h.test/assets/app-9.js:3:4)`
    expect(firstOwnFrame(stack)).toBe('app-9.js:3:4')
  })
  it('没有自己的帧 / 没有堆栈：null', () => {
    expect(firstOwnFrame('Error\n    at x (https://h.test/other/a.js:1:1)')).toBeNull()
    expect(firstOwnFrame(undefined)).toBeNull()
    expect(firstOwnFrame('')).toBeNull()
  })
  it('不是 js 或带路径的文件名不认', () => {
    expect(firstOwnFrame('x@https://h.test/assets/sub/a.js:1:1')).toBeNull()
    expect(firstOwnFrame('x@https://h.test/assets/a.css:1:1')).toBeNull()
  })
})

describe('errorName / jsErrorDetail', () => {
  it('类名；取不到用 Error', () => {
    expect(errorName(new TypeError('secret message'))).toBe('TypeError')
    class MyFailure extends Error {}
    const e = new MyFailure('x')
    e.name = 'MyFailure'
    expect(errorName(e)).toBe('MyFailure')
    expect(errorName('a string')).toBe('Error')
    expect(errorName(null)).toBe('Error')
    expect(errorName({ name: '!!' })).toBe('Error')
    expect(errorName(new DOMException('x', 'AbortError'))).toBe('AbortError')
  })
  it('detail 不带 message、不带地址、不带完整堆栈', () => {
    const err = new TypeError('用户 a@b.c 的内容')
    err.stack = 'TypeError: 用户 a@b.c 的内容\n    at f (https://chat.example.test/assets/index-1.js:5:6)\n    at g (https://chat.example.test/assets/index-1.js:7:8)'
    const detail = jsErrorDetail(err)
    expect(detail).toBe('TypeError@index-1.js:5:6')
    expect(detail).not.toMatch(/example|用户|a@b|:7:8/)
  })
  it('没有自己的帧只报类名', () => {
    const err = new RangeError('x')
    err.stack = 'RangeError: x\n    at f (https://h.test/elsewhere/a.js:1:1)'
    expect(jsErrorDetail(err)).toBe('RangeError')
  })
})

describe('installErrorHandlers', () => {
  beforeEach(() => report.mockClear())

  it('errorHandler 报上去并照原样 console.error', () => {
    const app = { config: {} as { errorHandler?: (e: unknown) => void } }
    installErrorHandlers(app as never)
    const spy = vi.spyOn(console, 'error').mockImplementation(() => {})
    const err = new TypeError('boom')
    app.config.errorHandler!(err)
    expect(report).toHaveBeenCalledWith('js-error', expect.stringMatching(/^TypeError/))
    expect(spy).toHaveBeenCalledWith(err)
    spy.mockRestore()
  })

  it('window error 和 unhandledrejection；旧分片加载失败不重复报', () => {
    installErrorHandlers({ config: {} } as never)
    window.dispatchEvent(new ErrorEvent('error', { error: new RangeError('x'), message: 'x' }))
    expect(report).toHaveBeenLastCalledWith('js-error', expect.stringMatching(/^RangeError/))
    const rejection = new Event('unhandledrejection') as Event & { reason?: unknown }
    rejection.reason = new DOMException('x', 'AbortError')
    window.dispatchEvent(rejection)
    expect(report).toHaveBeenLastCalledWith('unhandled-rejection', 'AbortError')

    report.mockClear()
    const chunk = new TypeError('Failed to fetch dynamically imported module: https://h.test/assets/x.js')
    window.dispatchEvent(new ErrorEvent('error', { error: chunk }))
    const r2 = new Event('unhandledrejection') as Event & { reason?: unknown }
    r2.reason = chunk
    window.dispatchEvent(r2)
    expect(report).not.toHaveBeenCalled()
  })
})
