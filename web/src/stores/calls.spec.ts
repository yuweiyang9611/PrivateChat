// 通话 store 的行为测试：真实的 Pinia store，信令接口 / WebRTC 连接 / 摄像头麦克风 / 铃声用可控的假实现。
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { CallDto, ParticipantDto } from '@/features/calls/api'
import type { CallTelemetryReport } from '@/features/calls/telemetry'

const ME = 'user-me'
const DAD = 'user-dad'
const MOM = 'user-mom'
const CONV = 'conv-1'

interface FakeTrack { kind: string; label: string; enabled: boolean; stopped: boolean; stop(): void; addEventListener(type: string, cb: () => void): void; end(): void }
interface Ref { participantId: string; trackName: string; kind: string }
interface Handlers {
  onRemoteTrack(r: Ref, t: unknown): void; onRemoteTrackGone(r: Ref): void; onConnectionLost(reason: string, connection?: string): void; onState?(s: string): void; onPullRetry?(attempts: number): void
  onFirstConnected?(c: string): void; onSubscriberRepairStart?(reason: string): void; onSubscriberRepairEnd?(outcome: string): void
}
interface TelemetryUpload { pid: string; report: CallTelemetryReport; keepalive: boolean }
interface FakeSession {
  ice: unknown
  handlers: Handlers
  options: { pullGeneration?: number | null }
  published: { kind: string; track: FakeTrack; quality?: string }[]
  qualities: string[]
  replaced: { kind: string; track: FakeTrack | null }[]
  replaceTrack(kind: string, track: FakeTrack | null): Promise<boolean>
  unpublished: string[]
  subscriptions: Ref[]
  closed: boolean
}

const ctl = vi.hoisted(() => ({
  config: { enabled: true, ringSeconds: 60, heartbeatSeconds: 10 },
  active: [] as unknown[],
  rooms: [] as unknown[],
  /** callId → 服务器上的通话；get / join 都读它 */
  server: {} as Record<string, unknown>,
  joins: [] as string[],
  joinErrors: [] as number[],
  /** join 失败时带的原因代码（例如 replaced），与 joinErrors 一一对应 */
  joinErrorDetails: [] as (string | undefined)[],
  /** join 时带上的 replacing（重连时原来的参与者 Id） */
  joinReplacing: [] as (string | undefined)[],
  ends: [] as string[],
  created: true,
  leaves: [] as string[],
  declines: [] as string[],
  states: [] as [string, boolean, boolean][],
  heartbeats: 0,
  heartbeatError: 0,
  heartbeatDetail: undefined as string | undefined,
  /** 每次心跳带的参与者 Id */
  heartbeatPids: [] as string[],
  starts: [] as [string, string][],
  sessions: [] as unknown[],
  publishErrors: [] as number[],
  /** 建媒体连接时浏览器直接抛错（RTCPeerConnection 构造失败） */
  sessionError: false,
  micError: null as string | null,
  camError: null as string | null,
  /** 共享屏幕时浏览器给不给电脑的声音（默认不给：Firefox、Safari，或者用户在选择窗口里取消了） */
  screenAudio: false,
  /** 换共享画质：浏览器拒绝 / 一直等到放行 */
  qualityError: false,
  qualityHold: null as Promise<void> | null,
  /** 每次让采集改成多少帧 */
  screenFps: [] as number[],
  tracks: [] as unknown[],
  ringtone: [] as string[],
  participantSeq: 0,
  supported: true,
  createdConversations: [] as unknown[],
  uploadsUnfinished: 0,
  /** 上报的重连遥测（每次一份整通的累计） */
  telemetry: [] as TelemetryUpload[],
  /** 遥测上报出错：同步抛 / 异步失败 */
  telemetryError: null as 'throw' | 'reject' | null,
  /** 订阅连接上已经收到的对方声音的包数（假 getStats 里那条 inbound-rtp） */
  voicePackets: 0,
  /** 报到页面事件里的 [kind, detail] */
  clientEvents: [] as [string, string | undefined][],
  /** JoinResponse.pullGeneration：undefined = 服务器没给（老版本） */
  pullGeneration: undefined as number | null | undefined,
  /** 每个用例建的 store：用例结束时挂断，免得它们还挂在 document / 定时器上影响后面的用例 */
  stores: [] as { current: unknown; hangup(): Promise<void>; $dispose(): void }[],
}))

vi.mock('@/realtime/connection', async () => {
  const { ref } = await import('vue')
  return { connectionState: ref(0), isConnected: () => true, startConnection: async () => undefined, stopConnection: async () => undefined }
})
vi.mock('@/push', () => ({ disablePush: async () => undefined }))
vi.mock('@/api/client', () => ({
  api: {
    GET: async () => ({ data: [], response: { ok: true } }),
    POST: async (path: string, init: { body: unknown }) => {
      if (path === '/api/conversations') {
        ctl.createdConversations.push(init.body)
        return { data: { id: CONV, type: 'Direct', title: null, memberIds: [ME, DAD] }, response: { ok: true } }
      }
      throw new TypeError('Failed to fetch')
    },
  },
  fetchMe: async () => ({ probe: 'offline' }),
  reauthenticate: () => false,
  setUnauthorizedHandler: () => undefined,
  handleAuthLoss: () => undefined,
}))

vi.mock('@/features/calls/rtc/RealtimeSession', () => {
  class SignalingError extends Error {
    status: number
    detail: string | undefined
    constructor(status: number, message: string, detail?: string) {
      super(message)
      this.status = status
      this.detail = detail
    }
  }
  class RealtimeSession {
    ice: unknown
    handlers: Handlers
    options: { pullGeneration?: number | null }
    published: { kind: string; track: FakeTrack; quality?: string }[] = []
    qualities: string[] = []
    replaced: { kind: string; track: FakeTrack | null }[] = []
    unpublished: string[] = []
    subscriptions: Ref[] = []
    closed = false
    constructor(ice: unknown, _signaling: unknown, handlers: Handlers, options: { pullGeneration?: number | null } = {}) {
      if (ctl.sessionError) throw new Error('RTCPeerConnection failed')
      this.ice = ice
      this.handlers = handlers
      this.options = options
      ctl.sessions.push(this)
    }
    async publish(items: { kind: string; track: FakeTrack }[]): Promise<void> {
      const status = ctl.publishErrors.shift()
      if (status) {
        // 和真实实现一样：转发前就被拒绝的只抛错，其余还会报"连接不可用"
        if (![400, 403, 409].includes(status)) this.handlers.onConnectionLost('publish')
        throw new SignalingError(status, 'publish failed')
      }
      for (const i of items) if (!this.published.some((p) => p.kind === i.kind)) this.published.push(i)
    }
    async replaceTrack(kind: string, track: FakeTrack | null): Promise<boolean> {
      if (!this.published.some((p) => p.kind === kind)) return false
      this.replaced.push({ kind, track })
      return true
    }
    async setScreenQuality(quality: string): Promise<boolean> {
      await ctl.qualityHold
      if (ctl.qualityError) throw new TypeError('setParameters failed')
      if (this.closed || !this.isPublished('Screen')) return false
      this.qualities.push(quality)
      return true
    }
    isPublished(kind: string): boolean { return this.published.some((p) => p.kind === kind) }
    async unpublish(...kinds: string[]): Promise<void> {
      // 和真的一样：没在发布的种类不算
      for (const kind of kinds) if (this.published.some((p) => p.kind === kind)) this.unpublished.push(kind)
      this.published = this.published.filter((p) => !kinds.includes(p.kind))
    }
    setSubscriptions(refs: Ref[]): void { this.subscriptions = refs }
    async stats() {
      const sub = new Map<string, unknown>()
      if (ctl.voicePackets) sub.set('IT-a', { id: 'IT-a', type: 'inbound-rtp', kind: 'audio', mid: 'm-a', packetsReceived: ctl.voicePackets, packetsLost: 0 })
      return { pub: new Map(), sub, pubKinds: new Map(), subKinds: new Map([['m-a', 'Audio']]), disconnected: { publish: false, subscribe: false } }
    }
    disconnected() { return { publish: false, subscribe: false } }
    close(): void { this.closed = true }
  }
  return { RealtimeSession, SignalingError }
})

vi.mock('@/features/calls/rtc/media', () => {
  const make = (kind: string, label: string): FakeTrack => {
    const listeners: (() => void)[] = []
    const t: FakeTrack = {
      kind, label, enabled: true, stopped: false,
      stop() { t.stopped = true },
      addEventListener(_type, cb) { listeners.push(cb) },
      end() { for (const cb of listeners) cb() },
    }
    ctl.tracks.push(t)
    return t
  }
  const fail = (name: string): never => { throw Object.assign(new Error(name), { name }) }
  return {
    callsSupported: () => ctl.supported,
    screenShareSupported: () => true,
    hasMultipleCameras: async () => false,
    mediaFailure: (e: { name?: string }) => (e?.name === 'NotAllowedError' ? 'denied' : e?.name === 'NotFoundError' ? 'not-found' : 'unknown'),
    getMicrophone: async () => (ctl.micError ? fail(ctl.micError) : make('audio', 'mic')),
    getCamera: async (facing = 'user') => (ctl.camError ? fail(ctl.camError) : make('video', `camera-${facing}`)),
    getScreenShare: async () => ({ video: make('video', 'screen'), audio: ctl.screenAudio ? make('audio', 'screen-audio') : null }),
    placeholderVideo: () => {
      const track = make('video', 'placeholder')
      return { track, stop: () => track.stop() }
    },
    setScreenFrameRate: async (_t: FakeTrack, fps: number) => { ctl.screenFps.push(fps) },
    stopTrack: (t?: FakeTrack | null) => t?.stop(),
  }
})

vi.mock('@/features/calls/ringtone', () => ({
  startRingtone: (kind: string) => { ctl.ringtone.push(kind) },
  stopRingtone: () => { ctl.ringtone.push('stop') },
}))

