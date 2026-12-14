// 共享屏幕的画质档位：限制算得对不对、发布和中途切换时真的交给了浏览器，旧浏览器退回只限码率。
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { RealtimeSession, type Signaling } from './RealtimeSession'
import { setScreenFrameRate } from './media'
import { loadScreenQuality, saveScreenQuality, screenEncoding } from './screenQuality'

const track = (kind: string, width?: number, height?: number): MediaStreamTrack =>
  ({ kind, getSettings: () => ({ width, height }) }) as unknown as MediaStreamTrack

describe('screenEncoding', () => {
  it.each([
    ['weak', 500_000, 10, 2, 960, 540],
    ['smooth', 1_000_000, 15, 1.5, 1280, 720],
    ['clear', 2_500_000, 30, 1, 1920, 1080],
  ] as const)('%s 档：码率、帧率、分辨率都有上限', (quality, maxBitrate, maxFramerate, by, maxWidth, maxHeight) => {
    expect(screenEncoding(quality, { width: 1920, height: 1080 })).toEqual({
      maxBitrate, maxFramerate, scaleResolutionDownBy: by, scaleResolutionDownTo: { maxWidth, maxHeight },
    })
  })

  it('只缩不放；竖屏按长边短边算；16:10 按更紧的一边算；拿不到大小时不缩', () => {
    expect(screenEncoding('weak', { width: 640, height: 400 }).scaleResolutionDownBy).toBe(1)
    expect(screenEncoding('weak', { width: 1080, height: 1920 }).scaleResolutionDownBy).toBe(2)
    expect(screenEncoding('weak', { width: 1920, height: 1200 }).scaleResolutionDownBy).toBeCloseTo(1200 / 540)
    expect(screenEncoding('clear', { width: 3840, height: 2160 }).scaleResolutionDownBy).toBe(2)
    expect(screenEncoding('weak').scaleResolutionDownBy).toBe(1)
  })
})

describe('记住选的档位', () => {
  beforeEach(() => localStorage.clear())
  afterEach(() => vi.restoreAllMocks())

  it('没选过、存的值不认得、读写 localStorage 抛错：都是清晰；选过就用选的', () => {
    expect(loadScreenQuality()).toBe('clear')
    localStorage.setItem('calls.screenQuality', 'constructor')
    expect(loadScreenQuality()).toBe('clear')
    saveScreenQuality('weak')
    expect(loadScreenQuality()).toBe('weak')
    vi.spyOn(Storage.prototype, 'getItem').mockImplementation(() => { throw new Error('blocked') })
    vi.spyOn(Storage.prototype, 'setItem').mockImplementation(() => { throw new Error('blocked') })
    expect(() => saveScreenQuality('smooth')).not.toThrow()
    expect(loadScreenQuality()).toBe('clear')
  })
})

describe('setScreenFrameRate', () => {
  it('只改帧率；浏览器不支持或拒绝时不抛错', async () => {
    const applyConstraints = vi.fn(async () => undefined)
    await setScreenFrameRate({ applyConstraints } as unknown as MediaStreamTrack, 10)
    expect(applyConstraints).toHaveBeenCalledWith({ frameRate: { ideal: 10, max: 10 } })
    await expect(setScreenFrameRate({ applyConstraints: async () => { throw new Error('no') } } as unknown as MediaStreamTrack, 10)).resolves.toBeUndefined()
    await expect(setScreenFrameRate({} as MediaStreamTrack, 10)).resolves.toBeUndefined()
  })
})

