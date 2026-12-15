import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { RemoteClient } from './RemoteClient'
import type { MeasuredReport } from './RemoteRealtime'
import { ViewerTelemetry } from './viewerTelemetry'
import { DesktopKind, DesktopReason, Features, FrameType, StatusCode, Transport, TransportState, ViewerFeatures } from './protocol'

let paintFast: (video: HTMLVideoElement, mediaMs: number | null, received?: number, rtt?: number) => void
type RealtimeEvents = { first?: () => void; connected?: () => void; stuck?: () => void; failed?: (reason: string, diagnostic?: string, kind?: { code: string; seconds?: number }) => void }
let lastRealtimeEvents: RealtimeEvents | undefined
let realtimeStarts = 0
let nextRealtimeReport: MeasuredReport | null = null
vi.mock('./RemoteRealtime', async (load) => ({
  ...await load<typeof import('./RemoteRealtime')>(),
  RemoteRealtime: class {
    active = false
    constructor(_id: string, paint: typeof paintFast, on?: RealtimeEvents) {
      paintFast = paint
      lastRealtimeEvents = on
    }
    async start() { realtimeStarts++ }
    setAudio() {}
    async report() { return nextRealtimeReport }
    close() {}
  },
}))

class AgentSocket {
  static OPEN = 1
  static current: AgentSocket
  readyState = AgentSocket.OPEN
  transports: number[] = []
  /** 发出去的每一帧（字节） */
  frames: number[][] = []
  onmessage?: (event: { data: string | ArrayBuffer }) => void

  constructor() { AgentSocket.current = this }
  close() {}
  send(frame: Uint8Array) {
    this.frames.push(Array.from(frame))
    if (frame[0] === FrameType.SetTransport) this.transports.push(frame[1]!)
  }
  config(features: number = Features.Realtime) {
    this.onmessage?.({ data: Uint8Array.of(FrameType.VideoConfig, 1, 128, 2, 224, 1, 30, 0, features).buffer })
  }
  fail() {
    this.onmessage?.({ data: Uint8Array.of(FrameType.Transport, TransportState.RealtimeFailed, 0).buffer })
  }
}

let client: RemoteClient
let telemetry: ViewerTelemetry
let agent: AgentSocket
const line = vi.fn()
const desktop = vi.fn()
const desktopSeen = vi.fn()
const cursor = vi.fn()
const quiet = vi.fn()
const lineSuggestion = vi.fn()
function connectBeforeVideoConfig(): void {
  const canvas = document.createElement('canvas')
  Object.defineProperty(canvas, 'getContext', { value: () => ({ drawImage: vi.fn() }) })
  telemetry = new ViewerTelemetry()
  client = new RemoteClient('demo', canvas, { line, desktop, desktopSeen, cursor, quiet, lineSuggestion }, telemetry)
  client.setTransport(true)
  client.connect()
  agent = AgentSocket.current
  agent.onmessage?.({ data: JSON.stringify({ type: 'peer', connected: true }) })
}

beforeEach(() => {
  vi.useFakeTimers()
  Object.defineProperty(HTMLVideoElement.prototype, 'requestVideoFrameCallback', { configurable: true, value: vi.fn() })
  vi.stubGlobal('WebSocket', AgentSocket)
  vi.stubGlobal('RTCPeerConnection', class {})
  connectBeforeVideoConfig()
  agent.config()
})

afterEach(() => {
  client.close()
  vi.unstubAllGlobals()
  Reflect.deleteProperty(HTMLVideoElement.prototype, 'requestVideoFrameCallback')
  vi.restoreAllMocks()
  vi.useRealTimers()
  line.mockClear()
  desktop.mockClear()
  desktopSeen.mockClear()
  cursor.mockClear()
  quiet.mockClear()
  lineSuggestion.mockClear()
  realtimeStarts = 0
  lastRealtimeEvents = undefined
  nextRealtimeReport = null
})