vi.mock('@/features/calls/api', async () => {
  const { SignalingError } = await import('@/features/calls/rtc/RealtimeSession')
  const clone = <T>(v: T): T => JSON.parse(JSON.stringify(v)) as T
  return {
    callsApi: {
      config: async () => ctl.config,
      active: async () => clone(ctl.active),
      rooms: async () => clone(ctl.rooms),
      history: async () => [],
      usage: async () => ({}),
      get: async (id: string) => {
        if (!ctl.server[id]) throw new SignalingError(404, 'not found')
        return clone(ctl.server[id])
      },
      start: async (conversationId: string, type: string) => {
        ctl.starts.push([conversationId, type])
        const c = call('call-new', { conversationId, type: type as CallDto['type'], startedBy: ME })
        ctl.server[c.id] = c
        return { call: clone(c), created: ctl.created }
      },
      join: async (id: string, replacing?: string) => {
        ctl.joinReplacing.push(replacing)
        const status = ctl.joinErrors.shift()
        const detail = ctl.joinErrorDetails.shift()
        if (status) throw new SignalingError(status, 'join failed', detail)
        ctl.joins.push(id)
        const c = ctl.server[id] as unknown as CallDto
        const participantId = `p-me-${++ctl.participantSeq}`
        c.participants = [...c.participants.filter((p) => p.userId !== ME), participant(participantId, ME)]
        if (!c.roomSlug && !c.answeredAt && c.participants.length >= 2) c.answeredAt = new Date().toISOString()
        return { participantId, iceServers: [{ urls: ['stun:stun.example:3478'] }], call: clone(c), ...(ctl.pullGeneration === undefined ? {} : { pullGeneration: ctl.pullGeneration }) }
      },
      decline: async (id: string) => { ctl.declines.push(id) },
      end: async (id: string, ifUnanswered?: boolean) => { ctl.ends.push(ifUnanswered ? `${id}?ifUnanswered` : id) },
      heartbeat: async (_id: string, pid: string) => {
        ctl.heartbeats++
        ctl.heartbeatPids.push(pid)
        if (ctl.heartbeatError) throw new SignalingError(ctl.heartbeatError, 'gone', ctl.heartbeatDetail)
      },
      setState: async (id: string, _pid: string, micOn: boolean, camOn: boolean) => { ctl.states.push([id, micOn, camOn]) },
      leave: async (id: string) => { ctl.leaves.push(id) },
      leaveBeacon: (id: string) => { ctl.leaves.push(id) },
      telemetry: async (_id: string, pid: string, report: unknown, keepalive?: boolean) => {
        ctl.telemetry.push({ pid, report: clone(report) as TelemetryUpload['report'], keepalive: !!keepalive })
        if (ctl.telemetryError === 'throw') throw new TypeError('telemetry exploded')
        if (ctl.telemetryError === 'reject') return Promise.reject(new TypeError('Failed to fetch'))
      },
      signaling: () => ({}),
    },
    isReplaced: (e: unknown) => e instanceof SignalingError && (e as InstanceType<typeof SignalingError>).status === 410 && (e as InstanceType<typeof SignalingError>).detail === 'replaced',
  }
})

vi.mock('@/telemetry/clientEvents', () => ({
  reportClientEvent: (kind: string, detail?: string) => { ctl.clientEvents.push([kind, detail]) },
  startClientEvents: () => undefined,
}))

vi.mock('@/stores/driveUploads', () => ({ useDriveUploadsStore: () => ({ unfinished: ctl.uploadsUnfinished }) }))

function participant(id: string, userId: string, tracks: ParticipantDto['tracks'] = [], extra: Partial<ParticipantDto> = {}): ParticipantDto {
  return { id, userId, micOn: true, camOn: tracks.some((t) => t.kind === 'Video'), joinedAt: new Date().toISOString(), tracks, ...extra }
}

function call(id: string, extra: Partial<CallDto> = {}): CallDto {
  return {
    id, conversationId: CONV, type: 'Video', roomSlug: null, startedBy: DAD,
    startedAt: new Date().toISOString(), answeredAt: null, endedAt: null, endReason: null,
    participants: [], joinedUserIds: [], declinedUserIds: [],
    ...extra,
  }
}

const DAD_TRACKS: ParticipantDto['tracks'] = [{ trackName: 'audio-dad', kind: 'Audio' }, { trackName: 'video-dad', kind: 'Video' }]

/** 爸爸打来的视频电话：他已经在里面并且发布了音视频 */
function incomingFromDad(id = 'call-1') {
  const c = call(id, { participants: [participant('p-dad', DAD, DAD_TRACKS)], joinedUserIds: [DAD] })
  ctl.server[id] = c
  return c
}

async function setup() {
  vi.resetModules()
  const { createPinia, setActivePinia } = await import('pinia')
  setActivePinia(createPinia())
  const { useSessionStore } = await import('@/stores/session')
  const { useConversationsStore } = await import('@/stores/conversations')
  const { useCallsStore } = await import('@/stores/calls')
  useSessionStore().user = { id: ME, email: 'me@example.com', username: 'me', displayName: '我', role: 'Member', elderMode: false, avatarBlobId: null, authScheme: 'Local' }
  const conversations = useConversationsStore()
  conversations.items = [{ id: CONV, type: 'Direct', title: null, avatarBlobId: null, lastSeq: 0, lastReadSeq: 0, unread: 0, mutedUntil: null, memberIds: [ME, DAD] }]
  const store = useCallsStore()
  ctl.stores.push(store)
  return { store, conversations }
}

async function boot() {
  const app = await setup()
  await app.store.init()
  return app
}

const settle = (ms = 0) => new Promise((r) => setTimeout(r, ms))
const sessions = () => ctl.sessions as FakeSession[]
const tracks = () => ctl.tracks as FakeTrack[]
const lastSession = () => sessions()[sessions().length - 1]!

beforeEach(() => {
  Object.assign(ctl, {
    config: { enabled: true, ringSeconds: 60, heartbeatSeconds: 10 },
    active: [], rooms: [], server: {}, joins: [], joinErrors: [], joinErrorDetails: [], joinReplacing: [], ends: [], created: true,
    leaves: [], declines: [], states: [], heartbeats: 0, heartbeatError: 0, heartbeatDetail: undefined, heartbeatPids: [],
    starts: [], sessions: [], publishErrors: [], sessionError: false, micError: null, camError: null, screenAudio: false, qualityError: false, qualityHold: null, screenFps: [], tracks: [], ringtone: [], participantSeq: 0, supported: true,
    createdConversations: [], uploadsUnfinished: 0, telemetry: [], telemetryError: null, voicePackets: 0, clientEvents: [], pullGeneration: undefined,
  })
  localStorage.clear()
})

afterEach(async () => {
  for (const s of ctl.stores.splice(0)) {
    if (s.current) await s.hangup().catch(() => undefined)
    s.$dispose()
  }
  vi.useRealTimers()
})

describe('来电', () => {
  it('第一通取消后，仍在响铃期的第二通接替它；过期的来电跳过', async () => {
    const { store } = await boot()
    const first = incomingFromDad('first')
    store.onIncomingCall(first)
    store.onIncomingCall(call('old', { startedAt: new Date(Date.now() - 70_000).toISOString() }))
    store.onIncomingCall(call('second', { startedBy: MOM, conversationId: 'another-conv' }))
    expect(store.incoming?.id).toBe('first')
    store.onCallUpdated({ ...first, endedAt: new Date().toISOString(), endReason: 'Cancelled' })
    expect(store.incoming?.id).toBe('second')
    expect(ctl.ringtone.at(-1)).toBe('incoming')
  })

  it('另一台设备或全新页面从快照恢复时不再提示已经拒接的群聊来电，仍可手动加入', async () => {
    const c = incomingFromDad()
    c.declinedUserIds = [ME]
    ctl.active = [c]
    const { store } = await boot()
    expect(store.incoming).toBeNull()
    expect(store.ongoingIn(CONV)?.id).toBe(c.id)
    expect(await store.join(c.id)).toBe(true)
  })
  it('别人打来的会响铃；自己发起的、已经结束的不响', async () => {
    const { store } = await boot()
    store.onIncomingCall(call('mine', { startedBy: ME }))
    expect(store.incoming).toBeNull()

    const c = incomingFromDad()
    store.onIncomingCall(c)
    expect(store.incoming?.id).toBe('call-1')
    expect(ctl.ringtone).toEqual(['incoming'])

    // 响铃超时 / 对方取消：服务器发来已结束，弹窗和铃声都收掉
    store.onCallUpdated({ ...c, endedAt: new Date().toISOString(), endReason: 'Missed' } as never)
    expect(store.incoming).toBeNull()
    expect(ctl.ringtone.at(-1)).toBe('stop')
    // 结束的通话从"进行中"里拿掉；我自己发起的那通还在
    expect(store.ongoing.map((x) => x.id)).toEqual(['mine'])
  })

  it('重新打开页面时，还在响的来电照样弹出来；响铃已经超时的不弹', async () => {
    ctl.active = [incomingFromDad()]
    const { store } = await boot()
    expect(store.incoming?.id).toBe('call-1')

    ctl.active = [call('old', { startedAt: new Date(Date.now() - 70_000).toISOString() })]
    const again = await boot()
    expect(again.store.incoming).toBeNull()
    // 但仍然是一通可以加入的通话
    expect(again.store.ongoingIn(CONV)?.id).toBe('old')
  })

  it('静音的会话不响铃，只显示可以加入', async () => {
    const { store, conversations } = await boot()
    conversations.items[0]!.mutedUntil = new Date(Date.now() + 3600_000).toISOString()
    store.onIncomingCall(incomingFromDad())
    expect(store.incoming).toBeNull()
    expect(ctl.ringtone).toEqual([])
    expect(store.ongoingIn(CONV)?.id).toBe('call-1')
  })

  it('拒接：通知服务器，之后重连刷新也不再响', async () => {
    const { store } = await boot()
    const c = incomingFromDad()
    store.onIncomingCall(c)
    store.decline()
    expect(store.incoming).toBeNull()
    expect(ctl.declines).toEqual(['call-1'])
    ctl.active = [c]
    await store.refresh()
    expect(store.incoming).toBeNull()
  })

  it('冷启动时先等配置的刷新可以应用后来才请求的通话和会议室快照', async () => {
    const { store } = await setup()
    expect(store.config).toBeNull()
    const { callsApi } = await import('@/features/calls/api')
    let releaseConfig!: (config: typeof ctl.config) => void
    vi.spyOn(callsApi, 'config').mockImplementationOnce(() => new Promise(resolve => { releaseConfig = resolve }))

    const waitingForConfig = store.refresh()
    ctl.active = [call('old', { startedBy: ME })]
    ctl.rooms = [call('old-room', { roomSlug: 'old-room' })]
    await store.refresh()
    expect(Object.keys(store.calls)).toEqual(['old', 'old-room'])

    ctl.active = [call('new', { startedBy: ME })]
    ctl.rooms = [call('new-room', { roomSlug: 'new-room' })]
    releaseConfig(ctl.config)
    await waitingForConfig
    expect(Object.keys(store.calls)).toEqual(['new', 'new-room'])
  })

  it('两次刷新重叠、先发的后到：留着后发的那份结果，不被旧的盖回去', async () => {
    const { store } = await boot()
    const { callsApi } = await import('@/features/calls/api')
    let late!: (calls: CallDto[]) => void
    vi.spyOn(callsApi, 'active').mockImplementationOnce(() => new Promise((resolve) => { late = resolve }))
    const older = store.refresh()
    ctl.active = [call('newer', { startedBy: ME })]
    await store.refresh()
    expect(Object.keys(store.calls)).toEqual(['newer'])

    // 先发的那次这时才回来：它看到的是更早的情况（有一通响着的来电，后来已经没了）
    late([incomingFromDad('older')])
    await older
    expect(Object.keys(store.calls)).toEqual(['newer'])
    expect(store.incoming).toBeNull()
    expect(ctl.ringtone).toEqual([])
  })

  it.each(['incoming', 'ended'] as const)('列表请求期间收到 %s，晚到的列表保留事件结果', async (event) => {
    const { store } = await boot()
    const c = incomingFromDad()
    const { callsApi } = await import('@/features/calls/api')
    let respond!: (calls: CallDto[]) => void
    vi.spyOn(callsApi, 'active').mockImplementationOnce(() => new Promise(resolve => { respond = resolve }))
    if (event === 'ended') store.onIncomingCall(c)
    const refresh = store.refresh()
    if (event === 'incoming') store.onIncomingCall(c)
    else store.onCallUpdated({ ...c, endedAt: new Date().toISOString(), endReason: 'Cancelled' })
    const other = call('other', { startedBy: ME })
    respond(event === 'incoming' ? [other] : [c, other])
    await refresh
    expect(store.incoming?.id ?? null).toBe(event === 'incoming' ? c.id : null)
    expect(store.calls[c.id] !== undefined).toBe(event === 'incoming')
    expect(store.calls.other).toEqual(other)
  })

  it('刷新首次载入通话时也保留期间收到的另一台设备接听事件', async () => {
    const { store } = await boot()
    const c = incomingFromDad()
    const { callsApi } = await import('@/features/calls/api')
    let respond!: (calls: CallDto[]) => void
    vi.spyOn(callsApi, 'active').mockImplementationOnce(() => new Promise(resolve => { respond = resolve }))
    const refresh = store.refresh()
    const phone = participant('my-phone', ME)
    store.onParticipantJoined({ callId: c.id, participant: phone })
    respond([c])
    await refresh
    expect(store.calls[c.id]?.participants).toContainEqual(phone)
    expect(store.incoming).toBeNull()
    expect(ctl.ringtone).toEqual([])
  })

  it('在另一台设备上接听或拒接了，这边不再响', async () => {
    const { store } = await boot()
    store.onIncomingCall(incomingFromDad())
    store.onParticipantJoined({ callId: 'call-1', participant: participant('p-me-phone', ME) as never })
    expect(store.incoming).toBeNull()

    store.onIncomingCall(incomingFromDad('call-2'))
    expect(store.incoming?.id).toBe('call-2')
    store.onCallDeclined({ callId: 'call-2', userId: ME })
    expect(store.incoming).toBeNull()
  })
})

