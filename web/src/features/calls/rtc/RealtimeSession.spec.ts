import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { RealtimeSession, SignalingError, pullRetryDelayMs, type IceServerConfig, type PulledTrack, type Signaling } from './RealtimeSession'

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

describe('RealtimeSession 订阅侧单独重建', () => {
  /** 能协商、能改状态、能派发 track 的假连接；按建出来的顺序：发布、订阅、（重建后的）新订阅… */
  class RepairPeerConnection {
    static made: RepairPeerConnection[] = []
    connectionState = 'new'
    iceGatheringState = 'complete'
    signalingState = 'stable'
    localDescription: { type: string; sdp: string } | null = null
    closed = false
    statsHold: Promise<void> | null = null
    readonly config: RTCConfiguration
    private readonly listeners = new Map<string, ((e?: unknown) => void)[]>()
    constructor(config: RTCConfiguration) {
      this.config = config
      RepairPeerConnection.made.push(this)
    }
    addEventListener(type: string, cb: (e?: unknown) => void): void { this.listeners.set(type, [...(this.listeners.get(type) ?? []), cb]) }
    removeEventListener(): void {}
    // 和浏览器一样：close() 只改状态，不派发 connectionstatechange
    close(): void { this.closed = true; this.connectionState = 'closed' }
    async setRemoteDescription(): Promise<void> {}
    async createAnswer(): Promise<{ type: string; sdp: string }> { return { type: 'answer', sdp: 'v=0' } }
    async setLocalDescription(d: { type: string; sdp: string }): Promise<void> { this.localDescription = d }
    async getStats(): Promise<Map<string, unknown>> {
      await this.statsHold
      return new Map([['T1', { id: 'T1', type: 'transport' }]])
    }
    set(state: string): void {
      this.connectionState = state
      for (const cb of this.listeners.get('connectionstatechange') ?? []) cb()
    }
    track(mid: string, track: unknown): void {
      for (const cb of this.listeners.get('track') ?? []) cb({ transceiver: { mid }, track })
    }
  }

  interface Deferred<T> { promise: Promise<T>; resolve(v: T): void; reject(e: unknown): void }
  const deferred = <T>(): Deferred<T> => {
    let resolve!: (v: T) => void
    let reject!: (e: unknown) => void
    const promise = new Promise<T>((a, b) => { resolve = a; reject = b })
    return { promise, resolve, reject }
  }

  let log: string[]
  let pulls: { gen: number | null | undefined; names: string[] }[]
  let renegotiations: (number | null | undefined)[]
  let resets: number[]
  let reset: Deferred<{ pullGeneration: number; iceServers: IceServerConfig[] }>
  /** 设了就让下一次 pull 卡在这里（模拟旧代还在路上的请求） */
  let pullHold: Deferred<void> | null

  const signaling = (withReset = true): Signaling => ({
    publish: async () => { throw new Error('not used') },
    unpublish: async () => ({ answer: null }),
    pull: async (tracks, gen) => {
      pulls.push({ gen, names: tracks.map((t) => t.trackName) })
      const hold = pullHold
      pullHold = null
      if (hold) await hold.promise
      return {
        requiresImmediateRenegotiation: true,
        offer: { type: 'offer', sdp: 'v=0' },
        tracks: tracks.map((t): PulledTrack => ({ participantId: t.participantId, trackName: t.trackName, kind: 'Audio', mid: `mid-${t.trackName}`, errorCode: null })),
      }
    },
    renegotiate: async (_answer, gen) => { renegotiations.push(gen) },
    closePulled: async () => undefined,
    ...(withReset ? { resetPull: (gen: number) => { resets.push(gen); return reset.promise } } : {}),
  })

  const ref = (trackName: string) => ({ participantId: 'p-dad', trackName, kind: 'Audio' as const })

  /** 建好会话：发布、订阅都连通，订阅着 a */
  const open = async (options: { pullGeneration?: number | null; withReset?: boolean; wanted?: string[] } = { pullGeneration: 0 }) => {
    const s = new RealtimeSession([{ urls: ['stun:old'] }], signaling(options.withReset ?? true), {
      onRemoteTrack: (r, t) => { log.push(`track ${r.trackName} ${String(t)}`) },
      onRemoteTrackGone: (r) => { log.push(`gone ${r.trackName}`) },
      onConnectionLost: (reason, connection) => { log.push(`lost ${reason}/${connection}`) },
      onFirstConnected: (c) => { log.push(`first ${c}`) },
      onState: (st) => { log.push(`state ${st}`) },
      onSubscriberRepairStart: (reason) => { log.push(`repair ${reason}`) },
      onSubscriberRepairEnd: (outcome) => { log.push(`repaired ${outcome}`) },
    }, { pullGeneration: options.pullGeneration })
    const [pub, sub] = RepairPeerConnection.made.slice(-2) as [RepairPeerConnection, RepairPeerConnection]
    s.setSubscriptions((options.wanted ?? ['a']).map(ref))
    await vi.advanceTimersByTimeAsync(0)
    pub.set('connected')
    sub.set('connected')
    sub.track('mid-a', 'OLD-A')
    log = []
    return { s, pub, sub }
  }
  const newest = () => RepairPeerConnection.made.at(-1)!

  beforeEach(() => {
    vi.useFakeTimers({ now: 0 })
    vi.stubGlobal('RTCPeerConnection', RepairPeerConnection)
    RepairPeerConnection.made = []
    log = []
    pulls = []
    renegotiations = []
    resets = []
    reset = deferred()
    pullHold = null
  })

  afterEach(() => {
    vi.unstubAllGlobals()
    vi.useRealTimers()
  })

  it('订阅那条 ICE 失败、发布那条好好的：只换订阅连接，按最新的想收的轨道、带新代号重新拉，不整体重连', async () => {
    const { s, pub, sub } = await open()
    expect(s.subGeneration).toBe(0)
    sub.set('failed')
    expect(sub.closed).toBe(true)
    expect(pub.closed).toBe(false)
    expect(log).toEqual(['repair ice-failed', 'gone a', 'state unstable'])
    expect(resets).toEqual([0])

    // 等服务器换会话期间对方又发布了 b：换好后一起拉
    s.setSubscriptions([ref('a'), ref('b')])
    await vi.advanceTimersByTimeAsync(0)
    expect(pulls.slice(1)).toEqual([])
    reset.resolve({ pullGeneration: 1, iceServers: [{ urls: ['turn:new'], username: 'u', credential: 'c' }] })
    await vi.advanceTimersByTimeAsync(0)
    const fresh = newest()
    expect(fresh).not.toBe(sub)
    expect(fresh.config.iceServers).toEqual([{ urls: ['turn:new'], username: 'u', credential: 'c' }])
    expect(s.subGeneration).toBe(1)
    expect(pulls.slice(1)).toEqual([{ gen: 1, names: ['a', 'b'] }])
    expect(renegotiations).toEqual([0, 1])

    // 旧连接迟到的轨道不交出去；新连接上的交出去
    sub.track('mid-a', 'LATE-OLD-A')
    fresh.track('mid-a', 'NEW-A')
    fresh.set('connected')
    expect(log.slice(3)).toEqual(['track a NEW-A', 'first subscribe', 'repaired ok', 'state connected'])

    // 超时计时器已经撤了
    await vi.advanceTimersByTimeAsync(60_000)
    expect(log.filter((l) => l.startsWith('lost'))).toEqual([])
    s.close()
  })

  it('断开宽限照旧 5 秒，到期才单独重建；对端关了传输也单独重建', async () => {
    const a = await open()
    a.sub.set('disconnected')
    await vi.advanceTimersByTimeAsync(4999)
    expect(log).toEqual(['state unstable'])
    await vi.advanceTimersByTimeAsync(1)
    expect(log).toEqual(['state unstable', 'repair ice-disconnected', 'gone a'])
    a.s.close()

    const b = await open()
    b.sub.set('closed')
    expect(log).toEqual(['repair transport-closed', 'gone a', 'state unstable'])
    b.s.close()
  })

  it.each([
    ['服务器没开（没有代号）', { pullGeneration: null }, null],
    ['服务器没开（JoinResponse 里没这个字段）', {}, null],
    ['代号不是 0 起的整数', { pullGeneration: -1 }, null],
    ['信令不会单独重建', { pullGeneration: 0, withReset: false }, 0],
  ])('%s：订阅断了照旧整体重连', async (_name, options, gen) => {
    const { s, sub } = await open(options)
    expect(pulls[0]!.gen ?? null).toBe(gen)
    sub.set('failed')
    expect(log).toEqual(['lost ice-failed/subscribe', 'state unstable'])
    expect(resets).toEqual([])
    s.close()
  })

  it('发布那条不是 connected、订阅那条没连通过、或者没有想收的：都整体重连', async () => {
    const a = await open()
    a.pub.set('disconnected')
    log = []
    a.sub.set('failed')
    expect(log[0]).toBe('lost ice-failed/subscribe')
    a.s.close()

    const s = new RealtimeSession([], signaling(), { onRemoteTrack: () => undefined, onRemoteTrackGone: () => undefined, onConnectionLost: (r, c) => { log.push(`lost ${r}/${c}`) } }, { pullGeneration: 0 })
    const [pub, sub] = RepairPeerConnection.made.slice(-2) as [RepairPeerConnection, RepairPeerConnection]
    s.setSubscriptions([ref('a')])
    await vi.advanceTimersByTimeAsync(0)
    pub.set('connected')
    log = []
    sub.set('failed')
    expect(log).toEqual(['lost ice-failed/subscribe'])
    s.close()

    const c = await open({ pullGeneration: 0, wanted: ['a'] })
    c.s.setSubscriptions([])
    await vi.advanceTimersByTimeAsync(0)
    log = []
    c.sub.set('failed')
    expect(log[0]).toBe('lost ice-failed/subscribe')
    c.s.close()
    expect(resets).toEqual([])
  })

  it.each([409, 410, 404, 0])('服务器拒绝换会话（%i）：先报没成，再整体重连', async (status) => {
    const { s } = await open()
    newest().set('failed')
    reset.reject(new SignalingError(status, 'no'))
    await vi.advanceTimersByTimeAsync(0)
    expect(log).toEqual(['repair ice-failed', 'gone a', 'state unstable', 'repaired fallback', 'lost ice-failed/subscribe'])
    s.close()
  })

  it.each([0, 2])('reset 返回旧代或跳过代号（%i）不能拿来拉流', async pullGeneration => {
    const { s } = await open()
    newest().set('failed')
    reset.resolve({ pullGeneration, iceServers: [] })
    await vi.advanceTimersByTimeAsync(0)
    expect(log.slice(-2)).toEqual(['repaired fallback', 'lost ice-failed/subscribe'])
    s.close()
  })

  it('6 秒内新的订阅连接没连通：整体重连', async () => {
    const { s } = await open()
    newest().set('failed')
    reset.resolve({ pullGeneration: 1, iceServers: [] })
    await vi.advanceTimersByTimeAsync(5999)
    expect(log.filter((l) => l.startsWith('lost'))).toEqual([])
    await vi.advanceTimersByTimeAsync(1)
    expect(log.slice(-2)).toEqual(['repaired fallback', 'lost ice-failed/subscribe'])
    s.close()
  })

  it('重建当中发布那条也断了：不等宽限，立刻整体重连', async () => {
    const { s, pub } = await open()
    newest().set('failed')
    pub.set('disconnected')
    expect(log.slice(-2)).toEqual(['repaired fallback', 'lost ice-disconnected/publish'])
    // 之后服务器的回应、计时器都不再有动静
    reset.resolve({ pullGeneration: 1, iceServers: [] })
    await vi.advanceTimersByTimeAsync(10_000)
    expect(log.filter((l) => l.startsWith('lost'))).toHaveLength(1)
    expect(RepairPeerConnection.made).toHaveLength(2)
    s.close()
  })

  it('新的订阅连接又断了：整体重连；单独重建成功后再断，也整体重连（一个会话只单独重建一次）', async () => {
    const a = await open()
    newest().set('failed')
    reset.resolve({ pullGeneration: 1, iceServers: [] })
    await vi.advanceTimersByTimeAsync(0)
    newest().set('disconnected')
    expect(log.slice(-2)).toEqual(['repaired fallback', 'lost ice-disconnected/subscribe'])
    a.s.close()

    reset = deferred()
    const b = await open()
    newest().set('failed')
    reset.resolve({ pullGeneration: 1, iceServers: [] })
    await vi.advanceTimersByTimeAsync(0)
    newest().set('connected')
    log = []
    newest().set('failed')
    expect(log).toEqual(['lost ice-failed/subscribe', 'state unstable'])
    b.s.close()
  })

  it('旧代还在路上的拉取晚回来（成功或被服务器按代号拒绝）：不登记、不报错、不重连', async () => {
    for (const outcome of ['ok', 'rejected'] as const) {
      const { s, sub } = await open()
      const hold = deferred<void>()
      pullHold = hold
      s.setSubscriptions([ref('a'), ref('b')])
      await vi.advanceTimersByTimeAsync(0)
      expect(pulls.at(-1)).toEqual({ gen: 0, names: ['b'] })
      sub.set('failed')
      reset.resolve({ pullGeneration: 1, iceServers: [] })
      await vi.advanceTimersByTimeAsync(0)
      // 新代的拉取不被旧连接上卡着的那次挡住
      expect(pulls.at(-1)).toEqual({ gen: 1, names: ['a', 'b'] })
      const before = renegotiations.length
      if (outcome === 'ok') hold.resolve()
      else hold.reject(new SignalingError(409, 'stale generation'))
      await vi.advanceTimersByTimeAsync(0)
      expect(renegotiations.length).toBe(before)
      expect(log.filter((l) => l.startsWith('lost'))).toEqual([])
      newest().set('connected')
      expect(log.at(-2)).toBe('repaired ok')
      s.close()
      reset = deferred()
      log = []
    }
  })

  it('重建当中挂断：不再回调，服务器晚到的回应不建新连接', async () => {
    const { s } = await open()
    newest().set('failed')
    s.close()
    reset.resolve({ pullGeneration: 1, iceServers: [] })
    await vi.advanceTimersByTimeAsync(10_000)
    expect(RepairPeerConnection.made).toHaveLength(2)
    expect(log).toEqual(['repair ice-failed', 'gone a', 'state unstable'])
  })

  it.each(['resetting', 'connecting'])('重建当中（%s）对方都不发了：不等超时，记成取消；之后再要的轨道在新连接上拉', async (phase) => {
    const { s } = await open()
    newest().set('failed')
    if (phase === 'connecting') {
      reset.resolve({ pullGeneration: 1, iceServers: [] })
      await vi.advanceTimersByTimeAsync(0)
    }
    s.setSubscriptions([])
    if (phase === 'resetting') {
      // 还没有新连接：等服务器换好会话再收尾，不能回到已经关掉的旧连接上
      expect(log.filter((l) => l.startsWith('repaired'))).toEqual([])
      reset.resolve({ pullGeneration: 1, iceServers: [] })
      await vi.advanceTimersByTimeAsync(0)
    }
    expect(log.filter((l) => l.startsWith('repaired'))).toEqual(['repaired cancelled'])
    expect(s.subGeneration).toBe(1)
    await vi.advanceTimersByTimeAsync(10_000)
    expect(log.filter((l) => l.startsWith('lost'))).toEqual([])
    s.setSubscriptions([ref('c')])
    await vi.advanceTimersByTimeAsync(0)
    expect(pulls.at(-1)).toEqual({ gen: 1, names: ['c'] })
    expect(RepairPeerConnection.made).toHaveLength(3)
    s.close()
  })

  it('stats：带上订阅代号；采样期间开始重建的，订阅统计和 mid 对照都不要', async () => {
    const { s, sub } = await open()
    expect(await s.stats()).toMatchObject({ subGeneration: 0, subKinds: new Map([['mid-a', 'Audio']]) })

    const hold = deferred<void>()
    sub.statsHold = hold.promise
    const sampling = s.stats()
    sub.set('failed')
    hold.resolve()
    const st = await sampling
    expect(st.sub).toBeNull()
    expect([...st.subKinds]).toEqual([])
    expect(st.pub).toBeInstanceOf(Map)

    // 等服务器换会话期间：不读已经关掉的旧连接
    expect((await s.stats()).sub).toBeNull()
    reset.resolve({ pullGeneration: 1, iceServers: [] })
    await vi.advanceTimersByTimeAsync(0)
    const after = await s.stats()
    expect(after.subGeneration).toBe(1)
    expect(after.sub).toBeInstanceOf(Map)
    s.close()

    const off = await open({ pullGeneration: null })
    expect('subGeneration' in (await off.s.stats())).toBe(false)
    off.s.close()
  })
})