it('收到视频配置或排队解码都不算出图，手动切回中继后实际绘制才记录首帧', () => {
  let output: VideoFrameOutputCallback
  vi.stubGlobal('VideoDecoder', class {
    state = 'configured'
    constructor(init: VideoDecoderInit) { output = init.output }
    configure() {}
    decode() {}
    close() {}
  })
  vi.stubGlobal('EncodedVideoChunk', class {})
  vi.advanceTimersByTime(100)
  agent.fail()
  vi.advanceTimersByTime(300)
  vi.advanceTimersByTime(50)
  client.setTransport(false)
  agent.onmessage?.({ data: Uint8Array.of(FrameType.VideoFrame, 1, 0, 0, 0, 1, 0, 0, 1, 0x67, 0x4d, 0, 0x1f).buffer })
  expect(telemetry.startup.snapshot(performance.now())?.firstFrameLine).toBeNull()
  vi.advanceTimersByTime(12)
  output!({ timestamp: 1000, displayWidth: 640, displayHeight: 480, close() {} } as VideoFrame)
  expect(telemetry.startup.snapshot(performance.now())).toEqual({
    firstFrameLine: 'relay', connectToFirstFrameMs: 462, requestToFirstFrameMs: null,
    attempts: [
      { attempt: 1, totalMs: 100, outcome: 'failed', failureReason: '对方电脑接不上快速线路', publisherWaitMs: 100, pullToFirstFrameMs: null },
      { attempt: 2, totalMs: 50, outcome: 'cancelled', publisherWaitMs: 50, pullToFirstFrameMs: null },
    ],
  })
})

it('快速线路发布就绪开始计拉流时间，画到 canvas 后才完成这次尝试', () => {
  vi.advanceTimersByTime(400)
  agent.onmessage?.({ data: Uint8Array.of(FrameType.Transport, TransportState.Realtime, 1).buffer })
  vi.advanceTimersByTime(125)
  const video = document.createElement('video')
  paintFast(video, null)
  expect(telemetry.startup.snapshot(performance.now())).toMatchObject({
    firstFrameLine: null, attempts: [{ attempt: 1, outcome: 'pending', totalMs: 525, publisherWaitMs: 400, pullToFirstFrameMs: 125 }],
  })
  Object.defineProperties(video, { videoWidth: { value: 640 }, videoHeight: { value: 480 } })
  paintFast(video, null)
  expect(telemetry.startup.snapshot(performance.now())).toMatchObject({
    firstFrameLine: 'realtime', connectToFirstFrameMs: 525,
    attempts: [{ attempt: 1, outcome: 'firstFrame', totalMs: 525, publisherWaitMs: 400, pullToFirstFrameMs: 125 }],
  })
})

it('快速线路的画面达到等待时间后，只有确实发出这一段的回执才通知页面', () => {
  agent.onmessage?.({ data: Uint8Array.of(FrameType.Transport, TransportState.Realtime, 1).buffer })
  const video = document.createElement('video')
  Object.defineProperties(video, { videoWidth: { value: 640 }, videoHeight: { value: 480 } })
  const announce = (epoch: number) => agent.onmessage?.({
    data: Uint8Array.of(FrameType.Desktop, epoch, 0, DesktopKind.SecurePrompt, 11, DesktopReason.None, 20, 0, 0, 0).buffer,
  })
  announce(7)
  const arrival = performance.now()
  paintFast(video, null, arrival + 319, 20)
  expect(desktopSeen).not.toHaveBeenCalled()
  paintFast(video, null, arrival + 320, 20)
  expect(agent.frames.at(-1)).toEqual([FrameType.DesktopSeen, 7, 0])
  expect(desktopSeen).toHaveBeenCalledWith(7)
  announce(8)
  agent.readyState = 3
  paintFast(video, null, arrival + 400, 20)
  expect(desktopSeen).toHaveBeenCalledTimes(1)
})

it('首次接通失败后在 300 毫秒重试，连续失败时延长等待，配置通知和切回页面都不会抢跑', () => {
  expect(agent.transports).toEqual([Transport.Realtime])
  agent.fail()
  vi.advanceTimersByTime(299)
  expect(agent.transports).toHaveLength(1)
  vi.advanceTimersByTime(1)
  expect(agent.transports).toEqual([Transport.Realtime, Transport.Realtime])
  agent.fail()
  vi.advanceTimersByTime(1000)
  agent.config()
  document.dispatchEvent(new Event('visibilitychange'))
  expect(agent.transports).toHaveLength(2)
  vi.advanceTimersByTime(1000)
  expect(agent.transports).toEqual(Array(3).fill(Transport.Realtime))
})

