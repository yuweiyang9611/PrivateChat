import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { RealtimeSession, pullRetryDelayMs, type PulledTrack, type Signaling } from './RealtimeSession'

/** 只够订阅对账用的假连接：不协商（假信令从不要求立即重新协商），只有状态和事件 */
class FakePeerConnection {
  connectionState = 'new'
  iceGatheringState = 'complete'
  signalingState = 'stable'
  addEventListener(): void {}
  removeEventListener(): void {}
  close(): void {}
}

describe('pullRetryDelayMs', () => {
  it('第一次 300、第二次 700、之后 1500，快速重试用完后 10 秒', () => {
    expect([1, 2, 3, 4, 7, 8, 9, 50].map(pullRetryDelayMs)).toEqual([300, 700, 1500, 1500, 1500, 10_000, 10_000, 10_000])
  })
})

describe('RealtimeSession 订阅重试', () => {
  /** 每次 pull 请求发出的时刻（假时钟）和请求的轨道 */
  let pulls: { at: number; names: string[] }[]
  /** 轨道名 → 还要拉不到几次 */
  let notReady: Record<string, number>
  let retries: number[]
  let lost: string[]

  const signaling: Signaling = {
    publish: async () => { throw new Error('not used') },
    unpublish: async () => ({ answer: null }),
    pull: async (tracks) => {
      pulls.push({ at: Date.now(), names: tracks.map((t) => t.trackName) })
      return {
        requiresImmediateRenegotiation: false,
        offer: null,
        tracks: tracks.map((t): PulledTrack => {
          const left = notReady[t.trackName] ?? 0
          if (left > 0) notReady[t.trackName] = left - 1
          return { participantId: t.participantId, trackName: t.trackName, kind: 'Audio', mid: left > 0 ? null : `mid-${t.trackName}`, errorCode: left > 0 ? 'not_ready' : null }
        }),
      }
    },
    renegotiate: async () => undefined,
    closePulled: async () => undefined,
  }

  const open = () => new RealtimeSession([], signaling, {
    onRemoteTrack: () => undefined,
    onRemoteTrackGone: () => undefined,
    onConnectionLost: (reason, connection) => { lost.push(`${reason}/${connection}`) },
    onPullRetry: (attempts) => { retries.push(attempts) },
  })
  const ref = (trackName: string) => ({ participantId: 'p-dad', trackName, kind: 'Audio' as const })

  beforeEach(() => {
    vi.useFakeTimers({ now: 0 })
    vi.stubGlobal('RTCPeerConnection', FakePeerConnection)
    pulls = []
    notReady = {}
    retries = []
    lost = []
  })

  afterEach(() => {
    vi.unstubAllGlobals()
    vi.useRealTimers()
  })

  it('拉不到时按 300、700、1500… 的间隔重试，第 8 次起每 10 秒', async () => {
    notReady = { a: 100 }
    const s = open()
    s.setSubscriptions([ref('a')])
    await vi.advanceTimersByTimeAsync(0)
    await vi.advanceTimersByTimeAsync(300 + 700 + 1500 * 5 + 10_000 + 10_000)
    expect(pulls.map((p) => p.at)).toEqual([0, 300, 1000, 2500, 4000, 5500, 7000, 8500, 18_500, 28_500])
    expect(retries).toEqual([1, 2, 3, 4, 5, 6, 7, 8, 9, 10])
    expect(lost).toEqual([])
    s.close()
  })

  it('拉到了就停；之后新增的轨道重新从 300 毫秒开始', async () => {
    notReady = { a: 2 }
    const s = open()
    s.setSubscriptions([ref('a')])
    await vi.advanceTimersByTimeAsync(0)
    await vi.advanceTimersByTimeAsync(5000)
    expect(pulls.map((p) => [p.at, p.names])).toEqual([[0, ['a']], [300, ['a']], [1000, ['a']]])

    notReady.b = 1
    vi.setSystemTime(10_000)
    s.setSubscriptions([ref('a'), ref('b')])
    await vi.advanceTimersByTimeAsync(0)
    await vi.advanceTimersByTimeAsync(5000)
    expect(pulls.slice(3).map((p) => [p.at, p.names])).toEqual([[10_000, ['b']], [10_300, ['b']]])
    expect(retries).toEqual([1, 2, 1])
    s.close()
  })

  it('新会话（重连后）从 300 毫秒重新开始', async () => {
    notReady = { a: 3 }
    const first = open()
    first.setSubscriptions([ref('a')])
    await vi.advanceTimersByTimeAsync(0)
    await vi.advanceTimersByTimeAsync(1000)
    first.close()
    expect(retries).toEqual([1, 2, 3])

    notReady = { a: 1 }
    vi.setSystemTime(20_000)
    pulls = []
    const second = open()
    second.setSubscriptions([ref('a')])
    await vi.advanceTimersByTimeAsync(0)
    await vi.advanceTimersByTimeAsync(5000)
    expect(pulls.map((p) => p.at)).toEqual([20_000, 20_300])
    second.close()
  })

  it('关闭后不再重试', async () => {
    notReady = { a: 100 }
    const s = open()
    s.setSubscriptions([ref('a')])
    await vi.advanceTimersByTimeAsync(0)
    s.close()
    await vi.advanceTimersByTimeAsync(60_000)
    expect(pulls).toHaveLength(1)
  })
})

