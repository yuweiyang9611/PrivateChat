import { afterEach, describe, expect, it, vi } from 'vitest'
import { FIRST_FRAME_MAX_MS, FirstFrameWatch, RemoteRealtime, SilenceWatch, StallWatch, StuckWatch, candidateTypeOf, gatherAnswer, nominatedTypes, withStereo } from './RemoteRealtime'
import { ViewerStartup } from './viewerStartup'

it('回退到已提名且成功的候选对，仅上传类型', () => {
  const report = new Map<string, object>([
    ['pending', { type: 'candidate-pair', nominated: true, localCandidateId: 'remote' }],
    ['failed', { type: 'candidate-pair', nominated: true, state: 'failed', localCandidateId: 'remote' }],
    ['old', { type: 'candidate-pair', state: 'succeeded', nominated: false, localCandidateId: 'ip' }],
    ['selected', { type: 'candidate-pair', state: 'succeeded', nominated: true, localCandidateId: 'local', remoteCandidateId: 'remote' }],
    ['local', { candidateType: 'srflx', address: '192.0.2.1' }], ['remote', { candidateType: 'relay' }],
  ])
  expect(nominatedTypes(report as RTCStatsReport)).toEqual({ local: 'srflx', remote: 'relay' })
  report.set('local', { candidateType: 'private.txt' })
  expect(nominatedTypes(report as RTCStatsReport)).toEqual({ local: null, remote: 'relay' })
  report.delete('selected')
  expect(nominatedTypes(report as RTCStatsReport)).toBeNull()
})

describe('实际选中的 ICE 候选对', () => {
  function routes() {
    return new Map<string, object>([
      ['direct', { type: 'candidate-pair', nominated: true, state: 'succeeded', localCandidateId: 'local', remoteCandidateId: 'remote', currentRoundTripTime: 0.02 }],
      ['turn', { type: 'candidate-pair', nominated: true, state: 'succeeded', localCandidateId: 'turnLocal', remoteCandidateId: 'turnRemote', currentRoundTripTime: 0.08 }],
      ['local', { candidateType: 'host' }], ['remote', { candidateType: 'srflx' }],
      ['turnLocal', { candidateType: 'relay' }], ['turnRemote', { candidateType: 'host' }],
    ])
  }

  it('两对都已提名，transport 指向的第二对优先于旧的 selected 标志', () => {
    const stats = routes()
    stats.set('direct', { ...stats.get('direct'), selected: true })
    stats.set('transport', { type: 'transport', selectedCandidatePairId: 'turn' })
    expect(nominatedTypes(stats as RTCStatsReport)).toEqual({ local: 'relay', remote: 'host' })
  })

  it('transport 未上报选中的候选对时，旧浏览器的 selected 优先于 nominated', () => {
    const stats = routes()
    stats.set('transport', { type: 'transport' })
    stats.set('turn', { ...stats.get('turn'), selected: true, nominated: false })
    expect(nominatedTypes(stats as RTCStatsReport)).toEqual({ local: 'relay', remote: 'host' })
  })

  it('首帧后从直连切到 TURN，更新当前尝试；临时缺测保留上次读数', async () => {
    const startup = new ViewerStartup(vi.fn())
    const attempt = startup.pulling(0)
    startup.painted(10, 'realtime')
    const candidates = vi.fn((localCandidateType, remoteCandidateType) => startup.details(attempt, { localCandidateType, remoteCandidateType }))
    const realtime = new RemoteRealtime('session', vi.fn(), { first: vi.fn(), failed: vi.fn(), audio: vi.fn(), stuck: vi.fn(), candidates })
    const stats = routes()
    const getStats = vi.fn().mockResolvedValue(stats)
    Object.assign(realtime, { pc: { getStats }, started: true })

    stats.set('transport', { type: 'transport', selectedCandidatePairId: 'direct' })
    expect((await realtime.report())?.rttMs).toBe(20)
    expect(candidates.mock.calls).toEqual([['host', 'srflx']])
    getStats.mockResolvedValueOnce(new Map())
    await realtime.report()
    await realtime.report()
    expect(candidates).toHaveBeenCalledTimes(1)

    stats.set('transport', { type: 'transport', selectedCandidatePairId: 'turn' })
    stats.delete('turnRemote')
    expect((await realtime.report())?.rttMs).toBe(80)
    expect(startup.snapshot(20)?.attempts[0]).toMatchObject({ localCandidateType: 'relay', remoteCandidateType: null })
    stats.set('turnRemote', { candidateType: 'host' })
    await realtime.report()
    stats.delete('turnLocal')
    await realtime.report()
    expect(candidates.mock.calls).toEqual([['host', 'srflx'], ['relay', null], ['relay', 'host']])
    expect(startup.snapshot(30)?.attempts[0]).toMatchObject({ localCandidateType: 'relay', remoteCandidateType: 'host' })
  })
})

