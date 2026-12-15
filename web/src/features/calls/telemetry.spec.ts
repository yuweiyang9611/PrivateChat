import { describe, expect, it } from 'vitest'
import { MAX_REBUILD_EVENTS, MAX_REPORT_BYTES, createCallTelemetry, fitReport, leaveModeFor, serverLeftReason, sessionLossReason, type RebuildReason } from './telemetry'
import type { CallStatsInput } from './callStats'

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
  it('单侧修复区分接通和首包，回退之后不把新一轮的首包算进失败的修复', () => {
    const c = clock()
    const t = createCallTelemetry(c.now)
    t.reset()
    t.beginSubscriptionRepair('ice-disconnected', true)
    t.failureState('connected', 'disconnected')
    c.advance(400)
    t.mark('subConnectedMs')
    t.endSubscriptionRepair('ok')
    c.advance(150)
    expect(t.mark('firstAudioPacketMs')).toBe(true)
    expect(t.report().events[0]).toMatchObject({ repair: 'ok', readyMs: 400, firstAudioPacketMs: 550,
      pubState: 'connected', subState: 'disconnected', joinMs: null, publishMs: null })
    t.beginSubscriptionRepair('ice-failed', true)
    t.endSubscriptionRepair('fallback')
    t.begin('ice-failed', 'subscribe')
    t.mark('firstAudioPacketMs')
    expect(t.report().events[1]).toMatchObject({ outcome: 'failed', repair: 'fallback', firstAudioPacketMs: null })
    expect(t.report().events[2]?.repair).toBeUndefined()
  })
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
      pubConnectedMs: null, subConnectedMs: null, firstAudioPacketMs: null, firstVideoFrameMs: null,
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

  it('发布完成与媒体真正连通分开记，重试只使用成功那对连接，上一轮的时间不再改', () => {
    const c = clock()
    const t = createCallTelemetry(c.now)
    t.entering('dialog')
    t.reset()
    t.begin('ice-failed', 'publish')
    t.joined(50)
    t.mark('pubConnectedMs')
    t.remoteTrack()
    c.advance(500)
    t.joined(150)
    c.advance(500)
    t.end('ok')
    c.advance(100)
    t.mark('pubConnectedMs')
    c.advance(200)
    t.mark('subConnectedMs')
    expect(t.report().events[0]).toMatchObject({ firstRemoteMs: null, firstAudioPacketMs: null })
    c.advance(300)
    expect(t.mark('firstAudioPacketMs')).toBe(true)
    c.advance(300)
    expect(t.mark('firstAudioPacketMs')).toBe(false)
    expect(t.mark('firstVideoFrameMs')).toBe(true)
    expect(t.report().events[0]?.firstVideoFrameMs).toBe(1900)
    t.begin('ice-disconnected')
    t.mark('pubConnectedMs')
    expect(t.report().events[0]).toMatchObject({ readyMs: 1000, pubConnectedMs: 1100, subConnectedMs: 1300, firstAudioPacketMs: 1600 })
    expect(t.report().startup?.firstAudioPacketMs).toBeNull()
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
    t.count('micEnded')
    t.hidden(true)
    t.reset()
    expect(t.report()).toEqual({
      seconds: 0, rebuilds: 0, reasons: {}, events: [], pullRetries: 0, leave: null,
      env: null, startup: null, path: null, audio: null, video: null, screen: null,
      capture: { micEverHadEnergy: null, micSilentLongestMs: null, micEnded: 0, micRecovered: 0, micRecoverFailed: 0, camEnded: 0, camFailed: 0 },
      playback: { blocked: 0 },
      page: { hiddenSeconds: 0, hiddenCount: 0, frozenCount: 0, mutedWhileHiddenCount: 0, heartbeatFailed: 0, maxHeartbeatGapMs: 0 },
    })
  })

  it('第一次进入的分段：各步本身的耗时、从进入起的时刻，只记第一次；第一次重建开始后不再写', () => {
    const c = clock()
    const t = createCallTelemetry(c.now)
    t.entering('notification-answer')
    c.advance(300)
    t.stage('micMs', 300)
    t.stage('joinMs', 120)
    t.reset()
    t.stage('publishMs', 410)
    c.advance(700)
    t.mark('pubConnectedMs')
    c.advance(100)
    t.mark('subConnectedMs')
    t.mark('firstRemoteTrackMs')
    expect(t.hasFirstAudioPacket()).toBe(false)
    c.advance(200)
    t.mark('firstAudioPacketMs')
    // 只记第一次
    c.advance(5000)
    t.mark('firstAudioPacketMs')
    expect(t.hasFirstAudioPacket()).toBe(true)
    // 重建开始：之后的事都记在重建事件上
    t.begin('ice-failed', 'publish')
    t.mark('firstAudioPlayingMs')
    t.mark('ringMs')
    expect(t.report().startup).toEqual({
      entry: 'notification-answer', micMs: 300, joinMs: 120, publishMs: 410, pubConnectedMs: 1000, subConnectedMs: 1100,
      firstRemoteTrackMs: 1100, firstAudioPacketMs: 1300, firstVideoFrameMs: null, firstAudioPlayingMs: null, ringMs: null,
    })
    expect(t.sinceEntered()).toBe(6300)
    // 下一通重新进入：从头来
    t.entering(null)
    expect(t.report().startup).toMatchObject({ entry: null, micMs: null })
  })

  it('后台时长和次数：还在后台时算到现在；计数和心跳最大间隔', () => {
    const c = clock()
    const t = createCallTelemetry(c.now)
    t.reset()
    t.hidden(true)
    c.advance(4000)
    t.hidden(true)
    c.advance(1000)
    t.hidden(false)
    t.hidden(false)
    t.hidden(true)
    c.advance(2600)
    t.count('frozenCount')
    t.count('heartbeatFailed')
    t.count('heartbeatFailed')
    t.count('blocked')
    t.count('camFailed')
    t.heartbeatGap(10_020)
    t.heartbeatGap(41_500)
    t.heartbeatGap(9_990)
    const r = t.report()
    expect(r.page).toEqual({ hiddenSeconds: 8, hiddenCount: 2, frozenCount: 1, mutedWhileHiddenCount: 0, heartbeatFailed: 2, maxHeartbeatGapMs: 41_500 })
    expect(r.playback).toEqual({ blocked: 1 })
    expect(r.capture).toMatchObject({ camFailed: 1, micEnded: 0 })
  })

  it('新的离开方式：update / stale-chunk / reauth', () => {
    const t = createCallTelemetry(clock().now)
    t.reset()
    for (const mode of ['update', 'stale-chunk', 'reauth'] as const) {
      t.left(mode)
      expect(t.report().leave).toBe(mode)
    }
  })
})