it('退避到期时页面在后台，回到前台才发起一次握手', () => {
  const visibility = vi.spyOn(document, 'visibilityState', 'get').mockReturnValue('hidden')
  agent.fail()
  vi.advanceTimersByTime(1000)
  expect(agent.transports).toHaveLength(1)
  // 没发出去：还是"等着第 1 次重试"，原因也在
  expect(line).toHaveBeenLastCalledWith('connecting', expect.objectContaining({ phase: 'waiting', attempt: 1 }))
  visibility.mockReturnValue('visible')
  document.dispatchEvent(new Event('visibilitychange'))
  agent.config()
  expect(agent.transports).toEqual([Transport.Realtime, Transport.Realtime])
})

it('用户可以提前重试，握手中连点和旧的倒计时都不会再发请求', () => {
  agent.fail()
  client.retryRealtime()
  // 上次的原因留着，换成"正在重新连接"
  expect(line).toHaveBeenLastCalledWith('connecting', expect.objectContaining({ reason: '对方电脑接不上快速线路', phase: 'manual', retrying: true }))
  client.retryRealtime()
  vi.advanceTimersByTime(1000)
  expect(agent.transports).toEqual([Transport.Realtime, Transport.Realtime])
  // 手动重试的这一轮又失败：自动重试从第 1 次重新数
  agent.fail()
  expect(line).toHaveBeenLastCalledWith('connecting', expect.objectContaining({ phase: 'waiting', attempt: 1, max: 5 }))
})

/** 被控端发布好了 → 这边去拉流（之后用 lastRealtimeEvents 模拟出画面 / 失败） */
const published = () => agent.onmessage?.({ data: Uint8Array.of(FrameType.Transport, TransportState.Realtime, 1).buffer })

it('自动重试发出去以后原因不撤（以前 0.3 秒就没了），只从"等着重试"变成"正在重试"；再失败换成新的原因', () => {
  agent.fail()
  expect(line).toHaveBeenLastCalledWith('connecting', {
    reason: '对方电脑接不上快速线路', kind: { code: 'agent' }, retrying: true, phase: 'waiting', attempt: 1, max: 5,
  })
  vi.advanceTimersByTime(299)
  expect(line).toHaveBeenLastCalledWith('connecting', expect.objectContaining({ phase: 'waiting' }))
  vi.advanceTimersByTime(1)
  expect(agent.transports).toHaveLength(2)
  expect(line).toHaveBeenLastCalledWith('connecting', expect.objectContaining({ reason: '对方电脑接不上快速线路', phase: 'trying', attempt: 1, retrying: true }))
  // 握手再久（弱网上十几秒）原因也还在
  vi.advanceTimersByTime(12_000)
  expect(line).toHaveBeenLastCalledWith('connecting', expect.objectContaining({ phase: 'trying', attempt: 1 }))
  published()
  lastRealtimeEvents?.failed?.('收不到对方的数据', undefined, { code: 'noData' })
  expect(line).toHaveBeenLastCalledWith('connecting', {
    reason: '收不到对方的数据', kind: { code: 'noData' }, retrying: true, phase: 'waiting', attempt: 2, max: 5,
  })
})

it('出了画面才把原因清掉；之后再断，自动重试从第 1 次数', () => {
  agent.fail()
  vi.advanceTimersByTime(300)
  published()
  expect(line).toHaveBeenLastCalledWith('connecting', expect.objectContaining({ phase: 'trying' }))
  lastRealtimeEvents?.first?.()
  expect(line.mock.lastCall).toEqual(['realtime', undefined])
  lastRealtimeEvents?.failed?.('很久没有收到画面', undefined, { code: 'noPicture' })
  expect(line).toHaveBeenLastCalledWith('connecting', expect.objectContaining({ reason: '很久没有收到画面', phase: 'waiting', attempt: 1 }))
})

it.each(['切到标准', '对方重新连上'])('%s 时把原因清掉，旧的原因不会再冒出来', (action) => {
  agent.fail()
  vi.advanceTimersByTime(300)
  if (action === '切到标准') {
    client.setTransport(false)
    expect(line.mock.lastCall).toEqual(['relay', undefined])
    client.setTransport(true)
  } else {
    agent.onmessage?.({ data: JSON.stringify({ type: 'peer', connected: true }) })
    agent.config()
  }
  expect(line.mock.lastCall?.[0]).toBe('connecting')
  expect(line.mock.lastCall?.[1]).toBeUndefined()
})

