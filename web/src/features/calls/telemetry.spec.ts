import { describe, expect, it } from 'vitest'
import { MAX_REBUILD_EVENTS, createCallTelemetry, leaveModeFor, serverLeftReason, sessionLossReason } from './telemetry'

function clock(start = 1_000_000) {
  let t = start
  return { now: () => t, advance: (ms: number) => { t += ms } }
}

describe('原因代码', () => {
  it('连接层的原因换成固定代码，没见过的归到 session-other', () => {
    expect(['ice-failed', 'ice-disconnected', 'transport-closed', 'publish', 'subscribe', 'whatever'].map(sessionLossReason))
      .toEqual(['ice-failed', 'ice-disconnected', 'transport-closed', 'publish-error', 'subscribe-error', 'session-other'])
  })

  it('服务器广播的离开原因', () => {
    expect(serverLeftReason('timeout')).toBe('server-timeout')
    expect(serverLeftReason('left')).toBe('server-left')
  })

  it('收场提示 → 离开方式', () => {
    expect([undefined, 'calls.replaced', 'calls.lost', 'calls.ended', 'calls.declinedByPeer', 'calls.noAnswer'].map(leaveModeFor))
      .toEqual(['hangup', 'replaced', 'lost', 'ended', 'ended', 'ended'])
  })
})

describe('createCallTelemetry', () => {
  it('一次重建：加入后第几秒、各阶段耗时、对方媒体到达的时间', () => {
    const c = clock()
    const t = createCallTelemetry(c.now)
    t.reset()
    c.advance(65_400)
    t.begin('ice-disconnected', 'subscribe')
    c.advance(1500)
    t.attempt()
    t.joined(220)
    t.published(480)
    c.advance(800)
    t.pullRetry()
    t.end('ok')
    expect(t.report().events[0]).toEqual({
      reason: 'ice-disconnected', connection: 'subscribe', atSec: 65, outcome: 'ok', attempts: 1,
      joinMs: 220, publishMs: 480, readyMs: 2300, firstRemoteMs: null, pullRetries: 1,
    })
    c.advance(700)
    t.pullRetry()
    c.advance(300)
    expect(t.remoteTrack()).toBe(true)
    // 只记第一条
    expect(t.remoteTrack()).toBe(false)
    expect(t.report()).toMatchObject({ seconds: 69, rebuilds: 1, pullRetries: 2, reasons: { 'ice-disconnected': 1 }, leave: null })
    expect(t.report().events[0]).toMatchObject({ firstRemoteMs: 3300, pullRetries: 2 })
  })

  it('对方的媒体在重新发布完成之前就到了：记在这次重建上，不额外要求上报', () => {
    const c = clock()
    const t = createCallTelemetry(c.now)
    t.reset()
    t.begin('background')
    c.advance(400)
    expect(t.remoteTrack()).toBe(false)
    t.end('ok')
    expect(t.report().events[0]).toMatchObject({ reason: 'background', connection: null, firstRemoteMs: 400 })
    expect(t.remoteTrack()).toBe(false)
  })

  it('失败、结束的重建不再等对方媒体；收场时进行中的记成 aborted', () => {
    const t = createCallTelemetry(clock().now)
    t.reset()
    t.begin('ice-failed', 'publish')
    t.end('ended')
    expect(t.remoteTrack()).toBe(false)
    t.begin('server-removed')
    t.abortPending()
    t.abortPending()
    expect(t.report().events.map((e) => e.outcome)).toEqual(['ended', 'aborted'])
    expect(t.remoteTrack()).toBe(false)
  })

  it(`最多留最近 ${MAX_REBUILD_EVENTS} 条，总数和各原因的次数照记`, () => {
    const t = createCallTelemetry(clock().now)
    t.reset()
    for (let i = 0; i < 40; i++) {
      t.begin(i % 2 ? 'ice-failed' : 'server-timeout')
      t.end('ok')
    }
    const r = t.report()
    expect(r.events).toHaveLength(MAX_REBUILD_EVENTS)
    expect(r.rebuilds).toBe(40)
    expect(r.reasons).toEqual({ 'server-timeout': 20, 'ice-failed': 20 })
  })

  it('reset 从头记；report 是副本，改它不影响内部', () => {
    const t = createCallTelemetry(clock().now)
    t.reset()
    t.begin('ice-failed')
    t.left('unload')
    const r = t.report()
    r.events[0]!.reason = 'background'
    r.reasons['ice-failed'] = 99
    expect(t.report().events[0]!.reason).toBe('ice-failed')
    expect(t.report().reasons).toEqual({ 'ice-failed': 1 })
    t.reset()
    expect(t.report()).toEqual({ seconds: 0, rebuilds: 0, reasons: {}, events: [], pullRetries: 0, leave: null })
  })
})