describe('快速线路：很久没有新画面才算断', () => {
  /** 从 from 到 to 每秒查一次，返回第一次判定"断了"的时刻（没有就是 null） */
  const checks = (watch: StallWatch, from: number, to: number, visible: boolean): number | null => {
    for (let now = from; now <= to; now += 1000) if (watch.stalled(now, visible)) return now
    return null
  }

  it('在前台：有帧就不算；7 秒没有新的一帧算断', () => {
    const watch = new StallWatch()
    for (let now = 0; now <= 20_000; now += 1000) {
      watch.frame(now) // 屏幕不动时被控端也会每 2 秒发一帧保活
      expect(watch.stalled(now, true)).toBe(false)
    }
    // 20 秒之后再没有帧
    expect(checks(watch, 21_000, 40_000, true)).toBe(28_000)
  })

  it('页面在后台的时间不算（浏览器这时不回调"出了一帧"），回到前台重新数', () => {
    const watch = new StallWatch()
    watch.frame(0)
    expect(watch.stalled(1000, true)).toBe(false)
    // 切到别的标签页 5 分钟：一帧回调都没有
    expect(checks(watch, 2000, 300_000, false)).toBeNull()
    // 回到前台：马上有帧就没事
    watch.frame(300_500)
    expect(checks(watch, 301_000, 305_000, true)).toBeNull()
    // 回到前台之后真的一直没有帧：从回来那一刻起数 7 秒
    const dead = new StallWatch()
    dead.frame(0)
    expect(checks(dead, 1000, 300_000, false)).toBeNull()
    expect(checks(dead, 301_000, 320_000, true)).toBe(308_000)
  })

  it('定时器停过一阵（页面被冻结、电脑睡过）不算', () => {
    const watch = new StallWatch()
    watch.frame(0)
    expect(watch.stalled(1000, true)).toBe(false)
    // 一小时后才又查到：这一小时不是"没有画面"，是页面根本没在跑
    expect(watch.stalled(3_600_000, true)).toBe(false)
    expect(checks(watch, 3_601_000, 3_620_000, true)).toBe(3_608_000)
  })
})

describe('快速线路：answer 里声明能收双声道', () => {
  const sdp = (opus: string): string =>
    ['v=0', 'm=audio 9 UDP/TLS/RTP/SAVPF 111 63', 'a=rtpmap:111 opus/48000/2', opus, 'a=rtpmap:63 red/48000/2', 'a=fmtp:63 111/111',
      'm=video 9 UDP/TLS/RTP/SAVPF 125', 'a=rtpmap:125 H264/90000', 'a=fmtp:125 level-asymmetry-allowed=1;packetization-mode=1;profile-level-id=42e01f', ''].join('\r\n')

  it('给 Opus 的参数加上 stereo=1，别的行不动', () => {
    const out = withStereo(sdp('a=fmtp:111 minptime=10;useinbandfec=1'))
    expect(out).toContain('a=fmtp:111 minptime=10;useinbandfec=1;stereo=1\r\n')
    expect(out).toContain('a=fmtp:63 111/111\r\n')
    expect(out).toContain('a=fmtp:125 level-asymmetry-allowed=1;packetization-mode=1;profile-level-id=42e01f\r\n')
    expect(out.split('\r\n').length).toBe(sdp('x').split('\r\n').length)
  })

  it('已经有 stereo 的不再加', () => {
    const already = sdp('a=fmtp:111 minptime=10;stereo=1;useinbandfec=1')
    expect(withStereo(already)).toBe(already)
    const off = sdp('a=fmtp:111 minptime=10;useinbandfec=1;stereo=0')
    expect(withStereo(off)).toBe(off)
  })

  it('没有 Opus 参数行时原样返回', () => {
    expect(withStereo('v=0\r\nm=video 9 UDP/TLS/RTP/SAVPF 125\r\n')).toBe('v=0\r\nm=video 9 UDP/TLS/RTP/SAVPF 125\r\n')
    expect(withStereo('')).toBe('')
  })
})

