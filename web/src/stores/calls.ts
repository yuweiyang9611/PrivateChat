import { defineStore } from 'pinia'
import { computed, onScopeDispose, ref, shallowRef, watch } from 'vue'
import { api } from '@/api/client'
import { callsApi, type CallConfigDto, type CallDto, type CallType, type ParticipantDto } from '@/features/calls/api'
import { callFailureKey, createCallController, logCall, type CallNotice, type CurrentCall, type RemoteMedia } from '@/features/calls/CallController'
import { callsSupported } from '@/features/calls/rtc/media'
import type { TrackKind } from '@/features/calls/rtc/RealtimeSession'
import { loadScreenQuality, type ScreenQuality } from '@/features/calls/rtc/screenQuality'
import type { CallEntry } from '@/features/calls/telemetry'
import { useConversationsStore } from './conversations'
import { useDriveUploadsStore } from './driveUploads'
import { useSessionStore } from './session'

export { RESTART_DELAYS_MS } from '@/features/calls/CallController'
export type { CallNotice, CallPhase, CurrentCall, RemoteMedia } from '@/features/calls/CallController'

export interface ParticipantEvent { callId: string; participant: ParticipantDto }
export interface ParticipantLeftEvent { callId: string; participantId: string; userId: string; reason: string }
export interface TrackEvent { callId: string; participantId: string; trackName: string; kind: TrackKind }
export interface CallDeclinedEvent { callId: string; userId: string }

/** 共享屏幕的人重连时，看的人那边画面位置（和全屏）留多久等他重新发布 */
export const SHARER_REJOIN_MS = 10_000

