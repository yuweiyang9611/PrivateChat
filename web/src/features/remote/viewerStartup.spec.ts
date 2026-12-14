import { describe, expect, it } from 'vitest'
import { ViewerTelemetry } from './viewerTelemetry'
import { diagnosticNote, requestedSessionRoute, requestTimeInDocument } from './viewerStartup'

describe('控制端诊断说明脱敏', () => {
  it.each([
    'peer 2001:0DB8:1234:5678:abcd:0000:0000:0001', '12:34:56 peer fe80::42',
    'peer [::1]:443', 'peer fe80::1%12', 'peer 2001:db8::1', 'peer 2001:db8::',
    'peer ::ffff:192.0.2.12', 'peer ::ffff:c000:020c', 'peer ::',
    'CANDIDATE:123 UDP', 'SDP A=sendrecv', 'open C:secret', 'open z:秘密',
    'open record.日志', 'open record.данные', 'ICE/DTLS /home/someone/secret',
  ])('整条隐藏 %s', note => {
    expect(diagnosticNote(note)).toBe('<已脱敏>')
  })

  it.each([
    'ICE/DTLS 握手超时', 'DISPLAY1 DuplicateOutput1', 'HRESULT: 0x80070005',
    '12:34:56 时耗 1.5 ms', '2026-12-02T12:34:56.123Z', 'Agent 0.8.7', 'Foo::Bar', 'A::Widget',
  ])('保留 %s', note => {
    expect(diagnosticNote(note)).toBe(note)
  })
})