describe('接听与通话中', () => {
  it('登录失效时立即停止麦克风、摄像头、共享屏幕与媒体连接', async () => {
    const { store } = await boot()
    store.onIncomingCall(incomingFromDad())
    await store.accept()
    await store.toggleScreen()
    const local = tracks().filter((t) => ['mic', 'camera-user', 'screen'].includes(t.label))
    expect(local).toHaveLength(3)
    const client = await import('@/api/client')
    vi.spyOn(client, 'fetchMe').mockResolvedValue({ probe: 'unauthorized' })
    const session = (await import('@/stores/session')).useSessionStore()
    await session.load()
    expect(session.user).toBeNull()
    expect(store.current).toBeNull()
    expect(lastSession().closed).toBe(true)
    expect(local.every((t) => t.stopped)).toBe(true)
  })

  it('麦克风权限在重新登录后才返回时，释放旧轨道并保留新通话', async () => {
    const { store } = await boot()
    const media = await import('@/features/calls/rtc/media')
    const lateMic = await media.getMicrophone()
    let grant!: (track: MediaStreamTrack) => void
    vi.spyOn(media, 'getMicrophone').mockImplementationOnce(() => new Promise((resolve) => { grant = resolve }))
    const session = (await import('@/stores/session')).useSessionStore()
    const user = session.user
    store.onIncomingCall(incomingFromDad('old'))
    const old = store.accept()
    session.user = null
    session.user = user
    store.onIncomingCall(incomingFromDad('new'))
    expect(await store.accept()).toBe(true)
    grant(lateMic)
    expect(await old).toBe(false)
    expect((lateMic as unknown as FakeTrack).stopped).toBe(true)
    expect(store.current?.callId).toBe('new')
    expect(lastSession().published.every((p) => !p.track.stopped)).toBe(true)
    expect(ctl.joins).toEqual(['new'])
  })

  it('换成占位画面卡住时也立刻释放摄像头；退出后才选好的共享屏幕直接释放', async () => {
    const { store } = await boot()
    store.onIncomingCall(incomingFromDad())
    await store.accept()
    let replaced!: (ok: boolean) => void
    vi.spyOn(lastSession(), 'replaceTrack').mockImplementationOnce(() => new Promise((resolve) => { replaced = resolve }))
    const closingCamera = store.toggleCam()
    const media = await import('@/features/calls/rtc/media')
    ctl.screenAudio = true
    const lateScreen = await media.getScreenShare()
    let picked!: (share: Awaited<ReturnType<typeof media.getScreenShare>>) => void
    const picker = vi.spyOn(media, 'getScreenShare').mockImplementationOnce(() => new Promise((resolve) => { picked = resolve }))
    const sharing = store.toggleScreen()
    await store.toggleScreen()
    expect(picker).toHaveBeenCalledTimes(1)
    const session = (await import('@/stores/session')).useSessionStore()
    session.user = null
    expect(tracks().find((t) => t.label === 'camera-user')?.stopped).toBe(true)
    picked(lateScreen)
    replaced(true)
    await Promise.all([closingCamera, sharing])
    expect((lateScreen.video as unknown as FakeTrack).stopped).toBe(true)
    expect((lateScreen.audio as unknown as FakeTrack).stopped).toBe(true)
    expect(store.current).toBeNull()
    expect(store.localScreen).toBeNull()
  })
  it('接听：拿麦克风和摄像头 → 加入 → 发布自己的 → 订阅对方已发布的轨道', async () => {
    const { store } = await boot()
    store.onIncomingCall(incomingFromDad())
    expect(await store.accept()).toBe(true)

    expect(ctl.joins).toEqual(['call-1'])
    expect(store.incoming).toBeNull()
    expect(store.current).toMatchObject({ callId: 'call-1', participantId: 'p-me-1', phase: 'active', micOn: true, camOn: true })
    const s = lastSession()
    expect(s.ice).toEqual([{ urls: ['stun:stun.example:3478'] }])
    expect(s.published.map((p) => [p.kind, p.track.label])).toEqual([['Audio', 'mic'], ['Video', 'camera-user']])
    expect(s.subscriptions).toEqual([
      { participantId: 'p-dad', trackName: 'audio-dad', kind: 'Audio' },
      { participantId: 'p-dad', trackName: 'video-dad', kind: 'Video' },
    ])
    expect(store.localVideo).toBe(tracks()[1])
    // 铃停了，没有呼出的回铃音
    expect(ctl.ringtone).toEqual(['incoming', 'stop', 'stop'])

    // 订阅到的轨道按参与者归位；对方取消发布后清掉
    s.handlers.onRemoteTrack({ participantId: 'p-dad', trackName: 'video-dad', kind: 'Video' }, 'VIDEO')
    s.handlers.onRemoteTrack({ participantId: 'p-dad', trackName: 'audio-dad', kind: 'Audio' }, 'AUDIO')
    expect(store.remote['p-dad']).toEqual({ video: 'VIDEO', audio: 'AUDIO' })
    store.onTrackUnpublished({ callId: 'call-1', participantId: 'p-dad', trackName: 'video-dad', kind: 'Video' })
    expect(s.subscriptions).toEqual([{ participantId: 'p-dad', trackName: 'audio-dad', kind: 'Audio' }])
    s.handlers.onRemoteTrackGone({ participantId: 'p-dad', trackName: 'video-dad', kind: 'Video' })
    expect(store.remote['p-dad']).toEqual({ audio: 'AUDIO' })
  })

  it('共享屏幕的人重连（旧身份被顶掉）：记一会儿，看的人那边画面位置先留着；正常离开的不记', async () => {
    const { store } = await boot()
    store.onIncomingCall(incomingFromDad())
    expect(await store.accept()).toBe(true)
    store.onTrackPublished({ callId: 'call-1', participantId: 'p-dad', trackName: 'screen-dad', kind: 'Screen' })
    const before = Date.now()
    store.onParticipantLeft({ callId: 'call-1', participantId: 'p-dad', userId: DAD, reason: 'replaced' })
    expect(store.sharerRejoining[DAD]).toBeGreaterThanOrEqual(before + 9_000)

    // 没在共享的人重连、或者共享的人真的离开了：不留
    store.sharerRejoining = {}
    store.onParticipantJoined({ callId: 'call-1', participant: participant('p-dad-2', DAD, [{ trackName: 'screen-dad-2', kind: 'Screen' }]) as never })
    store.onParticipantLeft({ callId: 'call-1', participantId: 'p-dad-2', userId: DAD, reason: 'left' })
    store.onParticipantJoined({ callId: 'call-1', participant: participant('p-dad-3', DAD) as never })
    store.onParticipantLeft({ callId: 'call-1', participantId: 'p-dad-3', userId: DAD, reason: 'replaced' })
    expect(store.sharerRejoining).toEqual({})
  })

  it('麦克风没给权限：不加入，来电窗留着可以再试', async () => {
    const { store } = await boot()
    store.onIncomingCall(incomingFromDad())
    ctl.micError = 'NotAllowedError'
    expect(await store.accept()).toBe(false)
    expect(ctl.joins).toEqual([])
    expect(store.current).toBeNull()
    expect(store.incoming?.id).toBe('call-1')
    expect(store.notice).toMatchObject({ key: 'calls.micDenied', type: 'error' })

    ctl.micError = null
    expect(await store.accept()).toBe(true)
    expect(store.incoming).toBeNull()
  })

  it('摄像头打不开：退成只有语音，照样接通', async () => {
    const { store } = await boot()
    store.onIncomingCall(incomingFromDad())
    ctl.camError = 'NotReadableError'
    expect(await store.accept()).toBe(true)
    expect(store.current).toMatchObject({ camOn: false })
    expect(lastSession().published.map((p) => p.kind)).toEqual(['Audio'])
    expect(store.notice?.key).toBe('calls.camFailed')
  })

  it('接听时对方已经挂了：提示并收掉来电窗', async () => {
    const { store } = await boot()
    store.onIncomingCall(incomingFromDad())
    ctl.joinErrors = [410]
    expect(await store.accept()).toBe(false)
    expect(store.incoming).toBeNull()
    expect(store.notice?.key).toBe('calls.alreadyEnded')
    // 已经拿到的麦克风、摄像头要释放
    expect(tracks().every((t) => t.stopped)).toBe(true)
  })

  it('加入之后建不出媒体连接：停采集和心跳、退出通话并告诉服务器离开，之后还能再进', async () => {
    vi.useFakeTimers()
    const { store } = await boot()
    const { callsApi } = await import('@/features/calls/api')
    const leave = vi.spyOn(callsApi, 'leave')
    store.onIncomingCall(incomingFromDad())
    ctl.sessionError = true
    expect(await store.accept()).toBe(false)

    expect(ctl.joins).toEqual(['call-1'])
    expect(leave.mock.calls).toEqual([['call-1', 'p-me-1']])
    expect(store.current).toBeNull()
    expect(store.entering).toBe(false)
    expect(store.localVideo).toBeNull()
    expect(tracks().map((t) => [t.label, t.stopped])).toEqual([['mic', true], ['camera-user', true]])
    expect(store.notice).toMatchObject({ key: 'calls.startFailed', type: 'error' })
    expect(ctl.ringtone.at(-1)).toBe('stop')
    await vi.advanceTimersByTimeAsync(30_000)
    expect(ctl.heartbeats).toBe(0)

    ctl.sessionError = false
    expect(await store.join('call-1')).toBe(true)
    expect(store.current).toMatchObject({ callId: 'call-1', participantId: 'p-me-2', phase: 'active' })
  })

  it('这次新建的通话加入后建不出媒体连接：取消掉，对方不会空响', async () => {
    const { store } = await boot()
    ctl.sessionError = true
    expect(await store.startCall(CONV, 'Audio')).toBe(false)
    await settle()
    expect(ctl.leaves).toEqual(['call-new'])
    expect(ctl.ends).toEqual(['call-new?ifUnanswered'])
    expect(store.current).toBeNull()
    expect(store.busy).toBe(false)
    expect(ctl.ringtone.at(-1)).toBe('stop')
  })

  it('不支持（局域网 http）或没配置时不发起', async () => {
    const { store } = await boot()
    ctl.supported = false
    expect(await store.startCall(CONV, 'Audio')).toBe(false)
    expect(store.notice?.key).toBe('calls.unsupported')
    ctl.supported = true
    store.config!.enabled = false
    expect(await store.startCall(CONV, 'Audio')).toBe(false)
    expect(store.notice?.key).toBe('calls.notConfigured')
    expect(ctl.starts).toEqual([])
  })
})