/** 快照和 SignalR 共同维护进行中的通话、来电与客厅。界面通过 shallowRef 获取控制器持有的媒体轨道。 */
export const useCallsStore = defineStore('calls', () => {
  const config = ref<CallConfigDto | null>(null)
  const calls = ref<Record<string, CallDto>>({})
  const incomingId = ref<string | null>(null)
  const current = ref<CurrentCall | null>(null)
  /** participantId → 订阅到的远端轨道 */
  const remote = shallowRef<Record<string, RemoteMedia>>({})
  const localVideo = shallowRef<MediaStreamTrack | null>(null)
  const localScreen = shallowRef<MediaStreamTrack | null>(null)
  /** 共享屏幕的画质档位：记在这个浏览器里 */
  const screenQuality = ref<ScreenQuality>(loadScreenQuality())
  /** 刚才还在共享屏幕、连接被新的顶掉（重连）的人：userId → 等到什么时候（毫秒时间戳）。过了这个时间还没重新共享就不等了 */
  const sharerRejoining = ref<Record<string, number>>({})
  const notice = ref<CallNotice | null>(null)
  /** 正在申请权限 / 加入中：按钮置灰，避免连点 */
  const entering = ref(false)
  /** 正在发起（建单聊、建通话）：和 entering 一起防连点，免得点两下建出两通通话 */
  const starting = ref(false)
  const busy = computed(() => entering.value || starting.value)
  /** 正在开关 / 切换摄像头：getUserMedia 要等一会儿，连点会多开一个摄像头且关不掉 */
  const camBusy = ref(false)

  let ringTimer: ReturnType<typeof setTimeout> | undefined
  let noticeSeq = 0
  /** 已经拒接 / 忽略过的来电，重连刷新时不再响 */
  const dismissed = new Set<string>()
  /** 点通知正文打开、正在来电窗里响的那通（遥测：接听时记成 notification 而不是 dialog） */
  let ringingFromNotification: string | null = null
  const me = (): string | undefined => useSessionStore().user?.id
  let identityRevision = 0
  /** refresh 的先后：每次发出 +1；appliedRefresh 是已经用上的那一次 */
  let refreshSeq = 0
  let appliedRefresh = 0
  type CallChange = (list: Record<string, CallDto>) => void
  const inFlightChanges = new Set<CallChange[]>()

  // 立即更新界面；每个在途列表响应还要重放请求发出后的变更。响铃等副作用只在收到事件时执行。
  function applyChange(change: CallChange): void {
    change(calls.value)
    for (const changes of inFlightChanges) changes.push(change)
  }
  const enabled = computed(() => !!config.value?.enabled)
  const incoming = computed(() => (incomingId.value ? calls.value[incomingId.value] ?? null : null))
  const currentCall = computed(() => (current.value ? calls.value[current.value.callId] ?? null : null))
  const rooms = computed(() => Object.values(calls.value).filter((c) => c.roomSlug))
  /** 进行中、可以加入的通话（不含会议室） */
  const ongoing = computed(() => Object.values(calls.value).filter((c) => !c.roomSlug && !c.endedAt))
  /** 当前通话里除我之外的参与者 */
  const others = computed<ParticipantDto[]>(() => {
    const c = current.value
    return (currentCall.value?.participants ?? []).filter((p) => p.id !== c?.participantId && p.userId !== me())
  })

  const controller = createCallController({
    current, localVideo, localScreen, screenQuality, remote, camBusy, others, notify,
    userId: me,
    heartbeatMs: () => (config.value?.heartbeatSeconds ?? 10) * 1000,
    hasPendingUploads: () => useDriveUploadsStore().unfinished > 0,
    isDismissed: (id) => dismissed.has(id),
    saveSnapshot(call, preserveAnswer = false) {
      // 重连时，别用较早的加入快照盖掉 SignalR 已经送到的接听时间。
      const previousAnswer = preserveAnswer ? calls.value[call.id]?.answeredAt : null
      const snapshot = previousAnswer && !call.answeredAt ? { ...call, answeredAt: previousAnswer } : call
      applyChange(list => { list[call.id] = snapshot })
      return calls.value[call.id]!
    },
    onJoined(id) {
      dismissed.delete(id)
      if (incomingId.value === id) clearIncoming()
    },
    onJoinExpired(id) {
      if (incomingId.value === id) clearIncoming()
      applyChange(list => { delete list[id] })
    },
    onFinished(id) {
      sharerRejoining.value = {}
      if (id && calls.value[id]?.endedAt) applyChange(list => { delete list[id] })
      // 通话期间又来了别的电话：现在可以响了。
      if (incomingId.value && isRinging(incoming.value ?? undefined)) controller.ringIncoming()
    },
  })

  watch(me, (_, previous) => {
    identityRevision++
    if (!previous) return
    // 身份失效或切换时，通话界面会卸载，独立于登录连接的媒体也必须马上释放。
    calls.value = {}
    clearIncoming()
    dismissed.clear()
    ringingFromNotification = null
    // 换账号 / 退出登录带来的收场：不是用户点的挂断，遥测里别记成 hangup
    controller.finish(undefined, 'dispose')
    entering.value = starting.value = false
    config.value = null
    notice.value = null
  }, { flush: 'sync' })
  onScopeDispose(() => {
    identityRevision++
    clearTimeout(ringTimer)
    incomingId.value = null
    entering.value = starting.value = false
    controller.dispose()
  })

  function notify(key: string, type: CallNotice['type'] = 'info', params?: Record<string, string>): void {
    notice.value = { key, type, params, id: ++noticeSeq }
  }

  function ongoingIn(conversationId: string): CallDto | undefined {
    return ongoing.value.find((c) => c.conversationId === conversationId)
  }

  // ---------------------------------------------------------------- 快照与来电

  /** 登录后调用一次 */
  async function init(): Promise<void> {
    const identity = identityRevision
    try {
      const result = await callsApi.config()
      if (identity !== identityRevision) return
      config.value = result
    } catch {
      // 离线启动：连上后 refresh 里再取
    }
    if (identity === identityRevision) await refresh()
  }

  /** 每次连上（含重连）、手机切回前台：和服务器对一遍进行中的通话、会议室和我自己的通话 */
  async function refresh(): Promise<void> {
    if (!me()) return
    const identity = identityRevision
    const changes: CallChange[] = []
    try {
      const settings = config.value ?? await callsApi.config()
      if (identity !== identityRevision) return
      config.value = settings
      const seq = ++refreshSeq
      inFlightChanges.add(changes)
      const [active, roomList] = await Promise.all([callsApi.active(), callsApi.rooms()])
      if (identity !== identityRevision) return
      // 两次刷新重叠（重连和切回前台几乎同时）、先发的后到：后发的那份更新，已经用上了就别被旧的盖回去
      if (seq < appliedRefresh) return
      appliedRefresh = seq
      const next: Record<string, CallDto> = {}
      for (const c of [...active, ...roomList]) next[c.id] = c
      // 我正在其中的通话可能不在列表里（刚结束）：留给下面的对账处理
      const cur = current.value
      if (cur && !next[cur.callId] && calls.value[cur.callId]) next[cur.callId] = calls.value[cur.callId]!
      for (const change of changes) change(next)
      calls.value = next

      if (incomingId.value && (!next[incomingId.value] || !shouldRing(next[incomingId.value]!))) clearIncoming()
      const ringing = Object.values(next).find(shouldRing)
      if (ringing && !incomingId.value) ring(ringing)
      if (cur) await controller.reconcileCurrent()
    } catch {
      // 服务器不通：保持现状，下次连上再对
    } finally {
      inFlightChanges.delete(changes)
    }
  }

  function ringSeconds(): number {
    return config.value?.ringSeconds ?? 60
  }

  function isRinging(c: CallDto | undefined): boolean {
    return !!c && !c.endedAt && !c.answeredAt && !c.roomSlug && Date.now() - new Date(c.startedAt).getTime() < ringSeconds() * 1000
  }

  function shouldRing(c: CallDto): boolean {
    const uid = me()
    if (!uid || !isRinging(c) || c.startedBy === uid || dismissed.has(c.id) || c.declinedUserIds?.includes(uid) || current.value?.callId === c.id) return false
    if (c.participants.some((p) => p.userId === uid)) return false
    // 静音的会话不响铃（聊天页里仍然能看到"加入通话"）
    const muted = c.conversationId ? useConversationsStore().byId(c.conversationId)?.mutedUntil : null
    return !(muted && new Date(muted).getTime() > Date.now())
  }

  function ring(c: CallDto): void {
    incomingId.value = c.id
    clearTimeout(ringTimer)
    const left = ringSeconds() * 1000 - (Date.now() - new Date(c.startedAt).getTime())
    // 服务器到点会发 CallUpdated(未接)；这里兜底，防止事件丢了铃一直响
    ringTimer = setTimeout(() => { if (incomingId.value === c.id) clearIncoming() }, Math.max(1000, left + 3000))
    // 已经在别的通话里：只弹窗，不盖过通话的声音
    controller.ringIncoming()
  }

  function clearIncoming(): void {
    const id = incomingId.value
    if (!id) return
    incomingId.value = null
    clearTimeout(ringTimer)
    closeCallNotifications(id)
    if (current.value?.phase !== 'outgoing') controller.stopRingtone()
    const next = Object.values(calls.value).find((c) => c.id !== id && shouldRing(c))
    if (next) ring(next)
  }

  /** 这台设备上还挂着的这通通话的系统通知（带接听 / 拒绝按钮的那条）一并收掉 */
  function closeCallNotifications(callId: string): void {
    if (typeof navigator === 'undefined' || !navigator.serviceWorker) return
    void navigator.serviceWorker.ready
      .then((r) => r.getNotifications({ tag: `call:${callId}` }))
      .then((list) => list.forEach((n) => n.close()))
      .catch(() => undefined)
  }

  // ---------------------------------------------------------------- SignalR 事件

  function onIncomingCall(c: CallDto): void {
    if (!me()) return
    applyChange(list => { list[c.id] = c })
    if (shouldRing(c) && !incomingId.value) ring(c)
  }

  function onCallUpdated(c: CallDto): void {
    if (!me()) return
    const cur = current.value
    if (c.endedAt) {
      if (incomingId.value === c.id) clearIncoming()
      closeCallNotifications(c.id)
      if (cur?.callId === c.id) {
        const outgoing = cur.phase === 'outgoing'
        calls.value[c.id] = c
        const notice = c.endReason === 'TimedOut' ? 'calls.timedOut'
          : outgoing && c.endReason === 'Declined' ? 'calls.declinedByPeer'
          : outgoing && c.endReason === 'Missed' ? 'calls.noAnswer' : 'calls.ended'
        controller.finish(notice)
      }
      applyChange(list => { delete list[c.id] })
      dismissed.delete(c.id)
      return
    }
    applyChange(list => { list[c.id] = c })
    // 群聊里别人接了：不再算响铃（和 refresh 的判断一致），弹窗收起，聊天页仍可"加入通话"
    if (incomingId.value === c.id && !isRinging(c)) clearIncoming()
    if (cur?.callId === c.id) {
      if (c.answeredAt) controller.markAnswered()
      controller.syncSubscriptions()
    }
  }

  function onParticipantJoined(e: ParticipantEvent): void {
    applyChange(list => {
      const c = list[e.callId]
      if (!c) return
      c.participants = [...c.participants.filter((p) => p.id !== e.participant.id), e.participant]
      if (!c.joinedUserIds.includes(e.participant.userId)) c.joinedUserIds = [...c.joinedUserIds, e.participant.userId]
    })
    // 我在另一台设备上接了：这边不用再响
    if (e.participant.userId === me() && incomingId.value === e.callId && current.value?.participantId !== e.participant.id) clearIncoming()
    if (current.value?.callId === e.callId) controller.syncSubscriptions()
  }

  function onParticipantLeft(e: ParticipantLeftEvent): void {
    const c = calls.value[e.callId]
    const left = c?.participants.find((p) => p.id === e.participantId)
    applyChange(list => {
      const call = list[e.callId]
      if (call) call.participants = call.participants.filter(p => p.id !== e.participantId)
    })
    // 正在共享屏幕的人重连了（换了新身份，屏幕要等他重新发布才回来）：记一会儿，看的人那边画面位置先留着
    if (e.reason === 'replaced' && left?.tracks.some((t) => t.kind === 'Screen')) {
      sharerRejoining.value = { ...sharerRejoining.value, [left.userId]: Date.now() + SHARER_REJOIN_MS }
    }
    const cur = current.value
    if (cur?.callId !== e.callId) return
    controller.participantLeft(e.participantId, e.reason)
  }

  function onParticipantUpdated(e: ParticipantEvent): void {
    applyChange(list => {
      const c = list[e.callId]
      if (c) c.participants = c.participants.map(p => p.id === e.participant.id ? { ...e.participant, tracks: p.tracks } : p)
    })
  }

  function onTrackPublished(e: TrackEvent): void {
    applyChange(list => {
      const p = list[e.callId]?.participants.find(x => x.id === e.participantId)
      if (p && !p.tracks.some(t => t.trackName === e.trackName)) p.tracks = [...p.tracks, { trackName: e.trackName, kind: e.kind }]
    })
    if (current.value?.callId === e.callId) controller.syncSubscriptions()
  }

  let hintedScreen: string | undefined
  function onScreenReceptionPoor(e: Pick<TrackEvent, 'callId' | 'participantId' | 'trackName'>): void {
    const cur = current.value
    if (!cur || cur.callId !== e.callId || cur.participantId !== e.participantId || !localScreen.value ||
      screenQuality.value === 'weak' || hintedScreen === e.trackName) return
    const self = currentCall.value?.participants.find(p => p.id === cur.participantId)
    if (!self?.tracks.some(t => t.kind === 'Screen' && t.trackName === e.trackName)) return
    hintedScreen = e.trackName
    notify('calls.screenQuality.poorReception', 'warning')
  }

  function onTrackUnpublished(e: TrackEvent): void {
    applyChange(list => {
      const p = list[e.callId]?.participants.find(x => x.id === e.participantId)
      if (p) p.tracks = p.tracks.filter(t => t.trackName !== e.trackName)
    })
    if (current.value?.callId === e.callId) controller.syncSubscriptions()
  }

  function onCallDeclined(e: CallDeclinedEvent): void {
    if (e.userId === me()) {
      // 我在另一台设备上拒接了
      dismissed.add(e.callId)
      if (incomingId.value === e.callId) clearIncoming()
    } else if (current.value?.callId === e.callId && current.value.phase === 'outgoing') {
      notify('calls.someoneDeclined', 'info', { userId: e.userId })
    }
  }

  // ---------------------------------------------------------------- 发起 / 接听 / 拒接 / 挂断

  /** 在会话里发起通话（已有进行中的就加入它） */
  async function startCall(conversationId: string, type: CallType): Promise<boolean> {
    if (!ensureUsable() || busy.value) return false
    const identity = identityRevision
    starting.value = true
    try {
      return await startIn(conversationId, type)
    } finally {
      if (identity === identityRevision) starting.value = false
    }
  }

  async function startIn(conversationId: string, type: CallType): Promise<boolean> {
    const identity = identityRevision
    let started: { call: CallDto; created: boolean }
    try {
      started = await callsApi.start(conversationId, type)
    } catch (e) {
      if (identity === identityRevision) notify(callFailureKey(e), 'error')
      return false
    }
    if (identity !== identityRevision) return false
    const { call, created } = started
    applyChange(list => { list[call.id] = call })
    // 会话里已经有一通进行中的、我只是加入：不算主叫（枚举里没有“加入”，记 null）
    const ok = await enter(call.id, call.type !== 'Audio', created ? 'caller' : call.roomSlug ? 'room' : null)
    // 这次新建的通话自己却没能进去（没有麦克风、加入失败）：取消掉，别让对方空响、接起来是一通没人的电话
    if (!ok && identity === identityRevision && created && current.value?.callId !== call.id) {
      logCall('发起后自己没能进入，取消这通通话')
      void callsApi.end(call.id, true).catch(() => undefined)
    }
    return ok
  }

  /** 给某个家人打电话：单聊不存在就先建 */
  async function callMember(userId: string, type: CallType): Promise<boolean> {
    if (!ensureUsable() || busy.value) return false
    const identity = identityRevision
    starting.value = true
    try {
      const { data } = await api.POST('/api/conversations', { body: { type: 'Direct', title: null, memberIds: [userId] } })
      if (identity !== identityRevision) return false
      if (!data) throw new Error('no conversation')
      const conversations = useConversationsStore()
      if (!conversations.byId(data.id)) await conversations.load()
      if (identity !== identityRevision) return false
      return await startIn(data.id, type)
    } catch {
      if (identity === identityRevision) notify('calls.startFailed', 'error')
      return false
    } finally {
      if (identity === identityRevision) starting.value = false
    }
  }

  function accept(): Promise<boolean> {
    const c = incoming.value
    if (!c) return Promise.resolve(false)
    return enter(c.id, c.type !== 'Audio', ringingFromNotification === c.id ? 'notification' : 'dialog')
  }

  /** 进客厅或加入进行中的通话 */
  function join(callId: string): Promise<boolean> {
    const c = calls.value[callId]
    // 聊天页 / 通话页上“加入通话”加入别人进行中的通话：枚举里没有对应的，记 null
    return enter(callId, c ? c.type !== 'Audio' : true, c?.roomSlug ? 'room' : null)
  }

  function decline(callId?: string): void {
    const id = callId ?? incomingId.value
    if (!id) return
    dismissed.add(id)
    if (incomingId.value === id) clearIncoming()
    closeCallNotifications(id)
    void callsApi.decline(id).catch(() => undefined)
  }

  /** 从通知点进来（?call=…）：还在响就弹来电，点的是"接听"就直接接 */
  async function openFromLink(callId: string, action?: string): Promise<void> {
    if (!me() || current.value?.callId === callId) return
    const identity = identityRevision
    let c: CallDto
    try {
      c = await callsApi.get(callId)
    } catch {
      return
    }
    if (identity !== identityRevision) return
    if (c.endedAt) {
      notify('calls.alreadyEnded')
      return
    }
    applyChange(list => { list[c.id] = c })
    if (action === 'answer') {
      dismissed.delete(c.id)
      await enter(c.id, c.type !== 'Audio', 'notification-answer')
    } else {
      if (shouldRing(c) && !incomingId.value) ring(c)
      if (incomingId.value === c.id) ringingFromNotification = c.id
    }
  }

  function ensureUsable(): boolean {
    if (!me()) return false
    if (!callsSupported()) {
      notify('calls.unsupported', 'warning')
      return false
    }
    if (config.value && !config.value.enabled) {
      notify('calls.notConfigured', 'warning')
      return false
    }
    return true
  }

  async function enter(callId: string, video: boolean, entry: CallEntry | null = null): Promise<boolean> {
    if (!ensureUsable() || entering.value) return false
    if (current.value?.callId === callId) {
      current.value.minimized = false
      return true
    }
    const identity = identityRevision
    entering.value = true
    // 明确点了接听 / 加入：之前的拒接不算数；之后再点拒接（dismissed 里又有了它）就中止这次进入
    dismissed.delete(callId)
    try {
      if (current.value) await hangup()
      if (identity !== identityRevision) return false
      if (incomingId.value === callId) controller.stopRingtone()
      const entered = await controller.enter(callId, video, entry)
      return identity === identityRevision && entered
    } finally {
      if (identity === identityRevision) entering.value = false
    }
  }

  async function hangup(): Promise<void> {
    const cur = current.value
    if (!cur) return
    const id = cur.callId
    const call = calls.value[id]
    logCall('挂断')
    controller.finish()
    // 服务器的事件随后也会到；先本地去掉自己，界面立刻对
    if (call) call.participants = call.participants.filter((p) => p.id !== cur.participantId)
    await callsApi.leave(id, cur.participantId)
  }

  function setMinimized(v: boolean): void {
    if (current.value) current.value.minimized = v
  }

  return {
    config, enabled, calls, incoming, current, currentCall, others, rooms, ongoing, remote, localVideo, localScreen, screenQuality, sharerRejoining, notice, entering, busy, camBusy,
    init, refresh, ongoingIn,
    onIncomingCall, onCallUpdated, onParticipantJoined, onParticipantLeft, onParticipantUpdated, onTrackPublished, onTrackUnpublished, onScreenReceptionPoor, onCallDeclined,
    startCall, callMember, accept, join, decline, openFromLink, hangup,
    toggleMic: controller.toggleMic, toggleCam: controller.toggleCam, flipCamera: controller.flipCamera, toggleScreen: controller.toggleScreen, setScreenQuality: controller.setScreenQuality, setMinimized,
    noteAudioPlaying: controller.audioPlaying, notePlaybackBlocked: controller.playbackBlocked,
  }
})
