import { describe, expect, it } from 'vitest'
import { createCallStats, type CallStatsInput } from './callStats'
import type { TrackKind } from './rtc/RealtimeSession'

type S = Record<string, unknown>

/** 一份假的 getStats 结果：按 id 放进 Map（RTCStatsReport 就是一个 maplike） */
function report(...stats: S[]): Map<string, S> {
  return new Map(stats.map((s) => [s.id as string, s]))
}

const voiceIn = (v: S = {}): S => ({
  id: 'IT-voice', type: 'inbound-rtp', kind: 'audio', mid: '0',
  packetsReceived: 0, packetsLost: 0, concealedSamples: 0, silentConcealedSamples: 0, totalSamplesReceived: 0,
  jitterBufferDelay: 0, jitterBufferEmittedCount: 0, concealmentEvents: 0, ...v,
})

const SUB_KINDS = new Map<string, TrackKind>([['0', 'Audio'], ['1', 'Video'], ['2', 'Screen'], ['3', 'ScreenAudio']])
const PUB_KINDS = new Map<string, TrackKind>([['0', 'Audio'], ['1', 'Video'], ['2', 'Screen']])

function input(at: number, extra: Partial<CallStatsInput> = {}): CallStatsInput {
  return {
    at, session: 'A', pub: null, sub: null, pubKinds: PUB_KINDS, subKinds: SUB_KINDS,
    disconnected: { publish: false, subscribe: false }, micActive: true, localCamOn: true, remoteCamOn: true,
    ...extra,
  }
}

it('重建后首帧以实际解码为准，只收到视频包不算，摄像头和共享都能触发', () => {
  const c = createCallStats()
  const video = (mid: string, framesDecoded?: number) => report({
    id: 'in', type: 'inbound-rtp', kind: 'video', mid, packetsReceived: 10, framesDecoded,
  })
  expect(c.sample(input(0, { sub: video('1') })).videoDecoded).toBe(false)
  expect(c.sample(input(1000, { sub: video('1', 2), remoteCamOn: true })).videoDecoded).toBe(true)
  expect(c.sample(input(2000, { session: 'new', sub: video('2', 0) })).videoDecoded).toBe(false)
  expect(c.sample(input(3000, { session: 'new', sub: video('2', 1), remoteCamOn: false })).videoDecoded).toBe(true)
})

it('屏幕持续丢包才建议降档，静止、换代和短时波动不会误报，持续异常时限频', () => {
  const c = createCallStats()
  const sample = (n: number, gen: number, active = true) => c.sample(input(n * 2000, {
    subGeneration: gen,
    sub: report({ id: 'share', type: 'inbound-rtp', kind: 'video', mid: '2',
      packetsReceived: active ? n * 90 : 0, packetsLost: n * 10, freezeCount: n }),
  })).screenStruggling
  for (let n = 0; n <= 9; n++) expect(sample(n, 0, false)).toBeUndefined()
  for (let n = 10; n <= 14; n++) expect(sample(n, 1)).toBeUndefined()
  for (let n = 15; n <= 22; n++) expect(sample(n, 2)).toBeUndefined()
  expect(sample(23, 2)).toBe('2')
  expect(sample(24, 2)).toBeUndefined()
})

it('新订阅同名计数器不能串代；发布包判断和收到声音后的重建间隔仍连续', () => {
  const c = createCallStats()
  function tick(at: number, gen: number, n: number) {
    return c.sample(input(at, {
      subGeneration: gen, sub: report(voiceIn({ packetsReceived: n })),
      pub: report({ id: 'out', type: 'outbound-rtp', mid: '0', kind: 'audio', packetsSent: at / 10 }),
    }))
  }
  tick(0, 0, 10)
  tick(1000, 0, 20)
  expect(c.packetSnapshot(1100)).toEqual({ sent: true, received: true, ageMs: 100 })
  c.beginRebuild(1200, true)
  expect(tick(2000, 1, 0).voicePackets).toBe(false)
  expect(c.packetSnapshot(2000)).toMatchObject({ sent: true, received: null })
  expect(tick(3000, 1, 5).voicePackets).toBe(true)
  expect(c.report().audio?.rebuildGapMs).toBe(1800)
  expect(c.packetSnapshot(20000)).toBeUndefined()
})