describe('呼出', () => {
  it('发起 → 回铃音 → 对方接听后进入通话并订阅对方', async () => {
    const { store } = await boot()
    expect(await store.startCall(CONV, 'Audio')).toBe(true)
    expect(ctl.starts).toEqual([[CONV, 'Audio']])
    expect(store.current).toMatchObject({ callId: 'call-new', phase: 'outgoing', camOn: false })
    expect(ctl.ringtone.at(-1)).toBe('outgoing')
    // 语音通话不开摄像头
    expect(lastSession().published.map((p) => p.kind)).toEqual(['Audio'])
    expect(lastSession().subscriptions).toEqual([])

    // 对方接听：先是有人加入，再是通话"已接通"，然后对方发布轨道
    store.onParticipantJoined({ callId: 'call-new', participant: participant('p-dad', DAD) as never })
    store.onCallUpdated({ ...store.currentCall!, answeredAt: new Date().toISOString() })
    expect(store.current?.phase).toBe('active')
    expect(ctl.ringtone.at(-1)).toBe('stop')
    store.onTrackPublished({ callId: 'call-new', participantId: 'p-dad', trackName: 'audio-dad', kind: 'Audio' })
    expect(lastSession().subscriptions).toEqual([{ participantId: 'p-dad', trackName: 'audio-dad', kind: 'Audio' }])
    expect(store.others.map((p) => p.userId)).toEqual([DAD])

    // 对方静音：只更新图标状态，轨道不动
    store.onParticipantUpdated({ callId: 'call-new', participant: participant('p-dad', DAD, [], { micOn: false }) as never })
    expect(store.others[0]).toMatchObject({ micOn: false })
    expect(store.others[0]!.tracks).toHaveLength(1)
  })

  it('对方拒接 / 无人接听 / 正常结束：收场并说明原因', async () => {
    for (const [reason, key] of [['Declined', 'calls.declinedByPeer'], ['Missed', 'calls.noAnswer']] as const) {
      const { store } = await boot()
      await store.startCall(CONV, 'Video')
      store.onCallUpdated({ ...store.currentCall!, endedAt: new Date().toISOString(), endReason: reason })
      expect(store.current).toBeNull()
      expect(store.notice?.key).toBe(key)
      expect(lastSession().closed).toBe(true)
      expect(tracks().every((t) => t.stopped)).toBe(true)
      expect(store.ongoing).toEqual([])
      // 服务器已经结束了通话：不用再发离开
      expect(ctl.leaves).toEqual([])
      Object.assign(ctl, { sessions: [], tracks: [], server: {} })
    }
  })

  it('给家人打电话：先建（或取回）单聊，再在里面发起', async () => {
    const { store } = await boot()
    expect(await store.callMember(DAD, 'Video')).toBe(true)
    expect(ctl.createdConversations).toEqual([{ type: 'Direct', title: null, memberIds: [DAD] }])
    expect(ctl.starts).toEqual([[CONV, 'Video']])
  })

  it('挂断：通知服务器、关连接、停采集', async () => {
    const { store } = await boot()
    await store.startCall(CONV, 'Video')
    await store.hangup()
    expect(ctl.leaves).toEqual(['call-new'])
    expect(store.current).toBeNull()
    expect(store.localVideo).toBeNull()
    expect(lastSession().closed).toBe(true)
    expect(tracks().every((t) => t.stopped)).toBe(true)
    expect(ctl.ringtone.at(-1)).toBe('stop')
  })

  it('有未完成上传时等到 pagehide 才离开；往返缓存恢复后可再次发送离开通知', async () => {
    const { store } = await boot()
    await store.startCall(CONV, 'Audio')
    ctl.uploadsUnfinished = 1
    window.dispatchEvent(new Event('beforeunload'))
    expect(ctl.leaves).toEqual([])
    window.dispatchEvent(new Event('pagehide'))
    expect(ctl.leaves).toEqual(['call-new'])

    ctl.uploadsUnfinished = 0
    window.dispatchEvent(new PageTransitionEvent('pageshow', { persisted: true }))
    window.dispatchEvent(new Event('beforeunload'))
    window.dispatchEvent(new Event('pagehide'))
    expect(ctl.leaves).toEqual(['call-new', 'call-new'])
  })

  it('通话中又来电话：接听会先挂断当前这通', async () => {
    const { store } = await boot()
    await store.startCall(CONV, 'Audio')
    const first = lastSession()
    store.onIncomingCall(call('call-mom', { conversationId: 'conv-mom', startedBy: MOM, participants: [participant('p-mom', MOM)] }))
    ctl.server['call-mom'] = call('call-mom', { conversationId: 'conv-mom', startedBy: MOM, participants: [participant('p-mom', MOM)] })
    expect(store.incoming?.id).toBe('call-mom')
    // 正在通话：只弹窗，不响铃盖过通话
    expect(ctl.ringtone.filter((r) => r === 'incoming')).toEqual([])

    expect(await store.accept()).toBe(true)
    expect(ctl.leaves).toEqual(['call-new'])
    expect(first.closed).toBe(true)
    expect(store.current?.callId).toBe('call-mom')
    expect(ctl.joins).toEqual(['call-new', 'call-mom'])
  })
})

describe('发起失败与连点', () => {
  it('发起后自己拿不到麦克风：这次新建的通话取消掉，对方不会空响', async () => {
    const { store } = await boot()
    ctl.micError = 'NotAllowedError'
    expect(await store.startCall(CONV, 'Video')).toBe(false)
    await settle()
    expect(ctl.ends).toEqual(['call-new?ifUnanswered'])
    expect(ctl.joins).toEqual([])
  })

  it('加入的是已有的通话（不是这次新建的）失败时不取消别人的通话', async () => {
    const { store } = await boot()
    ctl.created = false
    ctl.micError = 'NotAllowedError'
    expect(await store.startCall(CONV, 'Video')).toBe(false)
    await settle()
    expect(ctl.ends).toEqual([])
  })

  it('连点"视频通话"只发起一次', async () => {
    const { store } = await boot()
    const [a, b] = await Promise.all([store.startCall(CONV, 'Video'), store.startCall(CONV, 'Video')])
    expect([a, b].filter(Boolean)).toHaveLength(1)
    expect(ctl.starts).toHaveLength(1)
  })

  it('接听过程中又点了拒接：不进入通话', async () => {
    const { store } = await boot()
    store.onIncomingCall(incomingFromDad())
    const entering = store.accept()
    store.decline('call-1')
    expect(await entering).toBe(false)
    expect(store.current).toBeNull()
    expect(ctl.joins).toEqual([])
  })
})