it.each(['切到标准', '关闭会话'])('%s 后取消还在等待的重试', (action) => {
  agent.fail()
  if (action === '切到标准') client.setTransport(false)
  else client.close()
  vi.advanceTimersByTime(30_000)
  document.dispatchEvent(new Event('visibilitychange'))
  expect(agent.transports).toEqual(action === '切到标准' ? [Transport.Realtime, Transport.Relay] : [Transport.Realtime])
})

it('手动改回中继时立即请求关键帧，即使静止的桌面没有继续发画面', () => {
  agent.fail()
  agent.frames.length = 0
  client.setTransport(false)
  const media = agent.frames.filter(frame => frame[0] === FrameType.SetTransport || frame[0] === FrameType.RequestKeyFrame)
  expect(media).toEqual([[FrameType.SetTransport, Transport.Relay], [FrameType.RequestKeyFrame]])
})

it('五次自动重试耗尽后保持快速线路的失败提示，用户可重新开始', () => {
  for (const delay of [300, 2000, 5000, 10000, 15000]) {
    agent.fail()
    vi.advanceTimersByTime(delay)
  }
  agent.fail()
  expect(line).toHaveBeenLastCalledWith('connecting', expect.objectContaining({ retrying: false, phase: 'stopped', max: 5 }))
  vi.advanceTimersByTime(60_000)
  agent.config()
  expect(agent.transports).toEqual(Array(6).fill(Transport.Realtime))
  client.retryRealtime()
  expect(agent.transports).toEqual(Array(7).fill(Transport.Realtime))
  expect(line).toHaveBeenLastCalledWith('connecting', expect.objectContaining({ retrying: true, phase: 'manual' }))
})

it('快速线路没有逐帧显示回调时继续暂停，切回中继重新声明能回执', () => {
  Reflect.deleteProperty(HTMLVideoElement.prototype, 'requestVideoFrameCallback')
  agent.config()
  const last = () => agent.frames.filter(f => f[0] === FrameType.ViewerHello).at(-1)
  expect(last()).toEqual([FrameType.ViewerHello, ViewerFeatures.FollowsDesktop | ViewerFeatures.LocalCursor])
  client.setTransport(false)
  expect(last()).toEqual([FrameType.ViewerHello, ViewerFeatures.FollowsDesktop | ViewerFeatures.AcksDesktop | ViewerFeatures.LocalCursor])
})

it('旧对端的解码回调晚到，不能替新对端确认已经看到画面', () => {
  let output: VideoFrameOutputCallback
  vi.stubGlobal('VideoDecoder', class {
    state = 'configured'
    constructor(init: VideoDecoderInit) { output = init.output }
    configure() {}
    decode() {}
    close() {}
  })
  vi.stubGlobal('EncodedVideoChunk', class {})
  client.setTransport(false)
  agent.onmessage?.({ data: Uint8Array.of(FrameType.VideoFrame, 90, 0, 0, 0, 1, 0, 0, 1, 0x67, 0x4d, 0, 0x1f).buffer })
  agent.onmessage?.({ data: JSON.stringify({ type: 'peer', connected: false }) })
  agent.onmessage?.({ data: JSON.stringify({ type: 'peer', connected: true }) })
  agent.onmessage?.({ data: Uint8Array.of(FrameType.Desktop, 1, 0, DesktopKind.Normal, 11, DesktopReason.None, 10, 0, 0, 0).buffer })
  const close = vi.fn()
  output!({ timestamp: 90000, displayWidth: 640, displayHeight: 480, close } as unknown as VideoFrame)
  expect(close).toHaveBeenCalledOnce()
  expect(agent.frames.some(f => f[0] === FrameType.DesktopSeen)).toBe(false)
})