describe('收到的声音', () => {
  it('丢包‰、丢包补偿‰（不含静音补偿）、抖动缓冲按两次采样之间的增量算', () => {
    const c = createCallStats()
    c.sample(input(0, { sub: report(voiceIn({ packetsReceived: 100, totalSamplesReceived: 96_000, jitterBufferDelay: 4000, jitterBufferEmittedCount: 96_000 })) }))
    c.sample(input(2000, {
      sub: report(voiceIn({
        packetsReceived: 195, packetsLost: 5,
        // 新增 96000 个样本里补偿了 2400 个，其中 480 个是静音补偿（对方没说话）：有声的补偿 1920 → 20‰
        totalSamplesReceived: 192_000, concealedSamples: 2400, silentConcealedSamples: 480,
        // 新增 96000 个样本的等待时间加起来 6000 秒 → 平均每个 62.5 毫秒
        jitterBufferDelay: 10_000, jitterBufferEmittedCount: 192_000, concealmentEvents: 3,
      })),
    }))
    const a = c.report().audio!
    expect(a.seconds).toBe(2)
    // 100 个包里丢了 5 个 → 50‰
    expect(a.lossPermille).toMatchObject({ samples: 1, mean: 50 })
    expect(a.concealPermille).toMatchObject({ samples: 1, mean: 20 })
    expect(a.jitterBufferMs).toMatchObject({ samples: 1, mean: 62.5 })
    expect(a.concealmentEvents).toBe(3)
    expect(a.outages).toBe(0)
  })

  it('拿不到的字段报 null，不用 0 冒充', () => {
    const c = createCallStats()
    // 只有包数的浏览器（没有补偿、抖动缓冲、补偿事件；视频没有冻结统计；发布端没有能量）
    const bare = (n: number): S => ({ id: 'IT-voice', type: 'inbound-rtp', kind: 'audio', mid: '0', packetsReceived: n, packetsLost: 0 })
    const video = { id: 'IT-video', type: 'inbound-rtp', kind: 'video', mid: '1', packetsReceived: 10 }
    c.sample(input(0, { sub: report(bare(10), video), pub: report() }))
    c.sample(input(2000, { sub: report(bare(110), { ...video, packetsReceived: 20 }), pub: report() }))
    const r = c.report()
    expect(r.audio).toMatchObject({ lossPermille: { mean: 0 }, concealPermille: null, jitterBufferMs: null, concealmentEvents: null })
    expect(r.video).toMatchObject({ freezes: null, freezeMs: null, fps: null, height: null, limitedByBandwidthSeconds: null, sendSeconds: 0 })
    expect(r.micEverHadEnergy).toBeNull()
    expect(r.micSilentLongestMs).toBeNull()
    // 共享屏幕没收发过
    expect(r.screen).toBeNull()
  })

  it('共享屏幕带的电脑声音不算进说话的声音', () => {
    const c = createCallStats()
    const screenAudio = (n: number): S => ({ ...voiceIn({ packetsReceived: n, packetsLost: n }), id: 'IT-sa', mid: '3' })
    c.sample(input(0, { sub: report(screenAudio(10)) }))
    c.sample(input(2000, { sub: report(screenAudio(50)) }))
    expect(c.report().audio).toBeNull()
  })

  describe('断流', () => {
    /** 每 2 秒一拍：packets 是累计包数，conceal 是累计的有声补偿样本 */
    function run(steps: { packets: number; conceal: number; at?: number }[], session: (i: number) => string = () => 'A') {
      const c = createCallStats()
      steps.forEach((s, i) => c.sample(input(s.at ?? i * 2000, {
        session: session(i),
        sub: report(voiceIn({ packetsReceived: s.packets, concealedSamples: s.conceal, totalSamplesReceived: s.packets * 960 })),
      })))
      return c.report().audio!
    }

    it('收到过包以后，整个窗口一个包没来、播放那头在补偿：算断流，连着的窗口合成一次', () => {
      const a = run([
        { packets: 100, conceal: 0 },
        { packets: 200, conceal: 0 },
        { packets: 200, conceal: 96_000 },
        { packets: 200, conceal: 192_000 },
        { packets: 300, conceal: 192_000 },
        { packets: 300, conceal: 288_000 },
      ])
      expect(a).toMatchObject({ outages: 2, outageMsTotal: 6000, longestOutageMs: 4000 })
    })

    it('还没收到过包、补偿不涨（对方开了 DTX 在静音）：都不算', () => {
      const a = run([
        { packets: 0, conceal: 0 },
        { packets: 0, conceal: 96_000 },
        { packets: 100, conceal: 96_000 },
        // 没有包，但补偿也没涨：拿不准
        { packets: 100, conceal: 96_000 },
      ])
      expect(a.outages).toBe(0)
    })

    it('页面被冻结过的窗口（> 15 秒）不判断流', () => {
      const a = run([
        { packets: 100, conceal: 0, at: 0 },
        { packets: 200, conceal: 0, at: 2000 },
        { packets: 200, conceal: 960_000, at: 40_000 },
      ])
      expect(a.outages).toBe(0)
      // 时长照加
      expect(a.seconds).toBe(40)
    })

    it('断开和连续重建之间没有可比计数器，直到新连接收到语音包才算恢复', () => {
      const c = createCallStats()
      const voice = (n: number) => report(voiceIn({ packetsReceived: n }))
      c.sample(input(0, { sub: voice(100) }))
      c.sample(input(1000, { sub: voice(100), disconnected: { publish: false, subscribe: true } }))
      c.beginRebuild(1000, true)
      expect(c.report(3000).audio).toMatchObject({ outages: 1, longestOutageMs: 3000, rebuildGapMs: 2000 })
      const missing = c.sample(input(4000, { session: 'B', sub: voice(0) }))
      expect(missing.voicePackets).toBe(false)
      c.beginRebuild(5000, true)
      expect(c.sample(input(8000, { session: 'C', sub: voice(1) })).voicePackets).toBe(true)
      expect(c.report(9000).audio).toMatchObject({ outages: 1, outageMsTotal: 8000, longestOutageMs: 8000, rebuildGapMs: 7000 })
    })

    it('首次出声前重试、远端已关麦都不算重建断流', () => {
      const c = createCallStats()
      c.beginRebuild(2000, true)
      c.sample(input(4000, { sub: report(voiceIn({ packetsReceived: 20 })) }))
      c.sample(input(6000, { sub: report(voiceIn({ packetsReceived: 30 })) }))
      c.beginRebuild(7000, false)
      expect(c.report(12000).audio).toMatchObject({ outages: 0, rebuildGapMs: 0 })
    })
  })

  it('页面被冻结过的窗口不进比率类统计，累计类照加', () => {
    const c = createCallStats()
    c.sample(input(0, { sub: report(voiceIn({ packetsReceived: 100, concealmentEvents: 1 })) }))
    c.sample(input(60_000, { sub: report(voiceIn({ packetsReceived: 150, packetsLost: 50, concealmentEvents: 4 })) }))
    const a = c.report().audio!
    expect(a.lossPermille).toBeNull()
    expect(a.concealmentEvents).toBe(4)
    expect(a.seconds).toBe(60)
  })

  it('重连换了连接：从新连接的第一个样本重新起算，不出负数', () => {
    const c = createCallStats()
    c.sample(input(0, { session: 'A', sub: report(voiceIn({ packetsReceived: 1000, concealmentEvents: 10 })) }))
    c.sample(input(2000, { session: 'A', sub: report(voiceIn({ packetsReceived: 1100, concealmentEvents: 12 })) }))
    // 新连接里同一个 id、计数器从 0 重新开始
    c.sample(input(4000, { session: 'B', sub: report(voiceIn({ packetsReceived: 50, concealmentEvents: 1 })) }))
    c.sample(input(6000, { session: 'B', sub: report(voiceIn({ packetsReceived: 150, packetsLost: 0, concealmentEvents: 2 })) }))
    const a = c.report().audio!
    // 换连接那一拍没有可用的间隔：时长只算 A 的 2 秒 + B 的 2 秒
    expect(a.seconds).toBe(4)
    expect(a.concealmentEvents).toBe(12 + 2)
    expect(a.lossPermille).toMatchObject({ samples: 2, min: 0 })
    expect(a.outages).toBe(0)
  })
})