describe('开关', () => {
  it('静音只停用轨道并上报状态', async () => {
    const { store } = await boot()
    await store.startCall(CONV, 'Video')
    store.toggleMic()
    expect(tracks()[0]).toMatchObject({ label: 'mic', enabled: false, stopped: false })
    expect(store.current?.micOn).toBe(false)
    expect(ctl.states.at(-1)).toEqual(['call-new', false, true])
    store.toggleMic()
    expect(tracks()[0]!.enabled).toBe(true)
  })

  it('关摄像头：真的停掉摄像头，发布的轨道换成黑画面占位；再打开换回新的摄像头轨道', async () => {
    const { store } = await boot()
    await store.startCall(CONV, 'Video')
    const s = lastSession()
    const camera = tracks()[1]!
    await store.toggleCam()
    expect(camera.stopped).toBe(true)
    expect(store.localVideo).toBeNull()
    expect(s.replaced.map((r) => r.track?.label)).toEqual(['placeholder'])
    expect(ctl.states.at(-1)).toEqual(['call-new', true, false])
    // 没有重新协商
    expect(s.published.map((p) => p.kind)).toEqual(['Audio', 'Video'])

    await store.toggleCam()
    expect(s.replaced.map((r) => r.track?.label)).toEqual(['placeholder', 'camera-user'])
    expect(store.localVideo?.label).toBe('camera-user')
    expect(tracks().find((t) => t.label === 'placeholder')!.stopped).toBe(true)
    expect(ctl.states.at(-1)).toEqual(['call-new', true, true])
  })

  it('连点开摄像头只开一个，挂断后没有摄像头还开着', async () => {
    const { store } = await boot()
    store.onIncomingCall(incomingFromDad('call-1'))
    ;(ctl.server['call-1'] as unknown as CallDto).type = 'Audio'
    store.calls['call-1']!.type = 'Audio'
    await store.accept()
    await Promise.all([store.toggleCam(), store.toggleCam()])
    const cams = tracks().filter((t) => t.label.startsWith('camera'))
    expect(cams).toHaveLength(1)
    await store.hangup()
    expect(cams.every((t) => t.stopped)).toBe(true)
  })

  it('麦克风被拔掉（轨道 ended）：换一个新的麦克风继续发', async () => {
    const { store } = await boot()
    store.onIncomingCall(incomingFromDad())
    await store.accept()
    const s = lastSession()
    const mic = tracks().find((t) => t.label === 'mic')!
    mic.end()
    await settle()
    const mics = tracks().filter((t) => t.label === 'mic')
    expect(mics).toHaveLength(2)
    expect(s.replaced).toContainEqual({ kind: 'Audio', track: mics[1] })
  })

  it('麦克风拔掉后换新的也失败：显示为静音；再点开麦时重新拿麦克风并重新发布', async () => {
    vi.useFakeTimers()
    const { store } = await boot()
    store.onIncomingCall(incomingFromDad())
    await store.accept()
    ctl.micError = 'NotFoundError'
    tracks().find((t) => t.label === 'mic')!.end()
    await vi.advanceTimersByTimeAsync(10)
    expect(store.current?.micOn).toBe(false)
    ;(tracks().find((t) => t.label === 'mic') as FakeTrack & { readyState?: string }).readyState = 'ended'

    ctl.micError = null
    store.toggleMic()
    await vi.advanceTimersByTimeAsync(50)
    expect(store.current?.micOn).toBe(true)
    expect(tracks().filter((t) => t.label === 'mic')).toHaveLength(2)
    expect(ctl.joins).toEqual(['call-1', 'call-1'])
  })

  it('摄像头被拔掉：换成黑画面占位并标记为关闭', async () => {
    const { store } = await boot()
    store.onIncomingCall(incomingFromDad())
    await store.accept()
    const s = lastSession()
    tracks().find((t) => t.label.startsWith('camera'))!.end()
    await settle()
    expect(store.current?.camOn).toBe(false)
    expect(s.replaced.at(-1)?.track?.label).toBe('placeholder')
  })

  it('语音通话里第一次开摄像头：新发布一条视频轨道', async () => {
    const { store } = await boot()
    await store.startCall(CONV, 'Audio')
    await store.toggleCam()
    expect(lastSession().published.map((p) => p.kind)).toEqual(['Audio', 'Video'])
    expect(store.current?.camOn).toBe(true)
  })

  it('开摄像头被服务器拒绝（连接还在）：关掉摄像头、撤回本地状态并提示，不上报"摄像头开着"', async () => {
    const { store } = await boot()
    await store.startCall(CONV, 'Audio')
    ctl.publishErrors = [409]
    await store.toggleCam()
    expect(tracks().find((t) => t.label === 'camera-user')!.stopped).toBe(true)
    expect(store.current).toMatchObject({ camOn: false, phase: 'outgoing' })
    expect(store.localVideo).toBeNull()
    expect(store.camBusy).toBe(false)
    expect(store.notice).toMatchObject({ key: 'calls.camFailed', type: 'warning' })
    expect(ctl.states.filter(([, , camOn]) => camOn)).toEqual([])
    // 连接没问题，不重连
    expect(sessions()).toHaveLength(1)
    expect(lastSession().published.map((p) => p.kind)).toEqual(['Audio'])

    // 再点一次照常能开
    await store.toggleCam()
    expect(store.current?.camOn).toBe(true)
    expect(store.localVideo).toMatchObject({ label: 'camera-user', stopped: false })
    expect(ctl.states.at(-1)).toEqual(['call-new', true, true])
  })

  it('开着摄像头换源失败（连接还在）：同样撤回，发布的仍是占位画面', async () => {
    const { store } = await boot()
    await store.startCall(CONV, 'Video')
    await store.toggleCam()
    const s = lastSession()
    vi.spyOn(s, 'replaceTrack').mockRejectedValueOnce(new Error('InvalidModificationError'))
    await store.toggleCam()
    expect(tracks().filter((t) => t.label === 'camera-user').every((t) => t.stopped)).toBe(true)
    expect(store.current?.camOn).toBe(false)
    expect(store.localVideo).toBeNull()
    expect(store.notice?.key).toBe('calls.camFailed')
    expect(tracks().find((t) => t.label === 'placeholder')!.stopped).toBe(false)
    expect(ctl.states.at(-1)).toEqual(['call-new', true, false])
  })

  it('开摄像头时连接断了：不撤回，重连后带着摄像头重新发布', async () => {
    const { store } = await boot()
    await store.startCall(CONV, 'Audio')
    ctl.publishErrors = [502]
    await store.toggleCam()
    await settle(5)
    expect(sessions()).toHaveLength(2)
    expect(store.current?.camOn).toBe(true)
    const camera = tracks().find((t) => t.label === 'camera-user')!
    expect(camera.stopped).toBe(false)
    expect(store.localVideo).toBe(camera)
    expect(lastSession().published.map((p) => [p.kind, p.track])).toContainEqual(['Video', camera])
  })

  it('共享屏幕：发布第三条轨道；点浏览器自带的"停止共享"也会取消发布', async () => {
    const { store } = await boot()
    await store.startCall(CONV, 'Video')
    const s = lastSession()
    await store.toggleScreen()
    expect(s.published.map((p) => p.kind)).toEqual(['Audio', 'Video', 'Screen'])
    expect(store.current?.screenOn).toBe(true)
    expect(store.localScreen?.label).toBe('screen')

    tracks().find((t) => t.label === 'screen')!.end()
    await settle()
    expect(s.unpublished).toEqual(['Screen'])
    expect(store.current?.screenOn).toBe(false)
    expect(store.localScreen).toBeNull()
  })

  it('共享屏幕带电脑的声音：画面和声音一起发布、一起撤掉，自己这边显示"正在共享屏幕和电脑的声音"', async () => {
    ctl.screenAudio = true
    const { store } = await boot()
    await store.startCall(CONV, 'Video')
    const s = lastSession()
    await store.toggleScreen()
    expect(s.published.map((p) => [p.kind, p.track.label])).toEqual([['Audio', 'mic'], ['Video', 'camera-user'], ['Screen', 'screen'], ['ScreenAudio', 'screen-audio']])
    expect(store.current).toMatchObject({ screenOn: true, screenAudioOn: true })

    await store.toggleScreen()
    expect(s.unpublished).toEqual(['Screen', 'ScreenAudio'])
    expect(store.current).toMatchObject({ screenOn: false, screenAudioOn: false })
    expect(tracks().filter((t) => t.label.startsWith('screen')).map((t) => t.stopped)).toEqual([true, true])
    // 麦克风不受影响
    expect(tracks().find((t) => t.label === 'mic')!.stopped).toBe(false)
  })

  it('浏览器不给电脑的声音：只共享画面，提示里不说有声音', async () => {
    const { store } = await boot()
    await store.startCall(CONV, 'Video')
    await store.toggleScreen()
    expect(lastSession().published.map((p) => p.kind)).toEqual(['Audio', 'Video', 'Screen'])
    expect(store.current).toMatchObject({ screenOn: true, screenAudioOn: false })
  })

  it('共享着的电脑声音自己断了：只撤声音那一条，画面接着共享', async () => {
    ctl.screenAudio = true
    const { store } = await boot()
    await store.startCall(CONV, 'Video')
    const s = lastSession()
    await store.toggleScreen()
    tracks().find((t) => t.label === 'screen-audio')!.end()
    await settle()
    expect(s.unpublished).toEqual(['ScreenAudio'])
    expect(store.current).toMatchObject({ screenOn: true, screenAudioOn: false })
    expect(tracks().find((t) => t.label === 'screen')!.stopped).toBe(false)
    // 再停共享：只剩画面要撤
    await store.toggleScreen()
    expect(s.unpublished).toEqual(['ScreenAudio', 'Screen'])
  })

  it('共享屏幕和电脑声音时连接断了：重连后四条轨道一起重新发布', async () => {
    ctl.screenAudio = true
    const { store } = await boot()
    await store.startCall(CONV, 'Video')
    await store.toggleScreen()
    lastSession().handlers.onConnectionLost('ice-failed')
    await settle(5)
    expect(sessions()).toHaveLength(2)
    expect(lastSession().published.map((p) => p.kind)).toEqual(['Audio', 'Video', 'Screen', 'ScreenAudio'])
    expect(store.current).toMatchObject({ screenOn: true, screenAudioOn: true })
  })

  it('对方共享屏幕带了电脑的声音：单独一路收下来，和说话的声音分开', async () => {
    const { store } = await boot()
    store.onIncomingCall(incomingFromDad())
    await store.accept()
    store.onTrackPublished({ callId: 'call-1', participantId: 'p-dad', trackName: 'screenaudio-dad', kind: 'ScreenAudio' })
    expect(lastSession().subscriptions).toContainEqual({ participantId: 'p-dad', trackName: 'screenaudio-dad', kind: 'ScreenAudio' })
    const voice = { id: 'voice' }
    const sound = { id: 'sound' }
    lastSession().handlers.onRemoteTrack({ participantId: 'p-dad', trackName: 'audio-dad', kind: 'Audio' }, voice)
    lastSession().handlers.onRemoteTrack({ participantId: 'p-dad', trackName: 'screenaudio-dad', kind: 'ScreenAudio' }, sound)
    expect(store.remote['p-dad']).toMatchObject({ audio: voice, screenAudio: sound })
    lastSession().handlers.onRemoteTrackGone({ participantId: 'p-dad', trackName: 'screenaudio-dad', kind: 'ScreenAudio' })
    expect(store.remote['p-dad']?.screenAudio).toBeUndefined()
    expect(store.remote['p-dad']?.audio).toBe(voice)
  })

  it('共享屏幕被服务器拒绝：撤回本地状态并提示', async () => {
    const { store } = await boot()
    await store.startCall(CONV, 'Video')
    ctl.publishErrors = [409]
    await store.toggleScreen()
    expect(store.current?.screenOn).toBe(false)
    expect(tracks().find((t) => t.label === 'screen')!.stopped).toBe(true)
    expect(store.notice?.key).toBe('calls.screenFailed')
    expect(sessions()).toHaveLength(1)
  })
})

describe('共享屏幕的画质', () => {
  it('持续丢包提示只对当前发布者和当前共享生效，一次共享只提示一次，不改变画质', async () => {
    const { store } = await boot()
    await store.startCall(CONV, 'Video')
    await store.toggleScreen()
    const hint = { callId: store.current!.callId, participantId: store.current!.participantId, trackName: 'screen-now' }
    store.onTrackPublished({ ...hint, kind: 'Screen' })
    store.onScreenReceptionPoor({ ...hint, participantId: 'other-device' })
    store.onScreenReceptionPoor({ ...hint, trackName: 'old' })
    expect(store.notice?.key).not.toBe('calls.screenQuality.poorReception')
    store.onScreenReceptionPoor(hint)
    expect(store.notice?.key).toBe('calls.screenQuality.poorReception')
    const id = store.notice?.id
    store.onScreenReceptionPoor(hint)
    expect(store.notice?.id).toBe(id)
    expect(store.screenQuality).toBe('clear')
  })

  const screenItem = (s = lastSession()) => s.published.find((p) => p.kind === 'Screen')

  it('默认清晰，采集照旧不动；共享之前选好的档位一开始就用上，下次打开网页还在', async () => {
    const { store } = await boot()
    await store.startCall(CONV, 'Video')
    expect(store.screenQuality).toBe('clear')
    await store.toggleScreen()
    expect(screenItem()?.quality).toBe('clear')
    expect(ctl.screenFps).toEqual([])
    await store.toggleScreen()

    await store.setScreenQuality('weak')
    expect(lastSession().qualities).toEqual([])
    await store.toggleScreen()
    expect(screenItem()?.quality).toBe('weak')
    expect(ctl.screenFps).toEqual([10])
    expect((await boot()).store.screenQuality).toBe('weak')
  })

  it('共享当中切换：同一条画面轨道接着用，电脑声音、静音、摄像头都不动', async () => {
    ctl.screenAudio = true
    const { store } = await boot()
    await store.startCall(CONV, 'Video')
    await store.toggleScreen()
    store.toggleMic()
    const s = lastSession()
    const before = [...s.published]
    await store.setScreenQuality('weak')
    await store.setScreenQuality('weak')
    await store.setScreenQuality('smooth')
    expect(s.qualities).toEqual(['weak', 'smooth'])
    expect(ctl.screenFps).toEqual([10, 15])
    expect(s.published).toEqual(before)
    expect(s.unpublished).toEqual([])
    expect(s.replaced).toEqual([])
    expect(tracks().filter((t) => t.label.startsWith('screen')).map((t) => t.stopped)).toEqual([false, false])
    expect(tracks().find((t) => t.label === 'mic')!.enabled).toBe(false)
    expect(store.current).toMatchObject({ micOn: false, camOn: true, screenOn: true, screenAudioOn: true })
    expect(sessions()).toHaveLength(1)
  })

  it('弱网断线：重连后沿用选的档位，电脑声音和静音也还在', async () => {
    ctl.screenAudio = true
    const { store } = await boot()
    await store.startCall(CONV, 'Video')
    await store.toggleScreen()
    store.toggleMic()
    await store.setScreenQuality('weak')
    lastSession().handlers.onConnectionLost('ice-failed')
    await settle(5)
    expect(sessions()).toHaveLength(2)
    expect(screenItem()?.quality).toBe('weak')
    expect(lastSession().published.map((p) => p.kind)).toEqual(['Audio', 'Video', 'Screen', 'ScreenAudio'])
    expect(store.current).toMatchObject({ micOn: false, screenOn: true, screenAudioOn: true })
  })

  it('切换还没完成就断线：不提示失败、不退回，重连按新选的发布', async () => {
    const { store } = await boot()
    await store.startCall(CONV, 'Video')
    await store.toggleScreen()
    let release!: () => void
    ctl.qualityHold = new Promise((r) => { release = r })
    ctl.qualityError = true
    const switching = store.setScreenQuality('weak')
    lastSession().handlers.onConnectionLost('ice-failed')
    release()
    await switching
    await settle(5)
    expect(store.screenQuality).toBe('weak')
    expect(store.notice).toBeNull()
    expect(screenItem()?.quality).toBe('weak')
  })

  it('浏览器换不了：退回真正在用的档位并提示，共享和通话照旧', async () => {
    const { store } = await boot()
    await store.startCall(CONV, 'Video')
    await store.toggleScreen()
    await store.setScreenQuality('smooth')
    ctl.qualityError = true
    await store.setScreenQuality('weak')
    expect(store.screenQuality).toBe('smooth')
    expect(localStorage.getItem('calls.screenQuality')).toBe('smooth')
    expect(store.notice).toMatchObject({ key: 'calls.screenQuality.failed', type: 'warning' })
    expect(ctl.screenFps).toEqual([15])
    expect(store.current?.screenOn).toBe(true)
    expect(sessions()).toHaveLength(1)
  })
})