it('对端每次连上都说一遍这边认得 Desktop 帧（ViewerHello），收到的 Desktop 帧交给页面', () => {
  const hellos = () => agent.frames.filter((f) => f[0] === FrameType.ViewerHello)
  expect(hellos()).toEqual([[FrameType.ViewerHello, ViewerFeatures.FollowsDesktop | ViewerFeatures.AcksDesktop | ViewerFeatures.LocalCursor]])
  agent.onmessage?.({ data: JSON.stringify({ type: 'peer', connected: false }) })
  agent.onmessage?.({ data: JSON.stringify({ type: 'peer', connected: true }) })
  expect(hellos()).toHaveLength(2)
  agent.onmessage?.({ data: Uint8Array.of(FrameType.Desktop, 7, 0, DesktopKind.LockScreen, 0, DesktopReason.NotYet, 0, 0, 0, 0).buffer })
  expect(desktop).toHaveBeenCalledWith({ epoch: 7, kind: DesktopKind.LockScreen, see: false, operate: false, sas: false, fresh: false, reason: DesktopReason.NotYet, fromTimestamp: 0, uac: false })
  // 认出了是 UAC 提示（标志位 4）：页面拿到的也要带着
  agent.onmessage?.({ data: Uint8Array.of(FrameType.Desktop, 8, 0, DesktopKind.SecurePrompt, 1 | 2 | 16, 0, 0, 0, 0, 0).buffer })
  expect(desktop).toHaveBeenLastCalledWith(expect.objectContaining({ epoch: 8, kind: DesktopKind.SecurePrompt, see: true, operate: true, uac: true }))
})

it('不等 VideoConfig 就提前发快速线路请求，收到 config 不重复发；被控端抢先就绪时立刻拉流并在连上后要首帧关键帧', () => {
  client.close()
  connectBeforeVideoConfig()
  expect(agent.transports).toEqual([Transport.Realtime])
  // 被控端在 VideoConfig 之前就把快速线路发布好了：立刻拉流，不再重复发 SetTransport
  agent.onmessage?.({ data: Uint8Array.of(FrameType.Transport, TransportState.Realtime, 1).buffer })
  expect(agent.transports).toEqual([Transport.Realtime])
  expect(realtimeStarts).toBe(1)
  agent.frames.length = 0
  lastRealtimeEvents?.connected?.()
  expect(agent.frames).toEqual([[FrameType.RequestKeyFrame]])
  agent.config()
  expect(agent.transports).toEqual([Transport.Realtime])
})

it('提前请求的等待时间从实际发送算起，收到视频配置继续计时', () => {
  client.close()
  connectBeforeVideoConfig()
  vi.advanceTimersByTime(1500)
  agent.config()
  vi.advanceTimersByTime(500)
  agent.onmessage?.({ data: Uint8Array.of(FrameType.Transport, TransportState.Realtime, 1).buffer })
  expect(telemetry.startup.snapshot(performance.now())?.attempts).toEqual([
    expect.objectContaining({ attempt: 1, publisherWaitMs: 2000, totalMs: 2000 }),
  ])
})

it.each([100, 500])('配置延迟 %d ms，提前收到的失败按退避重试', (configDelay) => {
  client.close()
  connectBeforeVideoConfig()
  line.mockClear()
  vi.advanceTimersByTime(50)
  agent.fail()
  // 还不知道对方支不支持快速线路：原因先记着，不摆出来
  expect(line).not.toHaveBeenCalled()
  vi.advanceTimersByTime(configDelay)
  agent.config()
  // 知道支持了：这时把那次失败的原因摆出来
  expect(line).toHaveBeenCalledWith('connecting', expect.objectContaining({ reason: '对方电脑接不上快速线路', attempt: 1 }))
  if (configDelay < 300) {
    expect(agent.transports).toEqual([Transport.Realtime])
    vi.advanceTimersByTime(300 - configDelay)
  }
  expect(agent.transports).toEqual([Transport.Realtime, Transport.Realtime])
  expect(telemetry.startup.snapshot(performance.now())?.attempts).toEqual([
    expect.objectContaining({ attempt: 1, outcome: 'failed', totalMs: 50 }),
    expect.objectContaining({ attempt: 2, outcome: 'pending' }),
  ])
})

it('旧被控端的配置不支持快速线路，取消提前请求和超时', () => {
  client.close()
  connectBeforeVideoConfig()
  vi.advanceTimersByTime(100)
  agent.config(0)
  vi.advanceTimersByTime(31_000)
  expect(agent.transports).toEqual([Transport.Realtime, Transport.Relay])
  expect(telemetry.startup.snapshot(performance.now())?.attempts).toEqual([
    expect.objectContaining({ attempt: 1, outcome: 'cancelled', totalMs: 100 }),
  ])
})