describe('RealtimeSession 遥测', () => {
  /** 能改状态、能派发 connectionstatechange 的假连接；按建出来的顺序：先发布、后订阅 */
  class StatefulPeerConnection {
    static made: StatefulPeerConnection[] = []
    connectionState = 'new'
    iceGatheringState = 'complete'
    signalingState = 'stable'
    statsError = false
    private readonly listeners: (() => void)[] = []
    constructor() { StatefulPeerConnection.made.push(this) }
    addEventListener(type: string, cb: () => void): void { if (type === 'connectionstatechange') this.listeners.push(cb) }
    removeEventListener(): void {}
    close(): void {}
    async getStats(): Promise<Map<string, unknown>> {
      if (this.statsError) throw new Error('boom')
      return new Map([['T1', { id: 'T1', type: 'transport' }]])
    }
    set(state: string): void {
      this.connectionState = state
      for (const cb of this.listeners) cb()
    }
  }

  const signaling: Signaling = {
    publish: async () => { throw new Error('not used') },
    unpublish: async () => ({ answer: null }),
    pull: async (tracks) => ({
      requiresImmediateRenegotiation: false, offer: null,
      tracks: tracks.map((t): PulledTrack => ({ participantId: t.participantId, trackName: t.trackName, kind: 'Audio', mid: `mid-${t.trackName}`, errorCode: null })),
    }),
    renegotiate: async () => undefined,
    closePulled: async () => undefined,
  }

  let log: string[]
  const open = (throwing = false) => {
    const s = new RealtimeSession([], signaling, {
      onRemoteTrack: () => undefined,
      onRemoteTrackGone: () => undefined,
      onConnectionLost: (reason, connection) => { log.push(`lost ${reason}/${connection}`) },
      onFirstConnected: (c) => { log.push(`first ${c}`) },
      onDisconnectEpisode: (e) => {
        log.push(`episode ${e.connection} ${e.recovered} ${e.durationMs}`)
        if (throwing) throw new Error('telemetry exploded')
      },
    })
    const [pub, sub] = StatefulPeerConnection.made.slice(-2) as [StatefulPeerConnection, StatefulPeerConnection]
    return { s, pub, sub }
  }

  beforeEach(() => {
    vi.useFakeTimers({ now: 0 })
    vi.stubGlobal('RTCPeerConnection', StatefulPeerConnection)
    StatefulPeerConnection.made = []
    log = []
  })

  afterEach(() => {
    vi.unstubAllGlobals()
    vi.useRealTimers()
  })

  it('第一次连通各报一次；宽限期内自己好了的断开记成 recovered，不重连', async () => {
    const { s, pub, sub } = open()
    pub.set('connected')
    sub.set('connected')
    sub.set('disconnected')
    await vi.advanceTimersByTimeAsync(2000)
    sub.set('connected')
    pub.set('connected')
    await vi.advanceTimersByTimeAsync(10_000)
    expect(log).toEqual(['first publish', 'first subscribe', 'episode subscribe true 2000'])
    s.close()
  })

  it('宽限期到了还没好：先记一段没好的断开，再照旧整体重连（宽限 5 秒不变）', async () => {
    const { s, pub } = open()
    pub.set('connected')
    pub.set('disconnected')
    await vi.advanceTimersByTimeAsync(4999)
    expect(log).toEqual(['first publish'])
    await vi.advanceTimersByTimeAsync(1)
    expect(log).toEqual(['first publish', 'episode publish false 5000', 'lost ice-disconnected/publish'])
    s.close()
    expect(log).toHaveLength(3)
  })

  it('断开后转成 failed、或者连接被关掉：都记成没好', async () => {
    const a = open()
    a.sub.set('connected')
    a.sub.set('disconnected')
    await vi.advanceTimersByTimeAsync(800)
    a.sub.set('failed')
    expect(log).toEqual(['first subscribe', 'episode subscribe false 800', 'lost ice-failed/subscribe'])
    a.s.close()

    log = []
    const b = open()
    b.pub.set('disconnected')
    await vi.advanceTimersByTimeAsync(1200)
    b.s.close()
    await vi.advanceTimersByTimeAsync(10_000)
    expect(log).toEqual(['episode publish false 1200'])
  })

  it('遥测回调抛错不影响重连', async () => {
    const { s, pub } = open(true)
    pub.set('disconnected')
    await vi.advanceTimersByTimeAsync(5000)
    expect(log).toEqual(['episode publish false 5000', 'lost ice-disconnected/publish'])
    s.close()
  })

  it('stats：两条连接的统计和 mid 对照；拿不到的那条是 null，不抛错', async () => {
    const { s, pub, sub } = open()
    s.setSubscriptions([{ participantId: 'p-dad', trackName: 'a', kind: 'Audio' }])
    await vi.advanceTimersByTimeAsync(0)
    sub.statsError = true
    sub.connectionState = 'disconnected'
    const st = await s.stats()
    expect(st.pub).toBeInstanceOf(Map)
    expect(st.sub).toBeNull()
    expect([...st.subKinds]).toEqual([['mid-a', 'Audio']])
    expect([...st.pubKinds]).toEqual([])
    expect(st.disconnected).toEqual({ publish: false, subscribe: true })
    expect(s.disconnected()).toEqual({ publish: false, subscribe: true })
    pub.statsError = false
    s.close()
    expect(await s.stats()).toMatchObject({ pub: null, sub: null })
  })
})