describe('报告大小', () => {
  /** 往最坏里填：32 条重建都带满数字、音视频屏幕各项统计全有、两条线路都有 */
  function worstCase() {
    const c = clock()
    const t = createCallTelemetry(c.now)
    t.entering('notification-answer')
    for (const k of ['micMs', 'joinMs', 'publishMs'] as const) t.stage(k, 123_456)
    t.reset()
    t.setEnv({ browser: 'Samsung Internet 999'.padEnd(60, 'x'), platform: `${'Android'.padEnd(40, 'y')}（手机）`, build: '202612122359', standalone: true })
    for (const k of ['pubConnectedMs', 'subConnectedMs', 'firstRemoteTrackMs', 'firstAudioPacketMs', 'firstAudioPlayingMs', 'ringMs'] as const) {
      c.advance(123_456)
      t.mark(k)
    }
    const reasons: RebuildReason[] = ['ice-disconnected', 'transport-closed', 'subscribe-error', 'server-removed']
    for (let i = 0; i < 40; i++) {
      t.begin(reasons[i % reasons.length]!, 'subscribe')
      for (let j = 0; j < 9; j++) t.attempt()
      t.joined(123_456)
      t.published(123_456)
      for (let j = 0; j < 999; j++) t.pullRetry()
      c.advance(123_456)
      t.end('ok')
      c.advance(123_456)
      t.remoteTrack()
      t.mark('pubConnectedMs')
      t.mark('subConnectedMs')
      t.mark('firstAudioPacketMs')
      t.mark('firstVideoFrameMs')
    }
    const cand = (side: string, type: string): Record<string, unknown>[] => [
      { id: `${side}T`, type: 'transport', selectedCandidatePairId: `${side}P` },
      { id: `${side}P`, type: 'candidate-pair', localCandidateId: `${side}L`, currentRoundTripTime: Math.random() },
      { id: `${side}L`, type: 'local-candidate', candidateType: type, protocol: 'tcp', relayProtocol: 'tls' },
    ]
    // 每个数都带小数、各不相同：七个统计数都写满
    for (let i = 0; i < 200; i++) {
      const n = (k: number) => i * 1000.123 + k * Math.random()
      const sub = new Map<string, Record<string, unknown>>()
      const pub = new Map<string, Record<string, unknown>>()
      for (const s of [
        { id: 'a', type: 'inbound-rtp', kind: 'audio', mid: '0', packetsReceived: n(50), packetsLost: n(9), concealedSamples: n(9000), silentConcealedSamples: 0, totalSamplesReceived: n(96_000), jitterBufferDelay: n(5000), jitterBufferEmittedCount: n(96_000), concealmentEvents: n(99) },
        { id: 'v', type: 'inbound-rtp', kind: 'video', mid: '1', framesPerSecond: 29.97 * Math.random(), frameHeight: 1079.5 * Math.random(), freezeCount: n(9), totalFreezesDuration: n(99) },
        { id: 's', type: 'inbound-rtp', kind: 'video', mid: '2', framesPerSecond: 29.97 * Math.random(), frameHeight: 1079.5 * Math.random(), freezeCount: n(9), totalFreezesDuration: n(99),
          bytesReceived: i * 200000, packetsReceived: i * 200, packetsLost: i * 7, nackCount: i * 12, pliCount: i * 11, firCount: i, retransmittedPacketsReceived: i * 33 },
        ...cand('sub', 'relay'),
      ]) sub.set(String(s.id), s)
      for (const s of [
        { id: 'ov', type: 'outbound-rtp', kind: 'video', mid: '1', framesPerSecond: 29.97 * Math.random(), frameHeight: 1079.5 * Math.random(), qualityLimitationResolutionChanges: n(9), qualityLimitationDurations: { bandwidth: n(9), cpu: n(9) } },
        { id: 'os', type: 'outbound-rtp', kind: 'video', mid: '2', framesPerSecond: 29.97 * Math.random(), frameHeight: 1079.5 * Math.random(), qualityLimitationResolutionChanges: n(9), qualityLimitationDurations: { bandwidth: n(9), cpu: n(9) },
          bytesSent: i * 400000, retransmittedPacketsSent: i * 40 },
        ...cand('pub', 'relay'),
      ]) pub.set(String(s.id), s)
      const input: CallStatsInput = {
        at: i * 2000, session: 'A', pub, sub,
        pubKinds: new Map([['1', 'Video'], ['2', 'Screen']]), subKinds: new Map([['0', 'Audio'], ['1', 'Video'], ['2', 'Screen']]),
        disconnected: { publish: false, subscribe: i % 3 === 0 }, micActive: true, localCamOn: true, remoteCamOn: true,
      }
      t.stats.sample(input)
      t.stats.disconnectEnded({ connection: 'subscribe', recovered: i % 2 === 0, durationMs: 123_456 })
    }
    for (let i = 0; i < 999; i++) for (const k of ['micEnded', 'micRecovered', 'micRecoverFailed', 'camEnded', 'camFailed', 'blocked', 'frozenCount', 'mutedWhileHiddenCount', 'heartbeatFailed'] as const) t.count(k)
    t.heartbeatGap(1_234_567)
    t.left('stale-chunk')
    return t
  }

  it(`最坏情况下一份也不超过 ${MAX_REPORT_BYTES} 字节（UTF-8）`, () => {
    const r = worstCase().report()
    expect(r.audio?.lossPermille?.samples).toBeGreaterThan(0)
    expect(r.video?.sentFps).not.toBeNull()
    expect(r.screen?.fps).not.toBeNull()
    expect(new TextEncoder().encode(JSON.stringify(r)).length).toBeLessThanOrEqual(MAX_REPORT_BYTES)
    // 总数照旧
    expect(r.rebuilds).toBe(40)
  })

  it('超了从最早的重建事件扔起，别的块不动', () => {
    const r = worstCase().report()
    const before = r.events.map((e) => ({ ...e }))
    const fitted = fitReport({ ...r, events: [...r.events], env: { ...r.env!, browser: 'z'.repeat(3000) } })
    expect(new TextEncoder().encode(JSON.stringify(fitted)).length).toBeLessThanOrEqual(MAX_REPORT_BYTES)
    expect(fitted.events.length).toBeGreaterThan(0)
    expect(fitted.events.length).toBeLessThan(before.length)
    expect(fitted.events).toEqual(before.slice(before.length - fitted.events.length))
    expect(fitted.audio).toEqual(r.audio)
  })
})