describe('快速线路：卡在补不回来的包上就自己要关键帧', () => {
  /**
   * 每 200 毫秒取一次统计，一步一步喂进去；step 说这一步里解出了几帧、要了几次重发、补到了几个包。
   * 返回每次判定"该要关键帧了"的时刻。
   */
  const run = (steps: { decoded?: number; nacks?: number; recovered?: number }[], rttMs = 10, watch = new StuckWatch()): number[] => {
    const asked: number[] = []
    let framesDecoded = 100
    let nackCount = 0
    let retransmitted = 0
    watch.sample(0, { framesDecoded, nackCount, retransmitted, rttMs })
    steps.forEach((step, i) => {
      framesDecoded += step.decoded ?? 0
      nackCount += step.nacks ?? 0
      retransmitted += step.recovered ?? 0
      const now = (i + 1) * 200
      if (watch.sample(now, { framesDecoded, nackCount, retransmitted, rttMs })) asked.push(now)
    })
    return asked
  }
  const repeat = <T>(n: number, step: T): T[] => Array.from({ length: n }, () => step)

  it('画面一直在出：不要', () => {
    expect(run(repeat(50, { decoded: 4 }))).toEqual([])
  })

  it('屏幕不动（没有新的一帧，也没人要重发）：不要', () => {
    expect(run(repeat(50, {}))).toEqual([])
    // 两秒一帧的保活
    expect(run(repeat(5, [...repeat(9, {}), { decoded: 1 }]).flat())).toEqual([])
  })

  it('丢了包、要一次就补到：不要', () => {
    expect(run([{ decoded: 4 }, { decoded: 1, nacks: 1 }, { decoded: 3, recovered: 1 }, ...repeat(20, { decoded: 4 })])).toEqual([])
    // 补到了，但屏幕正好不动、后面没有新的一帧
    expect(run([{ nacks: 1 }, { recovered: 1 }, ...repeat(20, {})])).toEqual([])
  })

  it('一直在要重发、补不到、也解不出新的一帧：0.4 秒多就要，不等浏览器的 3 秒', () => {
    // 每 200 毫秒里要两次（真实情况约 0.1 秒一次）
    const asked = run([{ decoded: 4 }, ...repeat(10, { nacks: 2 })])
    expect(asked[0]).toBe(800) // 第一次看到在要是 400，过了 400 毫秒
  })

  it('要到了关键帧就恢复，不再要', () => {
    expect(run([...repeat(4, { nacks: 2 }), { decoded: 1 }, ...repeat(20, { decoded: 4 })])).toEqual([600])
  })

  it('要了关键帧还是解不出来（关键帧也丢了包）：隔一秒半再要，不连着要', () => {
    const asked = run(repeat(25, { nacks: 2 }))
    expect(asked).toEqual([600, 2200, 3800])
  })

  it('只要过一两次重发：补的包可能还在路上，先不要', () => {
    expect(run([{ nacks: 1 }, {}, { nacks: 1 }, {}, {}, { decoded: 1 }])).toEqual([])
  })

  it('一大帧还在路上，丢的包一要就补到：不要', () => {
    // 慢的网络上一帧要传零点几秒，中间丢的包都补到了，这一秒里没有解出新的一帧
    expect(run([...repeat(4, { nacks: 1, recovered: 1 }), { decoded: 1 }, ...repeat(4, { nacks: 1, recovered: 1 }), { decoded: 1 }])).toEqual([])
  })

  it('丢包多的网络：别的包一直在补到，唯独卡住的那个补不回来，一秒没有新的一帧也要', () => {
    const asked = run(repeat(10, { nacks: 2, recovered: 1 }))
    expect(asked[0]).toBe(1200)
  })

  it('到 SFU 的往返很慢时多等一会儿（3 个往返）：补的包本来就回来得慢', () => {
    expect(run(repeat(6, { nacks: 2 }), 300)[0]).toBe(1200) // 200 起算，等 900 毫秒
    // 慢网络上要了三次、第四个 200 毫秒里补到了
    expect(run([{ nacks: 1 }, { nacks: 1 }, { nacks: 1 }, { recovered: 1, decoded: 1 }, ...repeat(5, { decoded: 2 })], 300)).toEqual([])
  })
})