it('快速线路每段的时长：对面走了、客户端关了都算这一段结束，中间的空档不算进去', () => {
  const env = { browser: 'Edge 158', platform: 'Windows', screenWidth: 1920, screenHeight: 1080, devicePixelRatio: 1, hardwareConcurrency: 8 }
  const segments = () => telemetry.snapshot(performance.now(), env, false).lines?.fastSegmentMs
  // 第一段：出了画面 1 秒，对面走了 60 秒才回来
  agent.onmessage?.({ data: Uint8Array.of(FrameType.Transport, TransportState.Realtime, 1).buffer })
  lastRealtimeEvents?.first?.()
  vi.advanceTimersByTime(1000)
  agent.onmessage?.({ data: JSON.stringify({ type: 'peer', connected: false }) })
  vi.advanceTimersByTime(60_000)
  agent.onmessage?.({ data: JSON.stringify({ type: 'peer', connected: true }) })
  expect(segments()).toMatchObject({ samples: 1, max: 1000 })
  // 第二段：又出了画面 1 秒，然后客户端关了，过 60 秒再看
  agent.config()
  agent.onmessage?.({ data: Uint8Array.of(FrameType.Transport, TransportState.Realtime, 2).buffer })
  lastRealtimeEvents?.first?.()
  vi.advanceTimersByTime(1000)
  client.close()
  vi.advanceTimersByTime(60_000)
  expect(segments()).toMatchObject({ samples: 2, max: 1000 })
})

it('中继连接断了要重连：关闭码记进遥测，不是正常关闭的另外标出', () => {
  const env = { browser: 'Edge 158', platform: 'Windows', screenWidth: 1920, screenHeight: 1080, devicePixelRatio: 1, hardwareConcurrency: 8 }
  ;(agent as unknown as { onclose?: (e: { code: number; wasClean: boolean }) => void }).onclose?.({ code: 1006, wasClean: false })
  expect(telemetry.snapshot(performance.now(), env, false).lines?.relayCloses).toEqual(['1006 非正常'])
})

it('指针的形状、位置交给页面（画面在快速线路上也走中继）；对端换了连接时先说一声作废', () => {
  cursor.mockClear()
  agent.onmessage?.({ data: Uint8Array.of(FrameType.Cursor, 1, 7, 0, 0, 0, 2, 0, 3, 0, 4, 0, 5, 0, 0x89, 0x50).buffer })
  expect(cursor).toHaveBeenLastCalledWith(expect.objectContaining({ type: 'cursorShape', id: 7, hotX: 2, hotY: 3, width: 4, height: 5 }))
  agent.onmessage?.({ data: Uint8Array.of(FrameType.Cursor, 2, 7, 0, 0, 0, 10, 0, 20, 0, 0x80, 0x02, 0xe0, 0x01, 1).buffer })
  expect(cursor).toHaveBeenLastCalledWith({ type: 'cursorPosition', id: 7, x: 10, y: 20, frameWidth: 640, frameHeight: 480, visible: true, inVideo: false })
  agent.onmessage?.({ data: JSON.stringify({ type: 'peer', connected: false }) })
  expect(cursor).toHaveBeenLastCalledWith(null)
})

const ping = () => agent.onmessage?.({ data: Uint8Array.of(FrameType.Ping, 1, 0, 0, 0).buffer })
/** 告诉页面"已静 N 秒"的那些（0 是收起） */
const quietSeconds = () => quiet.mock.calls.map(([s]) => s as number).filter((s) => s > 0)
const quietEnv = { browser: 'Edge 158', platform: 'Windows', screenWidth: 1920, screenHeight: 1080, devicePixelRatio: 1, hardwareConcurrency: 8 }

it('对方连续 5 秒什么都没发过来才告诉页面，之后每秒更新；收到任何一帧就收起；次数和最长一次记进遥测', () => {
  vi.advanceTimersByTime(4999)
  expect(quiet).not.toHaveBeenCalled()
  vi.advanceTimersByTime(1)
  expect(quiet).toHaveBeenLastCalledWith(5)
  vi.advanceTimersByTime(2000)
  expect(quietSeconds()).toEqual([5, 6, 7])
  ping()
  expect(quiet).toHaveBeenLastCalledWith(0)
  // 收到了：重新从 0 数，4 秒不报
  vi.advanceTimersByTime(4000)
  expect(quietSeconds()).toEqual([5, 6, 7])
  expect(telemetry.snapshot(performance.now(), quietEnv, false).quiet).toEqual({ count: 1, longestMs: 7000 })
  // 只是提示：没有因为静了去换线路、重连
  expect(agent.transports).toEqual([Transport.Realtime])
})