describe('视频', () => {
  it('按共享轨道分别算收发码率、丢包和请求次数，重连跨窗口不混计', () => {
    const c = createCallStats()
    const frame = (at: number, session: string, n: number) => input(at, {
      session,
      sub: report({ id: 'rx', type: 'inbound-rtp', mid: '2', kind: 'video', bytesReceived: n * 100000, packetsReceived: n * 95, packetsLost: n * 5, nackCount: n * 3, pliCount: n * 2, firCount: n, retransmittedPacketsReceived: 4 * n }),
      pub: report({ id: 'tx', type: 'outbound-rtp', mid: '2', kind: 'video', bytesSent: n * 250000, retransmittedPacketsSent: n * 10 }),
    })
    c.sample(frame(0, 'A', 1))
    c.sample(frame(2000, 'A', 2))
    c.sample(frame(6000, 'B', 1))
    expect(c.report().screen).toMatchObject({
      receivedKbps: { samples: 1, mean: 400 }, sentKbps: { samples: 1, mean: 1000 },
      lossPermille: { samples: 1, mean: 50 }, nackCount: 9, pliCount: 6, firCount: 3,
      retransmittedPacketsReceived: 12, retransmittedPacketsSent: 30,
    })
    expect(c.report().video).toBeNull()
  })

  it('收：帧率、高度、冻结；对方关着摄像头（占位画面）不算；屏幕按 mid 分开', () => {
    const c = createCallStats()
    const cam = (v: S): S => ({ id: 'IT-cam', type: 'inbound-rtp', kind: 'video', mid: '1', freezeCount: 0, totalFreezesDuration: 0, ...v })
    const scr = (v: S): S => ({ id: 'IT-scr', type: 'inbound-rtp', kind: 'video', mid: '2', freezeCount: 0, totalFreezesDuration: 0, ...v })
    c.sample(input(0, { sub: report(cam({}), scr({})) }))
    c.sample(input(2000, { sub: report(cam({ framesPerSecond: 30, frameHeight: 720, freezeCount: 1, totalFreezesDuration: 0.8 }), scr({ framesPerSecond: 5, frameHeight: 1080 })) }))
    c.sample(input(4000, { remoteCamOn: false, sub: report(cam({ framesPerSecond: 2, frameHeight: 180, freezeCount: 1, totalFreezesDuration: 0.8 }), scr({ framesPerSecond: 5, frameHeight: 1080 })) }))
    const r = c.report()
    expect(r.video).toMatchObject({ receiveSeconds: 2, fps: { samples: 1, mean: 30 }, height: { mean: 720 }, freezes: 1, freezeMs: 800, sendSeconds: 0 })
    expect(r.screen).toMatchObject({ receiveSeconds: 4, fps: { samples: 2, mean: 5 }, height: { mean: 1080 }, freezes: 0 })
  })

  it('发：发出的帧率、高度，被带宽 / CPU 卡住的秒数，降分辨率次数', () => {
    const c = createCallStats()
    const out = (v: S): S => ({
      id: 'OT-cam', type: 'outbound-rtp', kind: 'video', mid: '1', qualityLimitationResolutionChanges: 0,
      qualityLimitationDurations: { none: 0, cpu: 0, bandwidth: 0, other: 0 }, ...v,
    })
    c.sample(input(0, { pub: report(out({})) }))
    c.sample(input(2000, { pub: report(out({ framesPerSecond: 24, frameHeight: 540, qualityLimitationResolutionChanges: 2, qualityLimitationDurations: { none: 0.5, cpu: 0.3, bandwidth: 1.2, other: 0 } })) }))
    // 关了摄像头（发的是占位画面）：不算
    c.sample(input(4000, { localCamOn: false, pub: report(out({ framesPerSecond: 2, frameHeight: 180, qualityLimitationResolutionChanges: 2, qualityLimitationDurations: { none: 2.5, cpu: 0.3, bandwidth: 1.2, other: 0 } })) }))
    expect(c.report().video).toMatchObject({
      sendSeconds: 2, sentFps: { samples: 1, mean: 24 }, sentHeight: { mean: 540 },
      limitedByBandwidthSeconds: 1, limitedByCpuSeconds: 0, resolutionChanges: 2, receiveSeconds: 0, fps: null,
    })
  })
})