describe('快速线路：什么都收不到了就算断，不等 7 秒', () => {
  /** 每 200 毫秒取一次统计；received(now) 说到这一刻一共收到多少个包。返回第一次判定"断了"的时刻 */
  const firstSilent = (received: (now: number) => number, until: number, watch = new SilenceWatch(), from = 0): number | null => {
    for (let now = from; now <= until; now += 200) if (watch.sample(now, received(now))) return now
    return null
  }

  it('一直有包：不算', () => {
    expect(firstSilent((now) => Math.floor(now / 20), 60_000)).toBeNull()
  })

  it('屏幕不动、没声音：两秒来一轮保活的包，不算', () => {
    expect(firstSilent((now) => Math.floor(now / 2000) * 9, 60_000)).toBeNull()
  })

  it('保活的包丢了一整轮（四秒才来下一轮）：还不算', () => {
    // 2 秒那一轮没到，4 秒那一轮到了
    expect(firstSilent((now) => (now < 4000 ? 9 : 18 + Math.floor((now - 4000) / 2000) * 9), 30_000)).toBeNull()
  })

  it('10 秒起一个包都没有：4.5 秒多判定断了', () => {
    const at = firstSilent((now) => Math.floor(Math.min(now, 10_000) / 20), 30_000)
    expect(at).toBe(14_600) // 最后一次看到包数在涨是 10000，之后第一次超过 4.5 秒的检查
  })

  it('浏览器不报收到的包数（一直是 0）：不拿它判断', () => {
    expect(firstSilent(() => 0, 60_000)).toBeNull()
  })

  it('首次采样已有正包数、之后彻底停流：满 4.5 秒同样判定断了', () => {
    expect(firstSilent(() => 20, 10_000)).toBe(4_600)
  })

  it('页面在后台 / 定时器停过：那段时间不算', () => {
    const watch = new SilenceWatch()
    // 前 5 秒有包，之后包数不变；5.0–5.2 秒查过，然后 20 秒没人来查（页面在后台），回来再接着查
    expect(firstSilent((now) => Math.floor(Math.min(now, 5000) / 20), 5200, watch)).toBeNull()
    expect(watch.sample(25_200, 250)).toBe(false) // 刚回来：不拿后台那 20 秒说事
    expect(firstSilent(() => 250, 29_600, watch, 25_400)).toBeNull() // 回来后还没满 4.5 秒
    expect(firstSilent(() => 250, 31_000, watch, 29_800)).toBe(29_800) // 回来后一直没包：满 4.5 秒判定断了
  })
})