it('对方一直在发心跳就不报', () => {
  for (let i = 0; i < 40; i++) {
    vi.advanceTimersByTime(500)
    ping()
  }
  expect(quiet).not.toHaveBeenCalled()
})

it('页面在后台时不算；回到前台重新给足 5 秒，不拿后台那段误报', () => {
  vi.advanceTimersByTime(6000)
  expect(quiet).toHaveBeenLastCalledWith(6)
  const visibility = vi.spyOn(document, 'visibilityState', 'get').mockReturnValue('hidden')
  document.dispatchEvent(new Event('visibilitychange'))
  expect(quiet).toHaveBeenLastCalledWith(0)
  vi.advanceTimersByTime(20_000)
  expect(quietSeconds()).toEqual([5, 6])
  visibility.mockReturnValue('visible')
  document.dispatchEvent(new Event('visibilitychange'))
  vi.advanceTimersByTime(4999)
  expect(quietSeconds()).toEqual([5, 6])
  vi.advanceTimersByTime(1)
  expect(quietSeconds()).toEqual([5, 6, 5])
  expect(telemetry.snapshot(performance.now(), quietEnv, false).quiet).toEqual({ count: 2, longestMs: 6000 })
})

it('对端重新连上时重新给足 5 秒', () => {
  vi.advanceTimersByTime(4000)
  agent.onmessage?.({ data: JSON.stringify({ type: 'peer', connected: true }) })
  vi.advanceTimersByTime(4999)
  expect(quiet).not.toHaveBeenCalled()
  vi.advanceTimersByTime(1)
  expect(quiet).toHaveBeenLastCalledWith(5)
  // 对端走了（等它连上来另有遮罩）：收起，不再数
  agent.onmessage?.({ data: JSON.stringify({ type: 'peer', connected: false }) })
  expect(quiet).toHaveBeenLastCalledWith(0)
  vi.advanceTimersByTime(30_000)
  expect(quietSeconds()).toEqual([5])
})

it('中继断了要重连：收起，不再数', () => {
  vi.advanceTimersByTime(5000)
  expect(quiet).toHaveBeenLastCalledWith(5)
  ;(agent as unknown as { onclose?: (e: { code: number; wasClean: boolean }) => void }).onclose?.({ code: 1006, wasClean: false })
  expect(quiet).toHaveBeenLastCalledWith(0)
  vi.advanceTimersByTime(400)
  expect(quietSeconds()).toEqual([5])
})

it('画面在快速线路上出着时不报（那边自己看收不收得到画面）；快速线路断了、画面回到等待中，从那时起再给足 5 秒', () => {
  published()
  lastRealtimeEvents?.first?.()
  vi.advanceTimersByTime(20_000)
  expect(quiet).not.toHaveBeenCalled()
  lastRealtimeEvents?.failed?.('收不到对方的数据', undefined, { code: 'noData' })
  vi.advanceTimersByTime(4999)
  expect(quiet).not.toHaveBeenCalled()
  vi.advanceTimersByTime(1)
  expect(quiet).toHaveBeenLastCalledWith(5)
})

it('标准线路上也一样算；关掉客户端时正静着的那一段也记进遥测', () => {
  client.setTransport(false)
  expect(line.mock.lastCall?.[0]).toBe('relay')
  vi.advanceTimersByTime(8000)
  expect(quiet).toHaveBeenLastCalledWith(8)
  vi.advanceTimersByTime(500)
  client.close()
  expect(telemetry.snapshot(performance.now(), quietEnv, false).quiet).toEqual({ count: 1, longestMs: 8500 })
})

const fastReport = (patch: Partial<MeasuredReport> = {}): MeasuredReport => ({
  lossPermille: 0, receivedKbps: 1500, jitterBufferMs: 20, fps: 30, rttMs: 20,
  measured: true, playback: [], intervalMs: 1000, packetsLost: 0, packetsReceived: 40, emittedFrames: 25,
  ...patch,
})