describe('线路', () => {
  const candidates = (localType: string, extra: S = {}): S[] => [
    { id: 'T1', type: 'transport', selectedCandidatePairId: 'CP1' },
    { id: 'CP1', type: 'candidate-pair', localCandidateId: 'L1', remoteCandidateId: 'R1', currentRoundTripTime: 0.042 },
    { id: 'L1', type: 'local-candidate', candidateType: localType, protocol: 'udp', address: '198.51.100.7', port: 50000, url: 'turn:turn.example:3478', ...extra },
    { id: 'R1', type: 'remote-candidate', candidateType: 'host', address: '203.0.113.9', port: 3478 },
  ]

  it('按实际观测窗口记录路径，不把缺测、冻结或切换间隔归到任一条路径', () => {
    const c = createCallStats()
    const sub = report(...candidates('relay', { relayProtocol: 'tcp' }))
    c.sample(input(0, { sub }))
    c.sample(input(2000, { sub }))
    c.sample(input(4000))
    c.sample(input(6000, { sub }))
    c.sample(input(7000, { sub }))
    c.sample(input(40000, { sub: report(...candidates('srflx')) }))
    c.sample(input(42000, { sub: report(...candidates('srflx')) }))
    expect(c.report().path?.segments?.map(s => [s.sub?.localType, s.seconds])).toEqual([
      ['relay', 2], ['relay', 1], ['srflx', 2],
    ])
  })

  it('只取选中的本地候选的类型和协议，不带地址；往返取两条里大的', () => {
    const c = createCallStats()
    c.sample(input(0, {
      pub: report(...candidates('relay', { relayProtocol: 'tls', protocol: 'tcp' })),
      sub: report(...candidates('srflx').map((s) => (s.id === 'CP1' ? { ...s, currentRoundTripTime: 0.03 } : s))),
    }))
    const p = c.report().path!
    expect(p.pub).toEqual({ localType: 'relay', protocol: 'tcp', relayProtocol: 'tls' })
    expect(p.sub).toEqual({ localType: 'srflx', protocol: 'udp', relayProtocol: null })
    expect(p.rttMs).toMatchObject({ samples: 1, mean: 42 })
    const json = JSON.stringify(c.report())
    expect(json).not.toContain('198.51.100.7')
    expect(json).not.toContain('203.0.113.9')
    expect(json).not.toContain('turn.example')
    expect(json).not.toContain('50000')
  })

  it('Firefox 没有 transport：认 selected 的那对；不认得的候选类型不报', () => {
    const c = createCallStats()
    c.sample(input(0, {
      sub: report({ id: 'CP9', type: 'candidate-pair', selected: true, localCandidateId: 'L9' }, { id: 'L9', type: 'local-candidate', candidateType: 'host', protocol: 'udp' }),
      pub: report({ id: 'CP8', type: 'candidate-pair', selected: true, localCandidateId: 'L8' }, { id: 'L8', type: 'local-candidate', candidateType: 'weird' }),
    }))
    expect(c.report().path).toMatchObject({ sub: { localType: 'host' }, pub: null, rttMs: null })
  })

  it('断开片段：次数、自己好了的、断开期间还在收包的、最长一次', () => {
    const c = createCallStats()
    const sub = (n: number) => report(voiceIn({ packetsReceived: n }))
    const off = { publish: false, subscribe: true }
    c.sample(input(0, { sub: sub(100) }))
    c.sample(input(1000, { sub: sub(150), disconnected: off }))
    // 前后两拍都在断开里、包还在涨
    c.sample(input(2000, { sub: sub(200), disconnected: off }))
    c.disconnectEnded({ connection: 'subscribe', recovered: true, durationMs: 2300 })
    // 两次断开之间恢复时收了 50 个包，没来得及采样。第二次断开期间一个包都没有。
    c.sample(input(3000, { sub: sub(250), disconnected: off }))
    c.sample(input(4000, { sub: sub(250), disconnected: off }))
    c.disconnectEnded({ connection: 'subscribe', recovered: false, durationMs: 5000 })
    expect(c.report().path!.disconnects).toEqual({ count: 2, recovered: 1, withMedia: 1, longestMs: 5000 })
  })

  it('发布连接断开只看发送增量，订阅连接断开只看接收增量', () => {
    const c = createCallStats()
    const bothOff = { publish: true, subscribe: true }
    const sample = (time: number, sent: number, received: number) => c.sample(input(time, {
      disconnected: bothOff,
      pub: report({ id: 'send', type: 'outbound-rtp', kind: 'audio', mid: '0', packetsSent: sent }),
      sub: report(voiceIn({ packetsReceived: received })),
    }))
    sample(0, 50, 20)
    sample(1000, 50, 40)
    c.disconnectEnded({ connection: 'publish', recovered: false, durationMs: 1100 })
    c.disconnectEnded({ connection: 'subscribe', recovered: true, durationMs: 1200 })
    expect(c.report().path).toMatchObject({
      publishDisconnects: { count: 1, withMedia: 0 },
      subscribeDisconnects: { count: 1, withMedia: 1, recovered: 1 },
      disconnects: { count: 2, withMedia: 1 },
    })
    sample(2000, 60, 40)
    sample(3000, 70, 40)
    c.disconnectEnded({ connection: 'publish', recovered: true, durationMs: 1000 })
    expect(c.report().path?.publishDisconnects.withMedia).toBe(1)
  })
})