describe('快速线路：answer ICE 收集不再死等满 1 秒', () => {
  afterEach(() => { vi.useRealTimers() })

  function fakePc(initial: RTCIceGatheringState = 'gathering') {
    const target = new EventTarget()
    const pc = Object.assign(target, { iceGatheringState: initial }) as unknown as RTCPeerConnection & { iceGatheringState: RTCIceGatheringState }
    return pc
  }

  it('已经收集完时立刻返回', async () => {
    vi.useFakeTimers()
    const pc = fakePc('complete')
    let resolved = false
    await gatherAnswer(pc).then(() => { resolved = true })
    expect(resolved).toBe(true)
  })

  function candidate(pc: RTCPeerConnection, type: RTCIceCandidateType, sdpOnly = false) {
    pc.dispatchEvent(Object.assign(new Event('icecandidate'), { candidate: {
      type: sdpOnly ? null : type,
      candidate: `candidate:1 1 UDP 1 192.0.2.1 12345 typ ${type}`,
    } }))
  }

  it.each(['srflx', 'prflx', 'relay'] as const)('先收到 host，等到跨境 %s 候选才开始宽限', async (type) => {
    vi.useFakeTimers()
    const pc = fakePc('gathering')
    let resolved = false
    const p = gatherAnswer(pc).then(() => { resolved = true })
    candidate(pc, 'host')
    await vi.advanceTimersByTimeAsync(700)
    expect(resolved).toBe(false)
    candidate(pc, type, type === 'relay')
    await vi.advanceTimersByTimeAsync(199)
    expect(resolved).toBe(false)
    candidate(pc, type)
    vi.advanceTimersByTime(1)
    await p
    expect(resolved).toBe(true)
  })

  it('只有 host 时等到 1200 ms 上限', async () => {
    vi.useFakeTimers()
    const pc = fakePc()
    let resolved = false
    const p = gatherAnswer(pc).then(() => { resolved = true })
    candidate(pc, 'host', true)
    await vi.advanceTimersByTimeAsync(1199)
    expect(resolved).toBe(false)
    vi.advanceTimersByTime(1)
    await p
    expect(vi.getTimerCount()).toBe(0)
  })

  it('只有 host 但收集已完成时立刻返回', async () => {
    vi.useFakeTimers()
    const pc = fakePc()
    const p = gatherAnswer(pc)
    candidate(pc, 'host')
    Object.assign(pc, { iceGatheringState: 'complete' })
    pc.dispatchEvent(new Event('icegatheringstatechange'))
    await p
    expect(vi.getTimerCount()).toBe(0)
  })

  it('SDP 回退兼容空字符串 type、大写 TYP RELAY，且不被 foundation="typ" 误导', async () => {
    expect(candidateTypeOf({ type: '' as RTCIceCandidateType, candidate: 'candidate:typ 1 UDP 1 192.0.2.1 12345 TYP RELAY' })).toBe('relay')
    expect(candidateTypeOf({ type: null, candidate: 'candidate:typ 1 UDP 1 192.0.2.1 12345 typ host' })).toBe('host')
    vi.useFakeTimers()
    const pc = fakePc('gathering')
    let resolved = false
    const p = gatherAnswer(pc).then(() => { resolved = true })
    pc.dispatchEvent(Object.assign(new Event('icecandidate'), {
      candidate: { type: '', candidate: 'candidate:typ 1 UDP 1 192.0.2.1 12345 TYP RELAY' },
    }))
    await vi.advanceTimersByTimeAsync(199)
    expect(resolved).toBe(false)
    vi.advanceTimersByTime(1)
    await p
    expect(resolved).toBe(true)
  })

  it('收到结束标记（candidate 为 null）立刻返回', async () => {
    vi.useFakeTimers()
    const pc = fakePc('gathering')
    let resolved = false
    const p = gatherAnswer(pc, 200, 1000).then(() => { resolved = true })
    pc.dispatchEvent(Object.assign(new Event('icecandidate'), { candidate: null }))
    await p
    expect(resolved).toBe(true)
  })

  it('一直没有候选时按总超时兜底返回', async () => {
    vi.useFakeTimers()
    const pc = fakePc('gathering')
    let resolved = false
    const p = gatherAnswer(pc, 200, 1000).then(() => { resolved = true })
    vi.advanceTimersByTime(999)
    await Promise.resolve()
    expect(resolved).toBe(false)
    vi.advanceTimersByTime(1)
    await p
    expect(resolved).toBe(true)
  })
})