it('快速线路持续实际高丢包时只给出一次切线建议且不自动换线，恢复后自动收起', async () => {
  published()
  nextRealtimeReport = fastReport({ measured: false })
  lastRealtimeEvents?.first?.()
  await Promise.resolve()
  expect(lineSuggestion).not.toHaveBeenCalled()

  // 连续 5 秒高丢包（充足包量）：触发一次 loss 建议，不自动切标准线路
  nextRealtimeReport = fastReport({ packetsLost: 4, packetsReceived: 36, lossPermille: 100 })
  for (let i = 0; i < 4; i++) {
    await vi.advanceTimersByTimeAsync(1000)
    expect(lineSuggestion).not.toHaveBeenCalled()
  }
  await vi.advanceTimersByTimeAsync(1000)
  expect(lineSuggestion).toHaveBeenCalledExactlyOnceWith('loss')
  expect(agent.transports).toEqual([Transport.Realtime])

  // 连续 5 秒恢复正常：自动收起（传 null）
  nextRealtimeReport = fastReport()
  for (let i = 0; i < 4; i++) {
    await vi.advanceTimersByTimeAsync(1000)
    expect(lineSuggestion).toHaveBeenCalledTimes(1)
  }
  await vi.advanceTimersByTimeAsync(1000)
  expect(lineSuggestion.mock.calls).toEqual([['loss'], [null]])

  // 恢复后再次持续高丢包：克制只提示一次，不再重复触发
  nextRealtimeReport = fastReport({ packetsLost: 8, packetsReceived: 32, lossPermille: 200 })
  for (let i = 0; i < 6; i++) await vi.advanceTimersByTimeAsync(1000)
  expect(lineSuggestion).toHaveBeenCalledTimes(2)
})

it('快速线路反复实际卡顿触发建议；权限暂停、后台、静止低包量或失败重连时不误报不干扰', async () => {
  published()
  lastRealtimeEvents?.first?.()
  await Promise.resolve()

  // 权限暂停（安全桌面）期间卡顿不计入
  agent.onmessage?.({ data: Uint8Array.of(FrameType.Status, StatusCode.SecureDesktop).buffer })
  lastRealtimeEvents?.stuck?.()
  vi.advanceTimersByTime(2500)
  lastRealtimeEvents?.stuck?.()
  vi.advanceTimersByTime(2500)
  lastRealtimeEvents?.stuck?.()
  expect(lineSuggestion).not.toHaveBeenCalled()

  // 恢复后过宽限期，后台期间也不计入
  agent.onmessage?.({ data: Uint8Array.of(FrameType.Status, StatusCode.Ok).buffer })
  vi.advanceTimersByTime(2500)
  const visibility = vi.spyOn(document, 'visibilityState', 'get').mockReturnValue('hidden')
  document.dispatchEvent(new Event('visibilitychange'))
  lastRealtimeEvents?.stuck?.()
  vi.advanceTimersByTime(2500)
  lastRealtimeEvents?.stuck?.()
  vi.advanceTimersByTime(2500)
  lastRealtimeEvents?.stuck?.()
  expect(lineSuggestion).not.toHaveBeenCalled()
  visibility.mockReturnValue('visible')
  document.dispatchEvent(new Event('visibilitychange'))
  vi.advanceTimersByTime(2500)

  // 前台连续 3 次卡顿（跨度 ≥ 4 秒）：触发 stutter 建议，且不自动切换线路
  lastRealtimeEvents?.stuck?.()
  vi.advanceTimersByTime(2500)
  lastRealtimeEvents?.stuck?.()
  vi.advanceTimersByTime(2500)
  lastRealtimeEvents?.stuck?.()
  expect(lineSuggestion).toHaveBeenCalledExactlyOnceWith('stutter')
  expect(agent.transports).toEqual([Transport.Realtime])

  // 快速线路断开进入重试等待：建议收起，不干扰已有失败重试提示
  lastRealtimeEvents?.failed?.('连接断开', undefined, { code: 'disconnected' })
  expect(lineSuggestion.mock.calls).toEqual([['stutter'], [null]])
})

it('手动忽略快速线路建议后立即收起，本连接不再弹出', () => {
  published()
  lastRealtimeEvents?.first?.()
  lastRealtimeEvents?.stuck?.()
  vi.advanceTimersByTime(2500)
  lastRealtimeEvents?.stuck?.()
  vi.advanceTimersByTime(2500)
  lastRealtimeEvents?.stuck?.()
  expect(lineSuggestion).toHaveBeenCalledExactlyOnceWith('stutter')

  client.dismissLineSuggestion()
  expect(lineSuggestion.mock.calls).toEqual([['stutter'], [null]])
  vi.advanceTimersByTime(2500)
  lastRealtimeEvents?.stuck?.()
  expect(lineSuggestion).toHaveBeenCalledTimes(2)
})