describe('断线与重连', () => {
  it('媒体连接断了：重新加入换新连接，本地轨道接着用，状态照旧', async () => {
    const { store } = await boot()
    store.onIncomingCall(incomingFromDad())
    await store.accept()
    store.toggleMic()
    const first = lastSession()
    first.handlers.onRemoteTrack({ participantId: 'p-dad', trackName: 'audio-dad', kind: 'Audio' }, 'AUDIO')

    first.handlers.onConnectionLost('ice-failed')
    expect(store.current?.phase).toBe('reconnecting')
    await settle(5)
    expect(first.closed).toBe(true)
    expect(sessions()).toHaveLength(2)
    expect(ctl.joins).toEqual(['call-1', 'call-1'])
    expect(store.current).toMatchObject({ participantId: 'p-me-2', phase: 'active', micOn: false })
    const second = lastSession()
    // 同一条麦克风、摄像头轨道（没有重新申请权限）
    expect(second.published.map((p) => p.track)).toEqual(first.published.map((p) => p.track))
    expect(second.subscriptions).toHaveLength(2)
    expect(tracks().filter((t) => t.label === 'mic')).toHaveLength(1)
    // 新的参与者默认"麦克风开"，要把静音状态重新告诉服务器
    expect(ctl.states.at(-1)).toEqual(['call-1', false, true])
    // 旧连接上的画面已经无效
    expect(store.remote).toEqual({})
  })

  it('重连时服务器广播"旧身份被顶掉"（可能比 join 的响应先到）：不当成是别的设备接听了', async () => {
    const { store } = await boot()
    store.onIncomingCall(incomingFromDad())
    await store.accept()
    const first = lastSession()
    // join 的响应还没回来，服务器已经把旧参与者标成 replaced 广播出来
    first.handlers.onConnectionLost('ice-failed')
    store.onParticipantLeft({ callId: 'call-1', participantId: 'p-me-1', userId: ME, reason: 'replaced' })
    await settle(5)
    expect(store.current).toMatchObject({ participantId: 'p-me-2', phase: 'active' })
    expect(store.notice?.key).not.toBe('calls.replaced')
    expect(ctl.leaves).toEqual([])
    // 真的被别的设备顶掉（不是自己重连）仍然收场
    store.onParticipantLeft({ callId: 'call-1', participantId: 'p-me-2', userId: ME, reason: 'replaced' })
    expect(store.current).toBeNull()
    expect(store.notice?.key).toBe('calls.replaced')
  })

  it('重连时通话已经结束：直接收场', async () => {
    const { store } = await boot()
    store.onIncomingCall(incomingFromDad())
    await store.accept()
    ctl.joinErrors = [410]
    lastSession().handlers.onConnectionLost('ice-failed')
    await settle(5)
    expect(store.current).toBeNull()
    expect(store.notice?.key).toBe('calls.ended')
    expect(tracks().every((t) => t.stopped)).toBe(true)
  })

  it('第一次发布就失败（Cloudflare 报错）：自动重连一次后恢复', async () => {
    const { store } = await boot()
    store.onIncomingCall(incomingFromDad())
    ctl.publishErrors = [502]
    expect(await store.accept()).toBe(true)
    await settle(5)
    expect(sessions()).toHaveLength(2)
    expect(sessions()[0]!.closed).toBe(true)
    expect(store.current?.phase).toBe('active')
    expect(lastSession().published.map((p) => p.kind)).toEqual(['Audio', 'Video'])
  })

  it('被别的设备顶掉：本地收场，不通知服务器', async () => {
    const { store } = await boot()
    store.onIncomingCall(incomingFromDad())
    await store.accept()
    store.onParticipantLeft({ callId: 'call-1', participantId: 'p-me-1', userId: ME, reason: 'replaced' })
    expect(store.current).toBeNull()
    expect(store.notice?.key).toBe('calls.replaced')
    expect(ctl.leaves).toEqual([])
    expect(ctl.joins).toEqual(['call-1'])
  })

  it('加入响应晚到 30 秒，拿到席位立即发心跳，超时结束有独立提示', async () => {
    vi.useFakeTimers()
    const { store } = await boot()
    const { callsApi } = await import('@/features/calls/api')
    const join = callsApi.join
    vi.spyOn(callsApi, 'join').mockImplementationOnce(async (...args) => {
      const joined = await join(...args)
      await new Promise(resolve => setTimeout(resolve, 30_000))
      return joined
    })
    const call = incomingFromDad()
    store.onIncomingCall(call)
    const accepted = store.accept()
    await vi.advanceTimersByTimeAsync(29_999)
    expect(ctl.heartbeats).toBe(0)
    await vi.advanceTimersByTimeAsync(1)
    expect(await accepted).toBe(true)
    expect(ctl.heartbeatPids).toEqual(['p-me-1'])
    store.onCallUpdated({ ...call, endedAt: new Date().toISOString(), endReason: 'TimedOut' })
    expect(store.notice?.key).toBe('calls.timedOut')
    expect(store.current).toBeNull()
  })

  it('被服务器按掉线清理（心跳 410）：对账后重新加入', async () => {
    vi.useFakeTimers()
    const { store } = await boot()
    store.onIncomingCall(incomingFromDad())
    await store.accept()
    await vi.advanceTimersByTimeAsync(10_000)
    expect(ctl.heartbeats).toBe(2)
    expect(sessions()).toHaveLength(1)

    // 服务器已经把我清掉了
    const server = ctl.server['call-1'] as unknown as CallDto
    server.participants = server.participants.filter((p) => p.userId !== ME)
    ctl.heartbeatError = 410
    await vi.advanceTimersByTimeAsync(10_000)
    ctl.heartbeatError = 0
    await vi.advanceTimersByTimeAsync(50)
    expect(ctl.joins).toEqual(['call-1', 'call-1'])
    expect(store.current).toMatchObject({ participantId: 'p-me-2', phase: 'active' })
    expect(ctl.heartbeatPids.at(-1)).toBe('p-me-2')
  })

  it('被别的设备顶掉而没收到通知：心跳带上自己的身份，410 replaced 时就地收场，不重新加入', async () => {
    vi.useFakeTimers()
    const { store } = await boot()
    store.onIncomingCall(incomingFromDad())
    await store.accept()
    await vi.advanceTimersByTimeAsync(10_000)
    expect(ctl.heartbeatPids).toEqual(['p-me-1', 'p-me-1'])

    ctl.heartbeatError = 410
    ctl.heartbeatDetail = 'replaced'
    await vi.advanceTimersByTimeAsync(10_000)
    expect(store.current).toBeNull()
    expect(store.notice?.key).toBe('calls.replaced')
    expect(ctl.joins).toEqual(['call-1'])
    expect(ctl.leaves).toEqual([])
  })

  it('切回前台对账时发现我在别的设备上：收场，不把那台设备顶掉', async () => {
    const { store } = await boot()
    store.onIncomingCall(incomingFromDad())
    await store.accept()
    await settle()
    const server = ctl.server['call-1'] as unknown as CallDto
    server.participants = [...server.participants.filter((p) => p.id !== 'p-me-1'), participant('p-me-other-device', ME)]
    store.onParticipantJoined({ callId: 'call-1', participant: participant('p-dad', DAD, DAD_TRACKS) })
    await store.refresh()
    await settle()
    expect(store.current).toBeNull()
    expect(store.notice?.key).toBe('calls.replaced')
    expect(ctl.joins).toEqual(['call-1'])
  })

  it('重连时带上原来的身份；服务器说已被别的设备顶掉就收场', async () => {
    vi.useFakeTimers()
    const { store } = await boot()
    store.onIncomingCall(incomingFromDad())
    await store.accept()
    ctl.joinErrors.push(410)
    ctl.joinErrorDetails.push('replaced')
    lastSession().handlers.onConnectionLost('ice-failed')
    await vi.advanceTimersByTimeAsync(10)
    expect(ctl.joinReplacing).toEqual([undefined, 'p-me-1'])
    expect(store.current).toBeNull()
    expect(store.notice?.key).toBe('calls.replaced')
  })

  it('别人离开：清掉他的画面和订阅', async () => {
    const { store } = await boot()
    store.onIncomingCall(incomingFromDad())
    await store.accept()
    const s = lastSession()
    s.handlers.onRemoteTrack({ participantId: 'p-dad', trackName: 'video-dad', kind: 'Video' }, 'VIDEO')
    store.onParticipantLeft({ callId: 'call-1', participantId: 'p-dad', userId: DAD, reason: 'left' })
    expect(store.remote).toEqual({})
    expect(s.subscriptions).toEqual([])
    expect(store.others).toEqual([])
    // 我还在通话里（群聊 / 客厅里别人走了不影响我）
    expect(store.current?.callId).toBe('call-1')
  })
})