describe('麦克风', () => {
  const pub = (energy: number | undefined, extraSource: S[] = []) => report(
    { id: 'OT-mic', type: 'outbound-rtp', kind: 'audio', mid: '0', mediaSourceId: 'MS-mic' },
    { id: 'MS-mic', type: 'media-source', kind: 'audio', ...(energy === undefined ? {} : { totalAudioEnergy: energy }) },
    ...extraSource,
  )

  it('采到的全是零：没采到过声音，连续没有能量的最长一段（≥ 15 秒才报）', () => {
    const c = createCallStats()
    for (let i = 0; i <= 10; i++) c.sample(input(i * 2000, { pub: pub(0) }))
    expect(c.report()).toMatchObject({ micEverHadEnergy: false, micSilentLongestMs: 20_000 })
  })

  it('有声音；静音期间不算没能量；短于 15 秒的不报', () => {
    const c = createCallStats()
    let e = 0
    for (let i = 0; i <= 5; i++) c.sample(input(i * 2000, { pub: pub(e += 0.01) }))
    // 自己静音了 20 秒
    for (let i = 6; i <= 15; i++) c.sample(input(i * 2000, { pub: pub(e), micActive: false }))
    // 开着却 10 秒没能量
    for (let i = 16; i <= 20; i++) c.sample(input(i * 2000, { pub: pub(e) }))
    expect(c.report()).toMatchObject({ micEverHadEnergy: true, micSilentLongestMs: 0 })
  })

  it('共享屏幕的电脑声音那条 media-source 不当成麦克风', () => {
    const c = createCallStats()
    const screen = { id: 'MS-screen', type: 'media-source', kind: 'audio', totalAudioEnergy: 5 }
    c.sample(input(0, { pub: pub(0, [screen]) }))
    c.sample(input(2000, { pub: pub(0, [{ ...screen, totalAudioEnergy: 9 }]) }))
    expect(c.report().micEverHadEnergy).toBe(false)
  })
})

it('什么都没采到：各块都是 null', () => {
  expect(createCallStats().report()).toEqual({ path: null, audio: null, video: null, screen: null, micEverHadEnergy: null, micSilentLongestMs: null })
})