describe('快速线路：第一帧还没出来时，画面包在来就接着等', () => {
  /** 每 250 毫秒看一次；packets(now) 说到这一刻一共收到多少个画面包。返回第一次判定接不上的时刻和原因 */
  const firstExpiry = (packets: (now: number) => number, until = 40_000): [number, string] | null => {
    const watch = new FirstFrameWatch(0)
    for (let now = 0; now <= until; now += 250) {
      const expired = watch.expired(now)
      if (expired) return [now, expired.reason]
      watch.packetsSeen(now, packets(now))
    }
    return null
  }

  it('一个包都没来：10 秒算接不上（和以前一样）', () => {
    expect(firstExpiry(() => 0)).toEqual([10_000, '10 秒没有出画面'])
  })

  it('包一直在来（弱网上第一个关键帧在一轮一轮补）：过了 10 秒接着等，最多等到 25 秒', () => {
    const at = firstExpiry((now) => Math.floor(now / 100))
    expect(at?.[0]).toBe(FIRST_FRAME_MAX_MS)
    expect(at?.[1]).toContain('25 秒没有出画面')
  })

  it('原因带着种类和秒数：页面按种类翻译，英文界面不会冒出中文原因', () => {
    const kindAt = (packets: (now: number) => number) => {
      const watch = new FirstFrameWatch(0)
      for (let now = 0; now <= 40_000; now += 250) {
        const expired = watch.expired(now)
        if (expired) return expired.kind
        watch.packetsSeen(now, packets(now))
      }
      return null
    }
    expect(kindAt(() => 0)).toEqual({ code: 'firstFrame', seconds: 10 })
    expect(kindAt((now) => Math.floor(now / 100))).toEqual({ code: 'firstFrameSlow', seconds: 25 })
    expect(kindAt((now) => Math.floor(Math.min(now, 11_000) / 100))).toEqual({ code: 'firstFrameStalled', seconds: 14 })
  })

  it('12 秒才出第一帧的那种（2026-12-05 实测）：10 秒时包还在来，不掐掉', () => {
    expect(firstExpiry((now) => Math.floor(now / 100), 12_000)).toBeNull()
  })

  it('来过包、后来停了：过了 10 秒、停了 3 秒以上就算接不上', () => {
    // 2 秒到 6 秒之间来了包，之后再没有：10 秒时已经停了 4 秒
    expect(firstExpiry((now) => (now < 2000 ? 0 : Math.floor((Math.min(now, 6000) - 2000) / 100)))).toEqual([10_000, '10 秒没有出画面（画面包停了）'])
    // 一直来到 11 秒才停：停满 3 秒之后（14.25 秒）判定
    expect(firstExpiry((now) => Math.floor(Math.min(now, 11_000) / 100))).toEqual([14_250, '14 秒没有出画面（画面包停了）'])
  })
})