describe('切回前台', () => {
  let visibility: 'visible' | 'hidden' = 'visible'
  beforeEach(() => {
    visibility = 'visible'
    Object.defineProperty(document, 'visibilityState', { configurable: true, get: () => visibility })
  })
  const setVisible = (v: 'visible' | 'hidden') => {
    visibility = v
    document.dispatchEvent(new Event('visibilitychange'))
  }

  it('桌面切到别的标签页一会儿：采集和心跳照常，回来只对账、不重连', async () => {
    vi.useFakeTimers()
    const { store } = await boot()
    store.onIncomingCall(incomingFromDad())
    await store.accept()
    // 之前的用例留下的 store 也挂在同一个 document 上：只看这一个 store 的身份有没有换
    const pid = store.current!.participantId
    setVisible('hidden')
    await vi.advanceTimersByTimeAsync(40_000)
    setVisible('visible')
    await vi.advanceTimersByTimeAsync(50)
    expect(store.current?.participantId).toBe(pid)
    expect(store.current?.phase).toBe('active')
  })

  it('手机后台页面被冻结（心跳停了）：回来重新加入、重新发布', async () => {
    vi.useFakeTimers()
    const { store } = await boot()
    store.onIncomingCall(incomingFromDad())
    await store.accept()
    const pid = store.current!.participantId
    setVisible('hidden')
    // 冻结：时间过去了，定时器一次没跑
    vi.setSystemTime(Date.now() + 60_000)
    setVisible('visible')
    await vi.advanceTimersByTimeAsync(50)
    expect(store.current?.participantId).not.toBe(pid)
    expect(store.current?.phase).toBe('active')
  })
})

describe('客厅与通知入口', () => {
  it('掉线期间客厅被清场，对账遇到服务器拒绝恢复旧席位就停止采集', async () => {
    const room = call('room', { roomSlug: 'living-room', conversationId: null, type: 'Meeting' })
    ctl.rooms = [room]
    ctl.server.room = room
    const { store } = await boot()
    await store.join(room.id)
    await settle()
    room.participants = []
    ctl.joinErrors.push(410)
    await store.refresh()
    await settle()
    expect(ctl.joinReplacing).toEqual([undefined, 'p-me-1'])
    expect(ctl.joins).toEqual([room.id])
    expect(store.current).toBeNull()
    expect(tracks().every((t) => t.stopped)).toBe(true)
  })
  it('客厅不响铃；进去之后直接是通话中，离开后房间还在', async () => {
    const room = call('room-1', { conversationId: null, roomSlug: 'living-room', type: 'Meeting', startedBy: DAD, participants: [participant('p-dad', DAD, DAD_TRACKS)] })
    ctl.rooms = [room]
    ctl.server['room-1'] = room
    const { store } = await boot()
    expect(store.incoming).toBeNull()
    expect(store.rooms.map((r) => r.id)).toEqual(['room-1'])
    expect(store.ongoing).toEqual([])

    expect(await store.join('room-1')).toBe(true)
    expect(store.current).toMatchObject({ phase: 'active', camOn: true })
    expect(lastSession().subscriptions).toHaveLength(2)
    await store.hangup()
    expect(store.rooms.map((r) => r.id)).toEqual(['room-1'])
    expect(store.rooms[0]!.participants.map((p) => p.userId)).toEqual([DAD])
  })

  it('从通知点"接听"进来：直接接；只是点开通知则弹来电窗', async () => {
    const { store } = await boot()
    incomingFromDad()
    await store.openFromLink('call-1')
    expect(store.incoming?.id).toBe('call-1')
    expect(store.current).toBeNull()

    await store.openFromLink('call-1', 'answer')
    expect(store.current?.callId).toBe('call-1')
    expect(store.incoming).toBeNull()

    // 通知点晚了，通话已经结束
    ctl.server['call-9'] = call('call-9', { endedAt: new Date().toISOString(), endReason: 'Missed' })
    await store.openFromLink('call-9', 'answer')
    expect(store.notice?.key).toBe('calls.alreadyEnded')
    expect(store.current?.callId).toBe('call-1')
  })
})

describe('重连遥测', () => {
  const lastUpload = () => ctl.telemetry.at(-1)!

  it('连接断了：记下原因、哪条连接、各阶段耗时，重建完成后上报到新的参与者行；等到对方的媒体再补报一次', async () => {
    const { store } = await boot()
    store.onIncomingCall(incomingFromDad())
    await store.accept()
    expect(ctl.telemetry).toEqual([])

    lastSession().handlers.onConnectionLost('ice-disconnected', 'subscribe')
    await settle(5)
    expect(store.current).toMatchObject({ participantId: 'p-me-2', phase: 'active' })
    expect(ctl.telemetry).toHaveLength(1)
    const first = lastUpload()
    expect(first.pid).toBe('p-me-2')
    expect(first.keepalive).toBe(false)
    expect(first.report).toMatchObject({ rebuilds: 1, reasons: { 'ice-disconnected': 1 }, leave: null })
    expect(first.report.events).toHaveLength(1)
    expect(first.report.events[0]).toMatchObject({ reason: 'ice-disconnected', connection: 'subscribe', outcome: 'ok', attempts: 1, firstRemoteMs: null, pullRetries: 0 })
    expect(first.report.events[0]!.joinMs).toEqual(expect.any(Number))
    expect(first.report.events[0]!.publishMs).toEqual(expect.any(Number))
    expect(first.report.events[0]!.readyMs).toEqual(expect.any(Number))

    // 新连接上先拉不到两次，再收到对方的声音
    lastSession().handlers.onPullRetry?.(1)
    lastSession().handlers.onPullRetry?.(2)
    lastSession().handlers.onRemoteTrack({ participantId: 'p-dad', trackName: 'audio-dad', kind: 'Audio' }, 'AUDIO')
    expect(ctl.telemetry).toHaveLength(2)
    expect(lastUpload().report.pullRetries).toBe(2)
    expect(lastUpload().report.events[0]).toMatchObject({ pullRetries: 2, firstRemoteMs: expect.any(Number) })
    // 之后的轨道不再触发上报
    lastSession().handlers.onRemoteTrack({ participantId: 'p-dad', trackName: 'video-dad', kind: 'Video' }, 'VIDEO')
    expect(ctl.telemetry).toHaveLength(2)

    // 挂断：带着离开方式再报一次，keepalive
    await store.hangup()
    expect(lastUpload()).toMatchObject({ pid: 'p-me-2', keepalive: true, report: { leave: 'hangup', rebuilds: 1 } })
  })

  it.each([
    ['publish', 'publish', 'publish-error'],
    ['subscribe', 'subscribe', 'subscribe-error'],
    ['transport-closed', 'publish', 'transport-closed'],
    ['something-new', undefined, 'session-other'],
  ])('连接层的原因 %s 记成 %s / %s', async (raw, connection, code) => {
    const { store } = await boot()
    await store.startCall(CONV, 'Audio')
    lastSession().handlers.onConnectionLost(raw, connection)
    await settle(5)
    expect(lastUpload().report.events[0]).toMatchObject({ reason: code, connection: connection ?? null })
  })

  it('服务器按心跳超时清掉了我：原因记成 server-timeout；对账发现已不在通话里记成 server-removed', async () => {
    const { store } = await boot()
    store.onIncomingCall(incomingFromDad())
    await store.accept()
    store.onParticipantLeft({ callId: 'call-1', participantId: 'p-me-1', userId: ME, reason: 'timeout' })
    await settle(5)
    expect(lastUpload().report.events.map((e) => [e.reason, e.connection, e.outcome])).toEqual([['server-timeout', null, 'ok']])

    // 服务器那边我已经不在了（快照里只剩爸爸）
    const c = ctl.server['call-1'] as CallDto
    c.participants = c.participants.filter((p) => p.userId !== ME)
    await store.refresh()
    await settle(5)
    expect(lastUpload().report.reasons).toEqual({ 'server-timeout': 1, 'server-removed': 1 })
    expect(lastUpload().report.events.map((e) => e.reason)).toEqual(['server-timeout', 'server-removed'])
  })

  it('重连时通话已经结束：这一次记成 ended，离开方式 ended', async () => {
    const { store } = await boot()
    store.onIncomingCall(incomingFromDad())
    await store.accept()
    ctl.joinErrors = [410]
    lastSession().handlers.onConnectionLost('ice-failed', 'publish')
    await settle(5)
    expect(store.current).toBeNull()
    expect(lastUpload()).toMatchObject({ pid: 'p-me-1', keepalive: true })
    expect(lastUpload().report.leave).toBe('ended')
    expect(lastUpload().report.events).toMatchObject([{ reason: 'ice-failed', outcome: 'ended', attempts: 1, joinMs: null }])
  })

  it('对方挂断（通话结束）、被别的设备顶掉：离开方式分别是 ended、replaced', async () => {
    const { store } = await boot()
    const c = incomingFromDad()
    store.onIncomingCall(c)
    await store.accept()
    store.onCallUpdated({ ...c, endedAt: new Date().toISOString(), endReason: 'Completed' })
    expect(lastUpload().report.leave).toBe('ended')

    incomingFromDad('call-2')
    await store.join('call-2')
    store.onParticipantLeft({ callId: 'call-2', participantId: store.current!.participantId, userId: ME, reason: 'replaced' })
    expect(lastUpload().report.leave).toBe('replaced')
    // 换了一通通话：从头记
    expect(lastUpload().report.rebuilds).toBe(0)
  })

  it('关页面：带 unload 用 keepalive 报出去；往返缓存恢复后清掉', async () => {
    const { store } = await boot()
    await store.startCall(CONV, 'Audio')
    window.dispatchEvent(new Event('pagehide'))
    expect(lastUpload()).toMatchObject({ keepalive: true, report: { leave: 'unload' } })
    window.dispatchEvent(new PageTransitionEvent('pageshow', { persisted: true }))
    lastSession().handlers.onConnectionLost('ice-failed', 'publish')
    await settle(5)
    expect(lastUpload().report.leave).toBeNull()
  })

  it('最多留 32 条，总次数照记', async () => {
    const { store } = await boot()
    await store.startCall(CONV, 'Audio')
    for (let i = 0; i < 35; i++) {
      // 每轮真的连通过一次，重连轮数清零，不会因为"连续重连太多轮"放弃
      lastSession().handlers.onState?.('connected')
      lastSession().handlers.onConnectionLost('ice-failed', 'publish')
      await settle(2)
    }
    expect(store.current?.phase).toBe('outgoing')
    expect(lastUpload().report.rebuilds).toBe(35)
    expect(lastUpload().report.reasons).toEqual({ 'ice-failed': 35 })
    expect(lastUpload().report.events).toHaveLength(32)
  })

  it.each(['throw', 'reject'] as const)('上报出错（%s）不影响重连和挂断', async (how) => {
    const { store } = await boot()
    store.onIncomingCall(incomingFromDad())
    await store.accept()
    ctl.telemetryError = how
    lastSession().handlers.onConnectionLost('ice-failed', 'publish')
    await settle(5)
    expect(store.current).toMatchObject({ participantId: 'p-me-2', phase: 'active' })
    expect(lastSession().published.map((p) => p.kind)).toEqual(['Audio', 'Video'])
    await store.hangup()
    expect(store.current).toBeNull()
    expect(ctl.leaves).toEqual(['call-1'])
  })
})