describe('控制端起播计时', () => {
  it('从点击和首次连接计时，失败重试的时间计入总等待，实际画出首帧才算成功', () => {
    const t = new ViewerTelemetry().startup
    t.requested(0)
    t.connecting(320)
    t.fastRequested(500)
    t.finish(8500, 'failed')
    t.connecting(8600)
    t.fastRequested(8800)
    t.pulling(9500)
    expect(t.snapshot(9600)).toMatchObject({ firstFrameLine: null, connectToFirstFrameMs: null, requestToFirstFrameMs: null })
    t.painted(9900, 'realtime')
    t.painted(9950, 'realtime')
    t.painted(10_000, 'relay')
    expect(t.snapshot(10_000)).toEqual({ firstFrameLine: 'realtime', requestToFirstFrameMs: 9900, connectToFirstFrameMs: 9580,
      attempts: [
        { attempt: 1, outcome: 'failed', totalMs: 8000, publisherWaitMs: 8000, pullToFirstFrameMs: null },
        { attempt: 2, outcome: 'firstFrame', totalMs: 1100, publisherWaitMs: 700, pullToFirstFrameMs: 400 },
      ] })
  })

  it('结束或换线路时区分取消和失败；被控端自行重新发布时不虚构等它发布的耗时', () => {
    const t = new ViewerTelemetry().startup
    t.connecting(0)
    t.fastRequested(5)
    t.pulling(50)
    t.finish(75, 'cancelled')
    t.painted(99, 'relay')
    t.pulling(100)
    t.finish(150, 'failed')
    expect(t.snapshot(160)).toEqual({ firstFrameLine: 'relay', requestToFirstFrameMs: null, connectToFirstFrameMs: 99,
      attempts: [
        { attempt: 1, outcome: 'cancelled', totalMs: 70, publisherWaitMs: 45, pullToFirstFrameMs: 25 },
        { attempt: 2, outcome: 'failed', totalMs: 50, publisherWaitMs: null, pullToFirstFrameMs: 50 },
      ] })
  })

  it('页面刷新保留已完成时长，在旧文档里未结束的尝试以已观测的时长取消', () => {
    const t = new ViewerTelemetry()
    t.startup.requested(40_000)
    t.startup.connecting(40_200)
    t.startup.painted(40_320, 'relay')
    t.startup.fastRequested(41_000)
    t.startup.pulling(41_400)
    const saved = t.save(41_500)
    expect(saved.startup?.attempts[0]).toMatchObject({ outcome: 'pending', totalMs: 500 })
    const restored = ViewerTelemetry.restore(JSON.parse(JSON.stringify(saved)))!
    restored.startup.connecting(3)
    restored.startup.fastRequested(5)
    restored.startup.pulling(30)
    restored.startup.painted(50, 'realtime')
    expect(restored.startup.snapshot(50)).toEqual({ firstFrameLine: 'relay', requestToFirstFrameMs: 320, connectToFirstFrameMs: 120,
      attempts: [
        { attempt: 1, outcome: 'cancelled', totalMs: 500, publisherWaitMs: 400, pullToFirstFrameMs: 100 },
        { attempt: 2, outcome: 'firstFrame', totalMs: 45, publisherWaitMs: 25, pullToFirstFrameMs: 20 },
      ] })
  })

  it('只有发起导航的文档和会话能取一次点击时刻，历史记录里的旧点击、未来时刻不能冒充新请求', () => {
    const { timeOrigin } = performance
    const { state } = requestedSessionRoute('demo', 40_000)
    expect(requestTimeInDocument(state, 'demo', timeOrigin + 1, 41_000)).toBeNull()
    expect(requestTimeInDocument(state, 'other', timeOrigin, 41_000)).toBeNull()
    expect(requestTimeInDocument(null, 'demo', timeOrigin, 41_000)).toBeNull()
    expect(requestTimeInDocument(state, 'demo', timeOrigin, 41_000)).toBe(40_000)
    expect(requestTimeInDocument(state, 'demo', timeOrigin, 41_001)).toBeNull()
    expect(requestTimeInDocument(requestedSessionRoute('old', 0).state, 'old', timeOrigin, 48 * 60_000)).toBeNull()
    expect(requestTimeInDocument(requestedSessionRoute('future', 100).state, 'future', timeOrigin, 99)).toBeNull()
  })

  it('首帧前被接手，回来后不把中间的空档算进最初的点击和连接耗时', () => {
    const t = new ViewerTelemetry()
    t.startup.requested(0)
    t.startup.connecting(100)
    t.startup.fastRequested(200)
    t.stop(300)
    const back = 48 * 60_000
    t.startup.connecting(back)
    t.startup.painted(back + 50, 'relay')
    expect(t.startup.snapshot(back + 50)).toMatchObject({
      firstFrameLine: 'relay', requestToFirstFrameMs: null, connectToFirstFrameMs: null,
      attempts: [{ attempt: 1, outcome: 'cancelled', totalMs: 100 }],
    })
  })

  it('候选统计晚于首帧时仍归原尝试，刷新和失败只保留安全摘要', () => {
    const t = new ViewerTelemetry()
    const first = t.startup.pulling(100)
    t.startup.details(first, { gatherMs: 21 })
    t.startup.painted(150, 'realtime')
    t.startup.pulling(200)
    t.startup.details(first, { localCandidateType: 'relay', remoteCandidateType: 'host' })
    t.startup.finish(240, 'failed', 'error C:\\Users\\Jane Doe\\record.txt')
    const attempts = ViewerTelemetry.restore(t.save(240))!.startup.snapshot(0)!.attempts
    expect(attempts[0]).toMatchObject({ outcome: 'firstFrame', gatherMs: 21, localCandidateType: 'relay', remoteCandidateType: 'host' })
    expect(attempts[1]).toMatchObject({ outcome: 'failed', failureReason: '<已脱敏>' })
    expect(attempts[1]?.localCandidateType).toBeUndefined()
  })

  it('只留最近八次，刷新后序号仍然接续', () => {
    const t = new ViewerTelemetry()
    for (let i = 0; i < 10; i++) t.startup.fastRequested(i * 100)
    const a = t.startup.snapshot(950)!.attempts
    expect(a.map(row => row.attempt)).toEqual([3, 4, 5, 6, 7, 8, 9, 10])
    const restored = ViewerTelemetry.restore(t.save(950))!
    restored.startup.fastRequested(1)
    expect(restored.startup.snapshot(5)!.attempts.map(row => row.attempt)).toEqual([4, 5, 6, 7, 8, 9, 10, 11])
  })

  it('在第一帧前刷新，仍可记录最终线路，但不会用新页面的连接冒充第一次连接', () => {
    const t = new ViewerTelemetry()
    t.startup.requested(10_000)
    t.startup.connecting(11_000)
    const restored = ViewerTelemetry.restore(t.save(12_000))!
    restored.startup.connecting(50)
    restored.startup.painted(90, 'relay')
    expect(restored.startup.snapshot(100)).toMatchObject({
      firstFrameLine: 'relay', requestToFirstFrameMs: null, connectToFirstFrameMs: null,
    })
  })

  it('出第一帧之前的经过按尝试序号记下：只收非负整数，第一帧之后才取回的统计也填回那一次，刷新后还在', () => {
    const t = new ViewerTelemetry()
    const attempt = t.startup.pulling(0)
    t.startup.details(attempt, { answerMs: 1200, iceMs: 3100 })
    t.startup.details(attempt, { connectedMs: 4800, firstPacketMs: 5250, packets: 40, packetsLost: -1, bytes: 46_000, nacks: 12.5, plis: 2, rttMs: 240 })
    t.startup.painted(11_900, 'realtime')
    t.startup.details(attempt, { packets: 96, framesDecoded: 1 })
    const expected = { attempt: 1, outcome: 'firstFrame', answerMs: 1200, iceMs: 3100, connectedMs: 4800, firstPacketMs: 5250,
      packets: 96, bytes: 46_000, plis: 2, framesDecoded: 1, rttMs: 240 }
    const row = t.startup.snapshot(12_000)!.attempts[0]!
    expect(row).toMatchObject(expected)
    expect(row.packetsLost).toBeUndefined()
    expect(row.nacks).toBeUndefined()
    const restored = ViewerTelemetry.restore(JSON.parse(JSON.stringify(t.save(12_000))))!
    expect(restored.startup.snapshot(1)!.attempts[0]).toMatchObject(expected)
  })
})