describe('快速线路：出第一帧之前的经过（遥测）', () => {
  it('取统计时报到现在为止的包数、丢包、重发、关键帧请求和往返，第一个包到的时间只记一次', async () => {
    const progress = vi.fn()
    const realtime = new RemoteRealtime('session', vi.fn(), { first: vi.fn(), failed: vi.fn(), audio: vi.fn(), stuck: vi.fn(), progress })
    const video = { type: 'inbound-rtp', kind: 'video', packetsReceived: 0, packetsLost: 0, bytesReceived: 0, nackCount: 0, pliCount: 0, firCount: 0, framesDecoded: 0 }
    const stats = new Map<string, object>([
      ['v', video], ['a', { type: 'inbound-rtp', kind: 'audio', packetsReceived: 50 }],
      ['t', { type: 'transport', selectedCandidatePairId: 'p' }],
      ['p', { type: 'candidate-pair', currentRoundTripTime: 0.24, localCandidateId: 'l', remoteCandidateId: 'r' }],
    ])
    const now = vi.spyOn(performance, 'now')
    Object.assign(realtime, { pc: { getStats: vi.fn(async () => stats) }, startedAt: 1000, firstWatch: new FirstFrameWatch(1500) })
    const sample = () => (realtime as unknown as { sampleStartup(): Promise<void> }).sampleStartup()

    now.mockReturnValue(3000)
    await sample()
    expect(progress).toHaveBeenLastCalledWith({ packets: 0, packetsLost: 0, bytes: 0, nacks: 0, plis: 0, framesDecoded: 0, rttMs: 240 })

    Object.assign(video, { packetsReceived: 40, packetsLost: 9, bytesReceived: 46_000, nackCount: 12, pliCount: 1, firCount: 1 })
    now.mockReturnValue(5250)
    await sample()
    expect(progress).toHaveBeenLastCalledWith(expect.objectContaining({ firstPacketMs: 4250, packets: 40, packetsLost: 9, bytes: 46_000, nacks: 12, plis: 2 }))

    Object.assign(video, { packetsReceived: 80 })
    now.mockReturnValue(6000)
    await sample()
    expect(progress).toHaveBeenLastCalledWith(expect.objectContaining({ firstPacketMs: 4250, packets: 80 }))
    now.mockRestore()
  })

  it('交回 answer 之后改成按"包在不在来"判定：包一直在来，过了 10 秒也不报失败', async () => {
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout', 'setInterval', 'clearInterval', 'performance', 'Date'] })
    const pause = vi.spyOn(HTMLMediaElement.prototype, 'pause').mockImplementation(() => undefined) // jsdom 没有实现
    const failed = vi.fn()
    const realtime = new RemoteRealtime('session', vi.fn(), { first: vi.fn(), failed, audio: vi.fn(), stuck: vi.fn() })
    let packets = 0
    const getStats = vi.fn(async () => new Map<string, object>([['v', { type: 'inbound-rtp', kind: 'video', packetsReceived: (packets += 5) }]]))
    Object.assign(realtime, { pc: { getStats, close: vi.fn() }, startedAt: performance.now(), firstWatch: new FirstFrameWatch(performance.now()) })
    Object.assign(realtime, { firstTimer: setInterval(() => (realtime as unknown as { checkStartup(): void }).checkStartup(), 250) })
    await vi.advanceTimersByTimeAsync(20_000)
    expect(failed).not.toHaveBeenCalled()
    await vi.advanceTimersByTimeAsync(5_000)
    expect(failed).toHaveBeenCalledWith(expect.stringContaining('25 秒没有出画面'), expect.anything(), { code: 'firstFrameSlow', seconds: 25 })
    pause.mockRestore()
    vi.useRealTimers()
  })

  it('report 返回包量、丢包增量、吐帧数和采样间隔，供快速线路质量建议判断数据是否充分', async () => {
    const realtime = new RemoteRealtime('session', vi.fn(), { first: vi.fn(), failed: vi.fn(), audio: vi.fn(), stuck: vi.fn() })
    const video = { type: 'inbound-rtp', kind: 'video', packetsReceived: 100, packetsLost: 2, bytesReceived: 100_000, jitterBufferDelay: 1.0, jitterBufferEmittedCount: 50 }
    const getStats = vi.fn(async () => new Map<string, object>([['v', video]]))
    const now = vi.spyOn(performance, 'now')
    Object.assign(realtime, { pc: { getStats }, started: true })
    try {
      now.mockReturnValue(10_000)
      const first = await realtime.report()
      expect(first).toMatchObject({ measured: false, intervalMs: 0, packetsLost: 0, packetsReceived: 0, emittedFrames: 0 })

      Object.assign(video, { packetsReceived: 136, packetsLost: 6, bytesReceived: 220_000, jitterBufferDelay: 6.0, jitterBufferEmittedCount: 70 })
      now.mockReturnValue(11_000)
      const second = await realtime.report()
      expect(second).toMatchObject({ measured: true, intervalMs: 1000, packetsLost: 4, packetsReceived: 36, emittedFrames: 20 })
      expect(second?.lossPermille).toBeCloseTo(100, 1)
      expect(second?.jitterBufferMs).toBeCloseTo(250, 1)
    } finally {
      now.mockRestore()
    }
  })
})