describe('通话报告', () => {
  const lastUpload = () => ctl.telemetry.at(-1)!

  it.each([
    ['应用里的来电窗接听', 'dialog'],
    ['点通知正文打开、在来电窗里接', 'notification'],
    ['点通知上的“接听”', 'notification-answer'],
    ['自己打出去', 'caller'],
    ['进客厅', 'room'],
    ['加入别人进行中的通话', null],
  ] as const)('从哪儿进来的：%s → %s', async (_name, entry) => {
    const { store } = await boot()
    if (entry === 'dialog') {
      store.onIncomingCall(incomingFromDad())
      await store.accept()
    } else if (entry === 'notification') {
      incomingFromDad()
      await store.openFromLink('call-1')
      await store.accept()
    } else if (entry === 'notification-answer') {
      incomingFromDad()
      await store.openFromLink('call-1', 'answer')
    } else if (entry === 'caller') {
      await store.startCall(CONV, 'Audio')
    } else if (entry === 'room') {
      ctl.server.room = call('room', { roomSlug: 'living-room', conversationId: null })
      ctl.rooms = [ctl.server.room]
      await store.refresh()
      await store.join('room')
    } else {
      const c = incomingFromDad()
      c.answeredAt = new Date().toISOString()
      ctl.active = [c]
      await store.refresh()
      await store.join('call-1')
    }
    expect(store.current).not.toBeNull()
    await store.hangup()
    expect(lastUpload().report.startup?.entry).toBe(entry)
  })

  it('第一次接通的分段：拿麦克风、加入、发布各自的耗时，接听、播放、自动播放被拦；环境', async () => {
    const { store } = await boot()
    await store.startCall(CONV, 'Video')
    store.onCallUpdated({ ...(ctl.server['call-new'] as CallDto), answeredAt: new Date().toISOString() })
    lastSession().handlers.onRemoteTrack({ participantId: 'p-dad', trackName: 'audio-dad', kind: 'Audio' }, 'AUDIO')
    store.noteAudioPlaying()
    store.notePlaybackBlocked()
    store.notePlaybackBlocked()
    await store.hangup()
    const r = lastUpload().report
    expect(r.startup).toMatchObject({
      entry: 'caller', micMs: expect.any(Number), joinMs: expect.any(Number), publishMs: expect.any(Number),
      ringMs: expect.any(Number), firstRemoteTrackMs: expect.any(Number), firstAudioPlayingMs: expect.any(Number),
      // 假连接不报连接状态，也没有声音包
      pubConnectedMs: null, subConnectedMs: null, firstAudioPacketMs: null,
    })
    expect(r.playback).toEqual({ blocked: 2 })
    expect(r.env).toMatchObject({ build: 'dev', standalone: false, browser: expect.any(String), platform: expect.any(String) })
    expect(r.page).toMatchObject({ hiddenCount: 0, heartbeatFailed: 0 })
  })

  it('第一次接通完成（发布成功、收到对方第一个声音包）立刻报一次，之后每 60 秒一次', async () => {
    vi.useFakeTimers()
    ctl.voicePackets = 50
    const { store } = await boot()
    store.onIncomingCall(incomingFromDad())
    await store.accept()
    expect(ctl.telemetry).toEqual([])
    await vi.advanceTimersByTimeAsync(2100)
    expect(ctl.telemetry).toHaveLength(1)
    expect(lastUpload()).toMatchObject({ pid: 'p-me-1', keepalive: false, report: { leave: null, startup: { entry: 'dialog', firstAudioPacketMs: expect.any(Number) } } })
    await vi.advanceTimersByTimeAsync(57_000)
    expect(ctl.telemetry).toHaveLength(1)
    await vi.advanceTimersByTimeAsync(4000)
    expect(ctl.telemetry).toHaveLength(2)
    await vi.advanceTimersByTimeAsync(60_000)
    expect(ctl.telemetry).toHaveLength(3)
    expect(ctl.telemetry.every((u) => u.pid === 'p-me-1' && !u.keepalive)).toBe(true)
    // 心跳的最大间隔有数
    expect(lastUpload().report.page?.maxHeartbeatGapMs).toBeGreaterThanOrEqual(10_000)
    // 收场后不再报
    await store.hangup()
    const n = ctl.telemetry.length
    await vi.advanceTimersByTimeAsync(180_000)
    expect(ctl.telemetry).toHaveLength(n)
  })

  it('一直没收到对方的声音：进入满 15 秒也先报一次', async () => {
    vi.useFakeTimers()
    const { store } = await boot()
    await store.startCall(CONV, 'Audio')
    await vi.advanceTimersByTimeAsync(13_000)
    expect(ctl.telemetry).toEqual([])
    await vi.advanceTimersByTimeAsync(3000)
    expect(ctl.telemetry).toHaveLength(1)
    expect(lastUpload().report.startup).toMatchObject({ entry: 'caller', firstAudioPacketMs: null })
  })

  it.each(['update', 'stale-chunk', 'reauth'] as const)('关页面是我们自己发起的（%s）：离开方式记成它', async (reason) => {
    const { store } = await boot()
    const { markNavigation } = await import('@/pwa/navigationReason')
    await store.startCall(CONV, 'Audio')
    markNavigation(reason)
    window.dispatchEvent(new Event('pagehide'))
    expect(lastUpload()).toMatchObject({ keepalive: true, report: { leave: reason } })
  })

  it('心跳失败、麦克风被拔又找回来、摄像头被拔：计数', async () => {
    vi.useFakeTimers()
    const { store } = await boot()
    store.onIncomingCall(incomingFromDad())
    await store.accept()
    ctl.heartbeatError = 503
    await vi.advanceTimersByTimeAsync(20_000)
    ctl.heartbeatError = 0
    tracks().find((t) => t.label === 'mic')!.end()
    await vi.advanceTimersByTimeAsync(10)
    tracks().find((t) => t.label === 'camera-user')!.end()
    await vi.advanceTimersByTimeAsync(10)
    await store.hangup()
    const r = lastUpload().report
    expect(r.page?.heartbeatFailed).toBe(2)
    expect(r.capture).toMatchObject({ micEnded: 1, micRecovered: 1, micRecoverFailed: 0, camEnded: 1, camFailed: 0 })
  })

  it('进通话之前就失败：报页面事件（麦克风的原因 / http + 状态码），不报通话报告', async () => {
    const { store } = await boot()
    store.onIncomingCall(incomingFromDad())
    ctl.micError = 'NotAllowedError'
    expect(await store.accept()).toBe(false)
    ctl.micError = null
    ctl.joinErrors = [503]
    expect(await store.accept()).toBe(false)
    expect(ctl.clientEvents).toEqual([['call-prejoin', 'denied'], ['call-prejoin', 'http503']])
    expect(ctl.telemetry).toEqual([])
  })
})

describe('订阅侧单独重建', () => {
  const AUDIO = { participantId: 'p-dad', trackName: 'audio-dad', kind: 'Audio' }
  const lastUpload = () => ctl.telemetry.at(-1)!

  async function inCall() {
    ctl.pullGeneration = 0
    const app = await boot()
    app.store.onIncomingCall(incomingFromDad())
    await app.store.accept()
    const s = lastSession()
    s.handlers.onRemoteTrack(AUDIO, 'OLD-AUDIO')
    return { ...app, s }
  }

  it('加入时服务器给的代号交给会话；重连后的新会话也带上', async () => {
    const { s } = await inCall()
    expect(s.options).toEqual({ pullGeneration: 0 })
    s.handlers.onConnectionLost('ice-failed', 'publish')
    await settle(5)
    expect(lastSession().options).toEqual({ pullGeneration: 0 })
  })

  it('服务器没给代号（老版本 / 没开）：会话照旧不带', async () => {
    const { store } = await boot()
    store.onIncomingCall(incomingFromDad())
    await store.accept()
    expect(lastSession().options).toEqual({ pullGeneration: undefined })
  })

  it('成功：同一个身份、同一个会话，不重新加入、不重新发布；麦克风、心跳照旧，对方的声音换成新连接上的；报一次遥测', async () => {
    const { store, s } = await inCall()
    store.toggleMic()
    const published = s.published.map((p) => p.track)
    const telemetryBefore = ctl.telemetry.length

    s.handlers.onSubscriberRepairStart?.('ice-failed')
    s.handlers.onRemoteTrackGone(AUDIO)
    expect(store.remote['p-dad']?.audio).toBeUndefined()
    expect(store.current).toMatchObject({ participantId: 'p-me-1', phase: 'active', micOn: false })

    s.handlers.onRemoteTrack(AUDIO, 'NEW-AUDIO')
    s.handlers.onFirstConnected?.('subscribe')
    s.handlers.onSubscriberRepairEnd?.('ok')
    await settle(5)

    expect(store.remote['p-dad']?.audio).toBe('NEW-AUDIO')
    expect(sessions()).toEqual([s])
    expect(s.closed).toBe(false)
    expect(ctl.joins).toEqual(['call-1'])
    expect(s.published.map((p) => p.track)).toEqual(published)
    expect(store.current).toMatchObject({ participantId: 'p-me-1', phase: 'active', micOn: false })
    expect(ctl.heartbeatPids.every((pid) => pid === 'p-me-1')).toBe(true)
    expect(ctl.telemetry).toHaveLength(telemetryBefore + 1)
    expect(lastUpload().pid).toBe('p-me-1')
    expect(lastUpload().report.events).toHaveLength(1)
    expect(lastUpload().report.events[0]).toMatchObject({ reason: 'ice-failed', connection: 'subscribe', outcome: 'ok', repair: 'ok' })
  })

  it('没成：这一次记成 fallback，接着照旧整体重连（重新加入、新会话、新身份）', async () => {
    const { store, s } = await inCall()
    s.handlers.onSubscriberRepairStart?.('ice-disconnected')
    s.handlers.onSubscriberRepairEnd?.('fallback')
    s.handlers.onConnectionLost('ice-disconnected', 'subscribe')
    await settle(5)
    expect(s.closed).toBe(true)
    expect(ctl.joins).toEqual(['call-1', 'call-1'])
    expect(store.current).toMatchObject({ participantId: 'p-me-2', phase: 'active' })
    const events = lastUpload().report.events
    expect(events).toHaveLength(2)
    expect(events[0]).toMatchObject({ reason: 'ice-disconnected', connection: 'subscribe', outcome: 'failed', repair: 'fallback' })
    expect(events[1]).toMatchObject({ reason: 'ice-disconnected', connection: 'subscribe', outcome: 'ok' })
    expect(events[1]!.repair).toBeUndefined()
  })

  it('重建当中挂断：这一次记成取消，离开方式照旧', async () => {
    const { store, s } = await inCall()
    s.handlers.onSubscriberRepairStart?.('transport-closed')
    await store.hangup()
    expect(s.closed).toBe(true)
    expect(lastUpload()).toMatchObject({ keepalive: true, report: { leave: 'hangup' } })
    expect(lastUpload().report.events[0]).toMatchObject({ reason: 'transport-closed', outcome: 'aborted', repair: 'cancelled' })
    // 关掉之后会话迟到的回调不再记账
    s.handlers.onSubscriberRepairEnd?.('ok')
    expect(lastUpload().report.events[0]).toMatchObject({ repair: 'cancelled' })
  })

  it('重建当中别的原因要整体重建（被服务器清理）：这一次记成取消，再记那次整体重建', async () => {
    const { store, s } = await inCall()
    s.handlers.onSubscriberRepairStart?.('ice-failed')
    store.onParticipantLeft({ callId: 'call-1', participantId: 'p-me-1', userId: ME, reason: 'timeout' })
    await settle(5)
    expect(ctl.joins).toEqual(['call-1', 'call-1'])
    const events = lastUpload().report.events
    expect(events[0]).toMatchObject({ reason: 'ice-failed', repair: 'cancelled' })
    expect(events[1]).toMatchObject({ outcome: 'ok' })
    expect(events[1]!.repair).toBeUndefined()
  })
})
