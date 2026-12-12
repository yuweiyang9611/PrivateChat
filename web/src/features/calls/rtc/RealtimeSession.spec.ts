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