describe('RealtimeSession 的共享画质', () => {
  type Encoding = Record<string, unknown>
  interface FakeSender { track: MediaStreamTrack; params: { transactionId: string; encodings?: Encoding[] }; sets: Encoding[][]; getParameters(): unknown; setParameters(p: { encodings: Encoding[] }): Promise<void> }
  let added: { kind: string; encodings: Encoding[] | undefined; sender: FakeSender }[]
  /** 旧浏览器：见到不认识的参数就拒绝 */
  let onlyBitrate: boolean
  let refuse: boolean
  let offers: number
  let order: string[]
  let holdPublish: Promise<void> | null

  const check = (encodings: Encoding[] | undefined): void => {
    if (refuse || (onlyBitrate && encodings?.some((e) => Object.keys(e).some((k) => k !== 'maxBitrate')))) throw new TypeError('unsupported')
  }
  class FakePeerConnection {
    connectionState = 'new'
    iceGatheringState = 'complete'
    signalingState = 'stable'
    localDescription = { type: 'offer', sdp: 'v=0' }
    addEventListener(): void {}
    removeEventListener(): void {}
    close(): void {}
    async createOffer() { offers++; return { type: 'offer', sdp: 'v=0' } }
    async setLocalDescription(): Promise<void> {}
    async setRemoteDescription(): Promise<void> {}
    addTransceiver(t: MediaStreamTrack, init: { sendEncodings?: Encoding[] }) {
      check(init.sendEncodings)
      const sender: FakeSender = {
        track: t, params: { transactionId: 'tx', encodings: init.sendEncodings ?? [{}] }, sets: [],
        getParameters() { return { ...sender.params, encodings: sender.params.encodings?.map((e) => ({ ...e })) } },
        async setParameters(p) {
          check(p.encodings)
          order.push('set')
          sender.sets.push(p.encodings)
          sender.params = { ...sender.params, encodings: p.encodings }
        },
      }
      added.push({ kind: t.kind, encodings: init.sendEncodings, sender })
      return { mid: String(added.length - 1), sender, stop: () => undefined }
    }
  }
  const signaling = {
    publish: async (_offer: unknown, tracks: { mid: string; kind: string }[]) => {
      await holdPublish
      order.push('published')
      return { answer: { type: 'answer', sdp: 'v=0' }, tracks: tracks.map((t) => ({ ...t, trackName: `t-${t.mid}` })) }
    },
    unpublish: async () => ({ answer: null }),
  } as unknown as Signaling
  const open = () => new RealtimeSession([], signaling, { onRemoteTrack: () => undefined, onRemoteTrackGone: () => undefined, onConnectionLost: () => undefined })

  beforeEach(() => {
    vi.stubGlobal('RTCPeerConnection', FakePeerConnection)
    added = []
    order = []
    onlyBitrate = refuse = false
    offers = 0
    holdPublish = null
  })
  afterEach(() => vi.unstubAllGlobals())

  it('弱网档发布：画面限到 540p / 10 帧 / 500 kbps，说话的声音优先，摄像头和电脑声音的上限不变', async () => {
    const s = open()
    await s.publish([
      { kind: 'Audio', track: track('audio') }, { kind: 'Video', track: track('video', 1280, 720) },
      { kind: 'Screen', track: track('video', 1920, 1080), quality: 'weak' }, { kind: 'ScreenAudio', track: track('audio') },
    ])
    expect(added.map((a) => a.encodings)).toEqual([
      [{ priority: 'high' }],
      [{ maxBitrate: 1_200_000 }],
      [{ maxBitrate: 500_000, maxFramerate: 10, scaleResolutionDownBy: 2, scaleResolutionDownTo: { maxWidth: 960, maxHeight: 540 } }],
      [{ maxBitrate: 96_000 }],
    ])
  })

  it('不写档位就是清晰', async () => {
    const s = open()
    await s.publish([{ kind: 'Screen', track: track('video', 1920, 1080) }])
    expect(added[0]!.encodings![0]).toMatchObject({ maxBitrate: 2_500_000, maxFramerate: 30, scaleResolutionDownBy: 1 })
  })

  it('正在共享时来回切：只改屏幕那条的发送参数，不重新协商，别的参数留着', async () => {
    const s = open()
    await s.publish([{ kind: 'Audio', track: track('audio') }, { kind: 'Screen', track: track('video', 1920, 1080) }])
    const screen = added[1]!.sender
    screen.params.encodings![0]!.active = true
    expect(await s.setScreenQuality('weak')).toBe(true)
    expect(await s.setScreenQuality('clear')).toBe(true)
    expect(screen.sets.map((e) => e[0])).toMatchObject([
      { active: true, maxBitrate: 500_000, maxFramerate: 10, scaleResolutionDownBy: 2 },
      { active: true, maxBitrate: 2_500_000, maxFramerate: 30, scaleResolutionDownBy: 1 },
    ])
    expect(screen.params.transactionId).toBe('tx')
    expect(added[0]!.sender.sets).toEqual([])
    expect(offers).toBe(1)
  })

  it('弱网上发布还没完成就换档：排在发布后面，不会落空', async () => {
    let release!: () => void
    holdPublish = new Promise((r) => { release = r })
    const s = open()
    const publishing = s.publish([{ kind: 'Screen', track: track('video', 1920, 1080) }])
    const switching = s.setScreenQuality('weak')
    release()
    await publishing
    expect(await switching).toBe(true)
    expect(order).toEqual(['published', 'set'])
  })

  it('没在共享：返回 false，什么都不动', async () => {
    const s = open()
    await s.publish([{ kind: 'Audio', track: track('audio') }])
    expect(await s.setScreenQuality('weak')).toBe(false)
    expect(added[0]!.sender.sets).toEqual([])
  })

  it('旧浏览器不认新参数：发布、切换都退回只限码率，语音照常', async () => {
    onlyBitrate = true
    const s = open()
    await s.publish([{ kind: 'Audio', track: track('audio') }, { kind: 'Screen', track: track('video', 1920, 1080), quality: 'smooth' }])
    expect(added.map((a) => a.encodings)).toEqual([undefined, [{ maxBitrate: 1_000_000 }]])
    expect(await s.setScreenQuality('weak')).toBe(true)
    expect(added[1]!.sender.sets).toEqual([[{ maxBitrate: 500_000 }]])
  })

  it('连码率都改不了：抛错，由上层退回原来的档位', async () => {
    const s = open()
    await s.publish([{ kind: 'Screen', track: track('video', 1920, 1080) }])
    refuse = true
    await expect(s.setScreenQuality('weak')).rejects.toThrow('unsupported')
  })
})
