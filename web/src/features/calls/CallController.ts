import type { Ref } from 'vue'
import { callsApi, isReplaced, type CallDto, type ParticipantDto } from './api'
import { RealtimeSession, SignalingError, type IceServerConfig, type MediaState, type PublishItem, type RemoteTrackRef, type SubscriberRepairOutcome, type TrackKind } from './rtc/RealtimeSession'
import { getCamera, getMicrophone, getScreenShare, mediaFailure, placeholderVideo, setScreenFrameRate, stopTrack, type Facing, type PlaceholderVideo } from './rtc/media'
import { saveScreenQuality, SCREEN_PROFILES, type ScreenQuality } from './rtc/screenQuality'
import { startRingtone, stopRingtone } from './ringtone'
import { createCallTelemetry, leaveModeFor, serverLeftReason, sessionLossReason, type CallEntry, type CallEnvironment, type LeaveMode, type RebuildConnection, type RebuildReason } from './telemetry'
import { describeBrowser, type NavigatorLike } from '@/features/remote/viewerTelemetry'
import { pendingNavigation } from '@/pwa/navigationReason'
import { APP_BUILD } from '@/telemetry/build'
import { reportClientEvent } from '@/telemetry/clientEvents'

/** outgoing：已进入、等对方接听；active：通话中；reconnecting：媒体断了，正在换新连接 */
export type CallPhase = 'outgoing' | 'active' | 'reconnecting'

export interface CurrentCall {
  callId: string
  participantId: string
  phase: CallPhase
  micOn: boolean
  camOn: boolean
  screenOn: boolean
  /** 共享屏幕时带着电脑的声音（浏览器给得出、用户在选择窗口里没取消） */
  screenAudioOn: boolean
  /** 缩成右下角悬浮条，可以继续看聊天 */
  minimized: boolean
  mediaState: MediaState
}

export interface RemoteMedia { audio?: MediaStreamTrack; video?: MediaStreamTrack; screen?: MediaStreamTrack; screenAudio?: MediaStreamTrack }
export interface CallNotice { key: string; params?: Record<string, string>; type: 'info' | 'warning' | 'error'; id: number }

export interface CallControllerHost {
  current: Ref<CurrentCall | null>
  localVideo: Ref<MediaStreamTrack | null>
  localScreen: Ref<MediaStreamTrack | null>
  /** 共享屏幕的画质：用户选的，跨通话保留 */
  screenQuality: Ref<ScreenQuality>
  remote: Ref<Record<string, RemoteMedia>>
  camBusy: Ref<boolean>
  others: Readonly<Ref<ParticipantDto[]>>
  userId(): string | undefined
  heartbeatMs(): number
  hasPendingUploads(): boolean
  isDismissed(callId: string): boolean
  saveSnapshot(call: CallDto, preserveAnswer?: boolean): CallDto
  onJoined(callId: string): void
  onJoinExpired(callId: string): void
  onFinished(callId?: string): void
  notify(key: string, type?: CallNotice['type']): void
}

const SLOT: Record<TrackKind, keyof RemoteMedia> = { Audio: 'audio', Video: 'video', Screen: 'screen', ScreenAudio: 'screenAudio' }
/** 重连：每次重新加入之间的等待 */
export const RESTART_DELAYS_MS = [0, 1500, 4000, 8000]
/** 连着重连这么多轮都没真正连通过，就放弃 */
const MAX_RESTART_ROUNDS = 4
/** 切到后台超过这么久回来：系统多半暂停过采集，Cloudflare 30 秒收不到媒体会回收发布的轨道，要重新发布 */
const BACKGROUND_REPUBLISH_MS = 25_000
const delay = (ms: number): Promise<void> => new Promise((r) => setTimeout(r, ms))
/** 质量统计多久采一次：前台 / 有连接处于 disconnected / 页面在后台（手机省电） */
const STATS_EVERY_MS = 2000
const STATS_DISCONNECTED_MS = 1000
const STATS_HIDDEN_MS = 5000
/** 通话中每隔这么久报一次：页面被系统杀掉、浏览器崩了，也能看到此前的情况 */
export const REPORT_EVERY_MS = 60_000
/** 第一次接通迟迟没完成（没发布成功、没收到对方声音）：进入满这么久也先报一次 */
export const FIRST_REPORT_MS = 15_000
/** 心跳定时器迟到超过这么久：页面被冻结过 */
const FROZEN_LATE_MS = 15_000

/** 排障用：通话问题多半只在特定网络 / 浏览器上出现，留一行日志比事后猜强 */
export function logCall(message: string, error?: unknown): void {
  if (error !== undefined) console.warn(`[calls] ${message}`, error)
  else console.warn(`[calls] ${message}`)
}

/** 进通话之前就失败（加入请求出错）报到页面事件里的代码：http + 状态码，断网是 offline */
export function prejoinFailure(e: unknown): string {
  if (!(e instanceof SignalingError)) return 'unknown'
  return e.status === 0 ? 'offline' : e.status > 0 ? `http${e.status}` : 'unknown'
}

/** 浏览器、系统、网页版本、是不是从主屏幕打开的：只取这几样 */
function callEnvironment(): CallEnvironment | null {
  try {
    const { browser, platform } = describeBrowser(navigator as unknown as NavigatorLike)
    const standalone = (typeof window.matchMedia === 'function' && window.matchMedia('(display-mode: standalone)').matches)
      || (navigator as Navigator & { standalone?: boolean }).standalone === true
    return { browser, platform, build: APP_BUILD, standalone }
  } catch {
    return null
  }
}

export function callFailureKey(e: unknown): string {
  const status = e instanceof SignalingError ? e.status : -1
  if (status === 410 || status === 404) return 'calls.alreadyEnded'
  if (status === 503) return 'calls.notConfigured'
  if (status === 0) return 'calls.offline'
  return 'calls.startFailed'
}

/** 每个通话 store 持有一个控制器。媒体资源只在这里持有，界面通过 host 的引用观察当前通话。 */
export function createCallController(host: CallControllerHost) {
  const { current, localVideo, localScreen, screenQuality, remote, camBusy, others, notify } = host
  let session: RealtimeSession | null = null
  let mic: MediaStreamTrack | null = null
  let cam: MediaStreamTrack | null = null
  let screen: MediaStreamTrack | null = null
  /** 共享屏幕带的电脑声音：跟着 screen 一起来、一起走 */
  let screenAudio: MediaStreamTrack | null = null
  let pickingScreenFor: CurrentCall | null = null
  /** 最近一次换成功（或下次发布会用上）的画质：浏览器拒绝换档时退回它 */
  let workingQuality = screenQuality.value
  let placeholder: PlaceholderVideo | null = null
  let facing: Facing = 'user'
  let heartbeatTimer: ReturnType<typeof setInterval> | undefined
  let wakeLock: { release(): Promise<void> } | null = null
  /** 每次进入 / 离开通话 +1：异步步骤回来时发现变了就作废 */
  let generation = 0
  let restarting = false
  let sessionLost = false
  let restartRounds = 0
  /** 页面切到后台的时间，以及后台期间采集是否被系统暂停过 */
  let hiddenAt = 0
  let mutedWhileHidden = false
  /** 上一次心跳定时器真的跑起来的时间：页面被冻结（iOS、安卓把后台页面挂起）时它会停 */
  let lastBeat = 0
  let stalledWhileHidden = false
  /** 重连时被我自己顶掉的旧参与者：服务器会广播它"被顶掉"，别当成是别的设备接听了 */
  const selfReplaced = new Set<string>()
  /** 这通通话的重连遥测：重连后写到新的参与者行上，所以每次都带整通的累计 */
  const telemetry = createCallTelemetry()
  let statsTimer: ReturnType<typeof setTimeout> | undefined
  let statsBusy = false
  /** 第一次接通完成后报过一次了；第一次发布成功了 */
  let firstReported = false
  let firstPublished = false
  let lastUploadAt = 0
  /** 正在进行订阅侧单独重建（遥测里那一条还没结束） */
  let repairOpen = false

  /** 订阅侧单独重建的遥测收尾：只收一次，出错不影响通话 */
  function endRepair(outcome: SubscriberRepairOutcome): void {
    if (!repairOpen) return
    repairOpen = false
    try {
      telemetry.endSubscriptionRepair(outcome)
    } catch {
      // ignore
    }
  }

  /** 遥测上报：连同步抛错也吞掉，不能让它影响通话 */
  function uploadTelemetry(callId: string, participantId: string, keepalive = false): void {
    lastUploadAt = Date.now()
    try {
      void callsApi.telemetry(callId, participantId, telemetry.report(), keepalive).catch(() => undefined)
    } catch {
      // ignore
    }
  }

  function closeSession(): void {
    session?.close()
    session = null
  }

  function ringIncoming(): void {
    if (!current.value) startRingtone('incoming')
  }

  function markAnswered(): void {
    if (current.value?.phase !== 'outgoing') return
    current.value.phase = 'active'
    telemetry.mark('ringMs')
    stopRingtone()
  }

  /**
   * 进入一通通话：先拿到麦克风（拿不到就不进，免得对方接起一个哑巴电话），摄像头拿不到则退成只有语音；
   * 然后加入、建连接、发布自己的轨道、订阅已经在里面的人。
   */
  async function enter(callId: string, video: boolean, entry: CallEntry | null = null): Promise<boolean> {
    const gen = ++generation
    telemetry.entering(entry)
    let camFailedAtEntry = false

    try {
      const micStart = Date.now()
      const acquired = await getMicrophone()
      if (gen !== generation || host.isDismissed(callId)) {
        stopTrack(acquired)
        return false
      }
      telemetry.stage('micMs', Date.now() - micStart)
      mic = acquired
      watchCapture(mic, 'Audio')
    } catch (e) {
      if (gen !== generation) return false
      const why = mediaFailure(e)
      reportClientEvent('call-prejoin', why)
      notify(why === 'denied' ? 'calls.micDenied' : why === 'not-found' ? 'calls.micMissing' : 'calls.micFailed', 'error')
      return false
    }
    if (video) {
      try {
        const acquired = await getCamera(facing)
        if (gen !== generation) {
          stopTrack(acquired)
          return false
        }
        cam = acquired
        watchCapture(cam, 'Video')
      } catch {
        if (gen === generation) {
          camFailedAtEntry = true
          notify('calls.camFailed', 'warning')
        }
      }
    }
    if (gen !== generation) return false
    if (host.isDismissed(callId)) {
      releaseMedia()
      return false
    }

    let joined
    try {
      const joinStart = Date.now()
      joined = await callsApi.join(callId)
      if (gen === generation) telemetry.stage('joinMs', Date.now() - joinStart)
    } catch (e) {
      if (gen !== generation) return false
      reportClientEvent('call-prejoin', prejoinFailure(e))
      releaseMedia()
      if (!host.isDismissed(callId)) notify(callFailureKey(e), 'error')
      if (e instanceof SignalingError && (e.status === 410 || e.status === 404)) {
        host.onJoinExpired(callId)
      }
      return false
    }
    if (gen !== generation || host.isDismissed(callId)) {
      // 等加入的这段时间里已经收场（挂断 / 通话结束 / 换了别的通话 / 又点了拒接）
      logCall(`加入期间通话已收场，退出（gen ${gen} → ${generation}）`)
      if (gen === generation) releaseMedia()
      void callsApi.leave(callId, joined.participantId)
      return false
    }

    try {
      host.saveSnapshot(joined.call)
      const ringing = !joined.call.roomSlug && !joined.call.answeredAt
      telemetry.reset()
      telemetry.setEnv(callEnvironment())
      if (camFailedAtEntry) telemetry.count('camFailed')
      if (document.visibilityState === 'hidden') telemetry.hidden(true)
      firstReported = firstPublished = false
      lastUploadAt = Date.now()
      logCall(`已加入通话 ${callId.slice(0, 8)}，参与者 ${joined.participantId.slice(0, 8)}${ringing ? '，等待接听' : ''}`)
      current.value = {
        callId, participantId: joined.participantId, phase: ringing ? 'outgoing' : 'active',
        micOn: true, camOn: !!cam, screenOn: false, screenAudioOn: false, minimized: false, mediaState: 'connecting',
      }
      host.onJoined(callId)
      localVideo.value = cam
      restartRounds = 0
      if (ringing) startRingtone('outgoing')
      void acquireWakeLock()
      startSession(callId, joined.participantId, joined.iceServers, joined.pullGeneration)
      startHeartbeat(callId, joined.participantId)
      scheduleStats()
      const publishStart = Date.now()
      const ok = await publishLocal(callId)
      if (ok && gen === generation) {
        telemetry.stage('publishMs', Date.now() - publishStart)
        firstPublished = true
        maybeFirstReport()
      }
      // 第一次发布就失败（连接问题）：onConnectionLost 没接住的话在这里补一次重连
      if (!ok && gen === generation && !restarting) void restart('first-publish')
      // 加入的快照可能比这期间经 SignalR 收到的事件旧（别人几乎同时进来）：再对一次账，补上漏掉的人和轨道
      if (ok && gen === generation && !restarting) void reconcileCurrent()
      return current.value?.callId === callId
    } catch (e) {
      // 服务器上已经加入了，本地却没能把通话建起来（例如浏览器建不出连接）：
      // 不收场的话麦克风、心跳一直开着，界面停在"通话中"，别人看到的是一个没有声音的我
      logCall('加入后建立通话失败', e)
      const mine = gen === generation
      const participantId = (mine ? current.value?.participantId : undefined) ?? joined.participantId
      if (mine) finish(undefined, 'setup-failed')
      void callsApi.leave(callId, participantId)
      if (mine) notify(callFailureKey(e), 'error')
      return false
    }
  }

  /**
   * 本地收场：停铃声、心跳、连接、采集。不通知服务器离开（调用方决定），只把遥测连同离开方式报上去。
   * leave：离开方式，不给时按提示推断（没有提示 = 自己挂断）
   */
  function finish(noticeKey?: string, leave?: LeaveMode): void {
    const cur = current.value
    // close() 会结算仍在进行的断开片段，先记入统计再生成离开报告。
    closeSession()
    // 订阅侧重建当中挂断 / 被顶掉 / 通话结束：关掉的会话不再回调，在这里收尾
    endRepair('cancelled')
    if (cur) {
      logCall(`通话收场${noticeKey ? `：${noticeKey}` : ''}`)
      telemetry.abortPending()
      telemetry.left(leave ?? leaveModeFor(noticeKey))
      // 收场多半紧跟着关页面 / 换账号：keepalive 让它发得完
      uploadTelemetry(cur.callId, cur.participantId, true)
    }
    generation++
    restarting = false
    camBusy.value = false
    stopRingtone()
    clearInterval(heartbeatTimer)
    heartbeatTimer = undefined
    // 不为补采最后一拍去等 getStats：收场要快，最后不到几秒的数据丢了无妨
    clearTimeout(statsTimer)
    statsTimer = undefined
    releaseMedia()
    remote.value = {}
    pickingScreenFor = null
    void wakeLock?.release().catch(() => undefined)
    wakeLock = null
    current.value = null
    selfReplaced.clear()
    host.onFinished(cur?.callId)
    if (noticeKey) notify(noticeKey)
  }

  function releaseMedia(): void {
    stopTrack(mic)
    stopTrack(cam)
    stopTrack(screen)
    stopTrack(screenAudio)
    placeholder?.stop()
    mic = cam = screen = screenAudio = null
    placeholder = null
    localVideo.value = null
    localScreen.value = null
  }

  // ---------------------------------------------------------------- 媒体连接

  function startSession(callId: string, participantId: string, iceServers: IceServerConfig[], pullGeneration?: number | null): void {
    sessionLost = false
    session = new RealtimeSession(iceServers, callsApi.signaling(callId, participantId), {
      onRemoteTrack: (r, track) => {
        setRemote(r, track)
        telemetry.mark('firstRemoteTrackMs')
        // 重建完成之后才等到对方的媒体：补报一次（拉流慢的那段时间要看得见）
        const cur = current.value
        if (telemetry.remoteTrack() && cur && !restarting) uploadTelemetry(cur.callId, cur.participantId)
      },
      onRemoteTrackGone: (r) => setRemote(r, null),
      onConnectionLost: (reason, connection) => {
        sessionLost = true
        void restart(sessionLossReason(reason), connection)
      },
      onPullRetry: () => telemetry.pullRetry(),
      onState: (s) => {
        if (current.value) current.value.mediaState = s
        if (s === 'connected') restartRounds = 0
        // 断开期间改成每秒采一次：看断开时媒体还在不在流
        if (s === 'unstable' && current.value) scheduleStats(STATS_DISCONNECTED_MS)
      },
      onFirstConnected: (c) => {
        telemetry.mark(c === 'publish' ? 'pubConnectedMs' : 'subConnectedMs')
        // 订阅接通后尽早确认话音包，不能把 connected 或 ontrack 当成已经收到了声音。
        if (c === 'subscribe') scheduleStats(150)
      },
      onDisconnectEpisode: (e) => {
        try {
          telemetry.stats.disconnectEnded(e)
        } catch {
          // 遥测出错不影响通话
        }
      },
      // 订阅那条断了、发布那条还好：会话自己只换订阅连接，身份、发布、麦克风、心跳都不动
      onSubscriberRepairStart: (reason, pub, sub) => {
        if (!current.value || restarting) return
        logCall(`订阅连接断开（${reason}），只重建订阅`)
        repairOpen = true
        try {
          telemetry.beginSubscriptionRepair(reason, expectingVoice())
          telemetry.failureState(pub, sub)
        } catch {
          // 遥测出错不影响通话
        }
        scheduleStats(STATS_DISCONNECTED_MS)
      },
      onSubscriberRepairEnd: (outcome) => {
        // fallback：紧接着 onConnectionLost 走整体重连（那边照旧 telemetry.begin）
        endRepair(outcome)
        const cur = current.value
        if (outcome === 'ok' && cur && !restarting) {
          logCall('订阅连接重建完成')
          uploadTelemetry(cur.callId, cur.participantId)
        }
      },
    }, { pullGeneration })
    syncSubscriptions()
  }

  function setRemote(r: RemoteTrackRef, track: MediaStreamTrack | null): void {
    const slot = SLOT[r.kind]
    const entry = { ...(remote.value[r.participantId] ?? {}) }
    if (track) entry[slot] = track
    else delete entry[slot]
    remote.value = { ...remote.value, [r.participantId]: entry }
  }

  function dropRemote(participantId: string): void {
    if (!(participantId in remote.value)) return
    const next = { ...remote.value }
    delete next[participantId]
    remote.value = next
  }

  /** 想收的 = 通话里其他人正在发布的全部轨道；RealtimeSession 自己对账（新增的订阅、没了的关闭） */
  function syncSubscriptions(): void {
    if (!session || !current.value) return
    const refs: RemoteTrackRef[] = []
    for (const p of others.value) for (const t of p.tracks) refs.push({ participantId: p.id, trackName: t.trackName, kind: t.kind })
    session.setSubscriptions(refs)
    // 人走了但没收到单独的事件（快照替换）：把多余的画面清掉
    const alive = new Set(others.value.map((p) => p.id))
    for (const id of Object.keys(remote.value)) if (!alive.has(id)) dropRemote(id)
  }

  /** 把手上的本地轨道发布出去（首次进入、重连后）。返回是否成功 */
  async function publishLocal(callId: string): Promise<boolean> {
    const s = session
    const cur = current.value
    if (!s || !cur) return false
    const items: PublishItem[] = []
    if (mic) items.push({ kind: 'Audio', track: mic })
    const video = cam ?? placeholder?.track
    if (video) items.push({ kind: 'Video', track: video })
    if (screen) items.push({ kind: 'Screen', track: screen, quality: screenQuality.value })
    if (screen && screenAudio) items.push({ kind: 'ScreenAudio', track: screenAudio })
    try {
      await s.publish(items)
    } catch (e) {
      logCall('发布本地轨道失败', e)
      return false
    }
    if (session !== s) return false
    // 服务器默认"麦克风开、摄像头关"，发布视频时会自动记成开：和实际不一样时才上报
    if (!cur.micOn || (!!video && !cur.camOn)) void pushState(callId)
    return true
  }

  function pushState(callId: string): Promise<void> {
    const cur = current.value
    if (!cur || cur.callId !== callId) return Promise.resolve()
    return callsApi.setState(callId, cur.participantId, cur.micOn, cur.camOn).then(() => undefined, () => undefined)
  }

  /**
   * 媒体连接断了（ICE 失败、协商结果不明、被服务器按掉线清理）：重新加入换一对新的 Cloudflare 会话，
   * 本地采集的轨道接着用。服务器会把旧的那份标记为"被顶掉"，别人看到的是我短暂离开又回来。
   */
  async function restart(reason: RebuildReason, connection: RebuildConnection | null = null): Promise<void> {
    const cur = current.value
    if (!cur || restarting) return
    restarting = true
    // 订阅侧重建还没结束就要整体重建（后台回来、被服务器清理等）：那一次算作废
    endRepair('cancelled')
    telemetry.begin(reason, connection, expectingVoice())
    const failure = session?.connectionStates?.()
    if (failure) telemetry.failureState(failure.pub, failure.sub)
    const gen = generation
    const callId = cur.callId
    const stale = (): boolean => gen !== generation || current.value !== cur
    if (++restartRounds > MAX_RESTART_ROUNDS) {
      logCall('连续重连多轮仍不稳定，放弃')
      telemetry.end('failed')
      void callsApi.leave(callId, cur.participantId)
      finish('calls.lost')
      return
    }
    const before = cur.phase === 'reconnecting' ? 'active' : cur.phase
    cur.phase = 'reconnecting'
    closeSession()
    remote.value = {}
    logCall(`媒体连接断开（${reason}${connection ? ` / ${connection}` : ''}），重新加入（第 ${restartRounds} 轮）`)

    for (const wait of RESTART_DELAYS_MS) {
      if (wait) await delay(wait)
      if (stale()) return
      try {
        // 重新加入会把现在这份身份顶掉：先记下来，收到它的 ParticipantLeft 时不当回事
        selfReplaced.add(cur.participantId)
        telemetry.attempt()
        const joinStart = Date.now()
        // 带上原来的身份：如果它其实是被我别的设备顶掉的，服务器返回 410 replaced，而不是反过来把那台设备顶掉
        const joined = await callsApi.join(callId, cur.participantId)
        const joinMs = Date.now() - joinStart
        if (stale()) {
          logCall('重新加入期间通话已收场，退出')
          void callsApi.leave(callId, joined.participantId)
          return
        }
        // 重连期间收到的"已接通"比加入快照新：别被快照盖回"响铃中"
        const latest = host.saveSnapshot(joined.call, true)
        cur.participantId = joined.participantId
        telemetry.joined(joinMs)
        startSession(callId, joined.participantId, joined.iceServers, joined.pullGeneration)
        startHeartbeat(callId, joined.participantId)
        const publishStart = Date.now()
        const ok = await publishLocal(callId)
        if (stale()) return
        if (ok && !sessionLost) {
          telemetry.published(Date.now() - publishStart)
          telemetry.end('ok')
          uploadTelemetry(callId, cur.participantId)
          cur.phase = !latest.roomSlug && !latest.answeredAt ? 'outgoing' : before === 'outgoing' ? 'active' : before
          if (cur.phase !== 'outgoing') stopRingtone()
          restarting = false
          void reconcileCurrent()
          return
        }
        closeSession()
      } catch (e) {
        if (stale()) return
        logCall('重新加入失败', e)
        // 我在别的设备上还在这通通话里（这台是被顶掉的）：就地收场
        if (isReplaced(e)) {
          telemetry.end('ended')
          finish('calls.replaced')
          return
        }
        // 通话已经结束 / 被移出会话：不用再试
        if (e instanceof SignalingError && [403, 404, 410].includes(e.status)) {
          telemetry.end('ended')
          finish('calls.ended')
          return
        }
      }
    }
    logCall('多次重连失败，放弃')
    telemetry.end('failed')
    void callsApi.leave(callId, cur.participantId)
    finish('calls.lost')
  }

  /**
   * 和服务器对一下我这通通话：结束了就收场；我这台设备已经不在里面了——别的设备上的我还在，说明被顶掉了，
   * 就地收场（重新加入会把那台设备反过来顶掉）；否则（断线太久被清理）重新加入。顺带补上漏掉的"已接通"。
   */
  async function reconcileCurrent(): Promise<void> {
    const cur = current.value
    if (!cur || restarting) return
    const pid = cur.participantId
    try {
      const c = await callsApi.get(cur.callId)
      // 等响应期间开始了重连 / 换了身份：这份快照已经不能拿来判断
      if (current.value !== cur || restarting || cur.participantId !== pid) return
      host.saveSnapshot(c)
      if (c.endedAt) {
        finish(c.endReason === 'TimedOut' ? 'calls.timedOut' : 'calls.ended')
        return
      }
      if (!c.participants.some((p) => p.id === pid)) {
        if (c.participants.some((p) => p.userId === host.userId() && p.id !== pid && !selfReplaced.has(p.id))) finish('calls.replaced')
        else void restart('server-removed')
        return
      }
      if (c.answeredAt || c.roomSlug) markAnswered()
      syncSubscriptions()
    } catch (e) {
      if (e instanceof SignalingError && [403, 404].includes(e.status) && current.value === cur) finish('calls.ended')
    }
  }

  function startHeartbeat(callId: string, pid: string): void {
    clearInterval(heartbeatTimer)
    const every = host.heartbeatMs()
    const beat = (): void => {
      const cur = current.value
      if (!cur || cur.callId !== callId || cur.participantId !== pid) return
      void callsApi.heartbeat(callId, pid).catch((e: unknown) => {
        if (current.value !== cur || cur.participantId !== pid) return
        telemetry.count('heartbeatFailed')
        if (restarting) return
        if (isReplaced(e)) finish('calls.replaced')
        else if (e instanceof SignalingError && e.status === 410) void reconcileCurrent()
      })
    }
    // 服务器从创建席位开始计时，慢网络上加入响应可能已经用掉大部分宽限。
    // 新席位一到就续期，发布和协商还在进行时也继续发送。
    lastBeat = Date.now()
    beat()
    heartbeatTimer = setInterval(() => {
      // 定时器迟到了很久、而页面在后台：页面被冻结过（采集多半也停了）
      const now = Date.now()
      if (now - lastBeat > every + 15_000 && (hiddenAt || document.visibilityState === 'hidden')) stalledWhileHidden = true
      if (current.value) {
        if (now - lastBeat > every + FROZEN_LATE_MS) telemetry.count('frozenCount')
        telemetry.heartbeatGap(now - lastBeat)
      }
      lastBeat = now
      beat()
    }, every)
  }

  /**
   * 盯住采集轨道：设备被拔掉 / 换走（AirPods 收进盒子、USB 耳机或摄像头拔了）时轨道会 ended，
   * 不处理的话对方听到一片静默、看到定格画面，界面却显示麦克风开着；后台期间被系统暂停也记一笔。
   */
  function watchCapture(track: MediaStreamTrack, kind: 'Audio' | 'Video'): void {
    track.addEventListener('ended', () => {
      if (kind === 'Audio' ? mic !== track : cam !== track) return
      if (current.value) telemetry.count(kind === 'Audio' ? 'micEnded' : 'camEnded')
      void (kind === 'Audio' ? recoverMic(track) : recoverCam(track))
    })
    track.addEventListener('mute', () => {
      if (document.visibilityState !== 'hidden') return
      mutedWhileHidden = true
      if (current.value) telemetry.count('mutedWhileHiddenCount')
    })
  }

  /** 麦克风没了：换一个（系统通常切到内置麦克风），拿不到就标记为静音并提示 */
  async function recoverMic(dead: MediaStreamTrack): Promise<void> {
    const cur = current.value
    if (!cur) return
    logCall('麦克风断开，重新获取')
    let next: MediaStreamTrack
    try {
      next = await getMicrophone()
    } catch {
      if (current.value === cur && mic === dead) {
        telemetry.count('micRecoverFailed')
        cur.micOn = false
        void pushState(cur.callId)
        notify('calls.micFailed', 'error')
      }
      return
    }
    if (current.value !== cur || mic !== dead) {
      stopTrack(next)
      return
    }
    next.enabled = cur.micOn
    mic = next
    telemetry.count('micRecovered')
    watchCapture(next, 'Audio')
    await session?.replaceTrack('Audio', next).catch(() => undefined)
  }

  /** 摄像头没了：换成黑画面占位（发布的视频轨道一直有包，Cloudflare 不回收），标记为关闭 */
  async function recoverCam(dead: MediaStreamTrack): Promise<void> {
    const cur = current.value
    if (!cur || cam !== dead) return
    logCall('摄像头断开，换成占位画面')
    cam = null
    localVideo.value = null
    cur.camOn = false
    placeholder ??= placeholderVideo()
    void pushState(cur.callId)
    notify('calls.camFailed', 'warning')
    await session?.replaceTrack('Video', placeholder.track).catch(() => undefined)
  }

  /** 通话中不让屏幕熄灭（手机上熄屏会掐掉采集） */
  async function acquireWakeLock(): Promise<void> {
    const cur = current.value
    try {
      const nav = navigator as Navigator & { wakeLock?: { request(type: 'screen'): Promise<{ release(): Promise<void> }> } }
      if (nav.wakeLock && cur && document.visibilityState === 'visible') {
        const lock = await nav.wakeLock.request('screen')
        if (current.value !== cur) await lock.release()
        else wakeLock = lock
      }
    } catch {
      // 不支持或被拒绝：无妨
    }
  }

  // ---------------------------------------------------------------- 通话中的开关

  function toggleMic(): void {
    const cur = current.value
    if (!cur || !mic) return
    if (!cur.micOn && mic.readyState === 'ended') {
      // 之前麦克风被拔掉、换新的也没成功：现在再拿一次。发布的音频轨道很久没有包，可能已被 Cloudflare 回收，换好后重新发布
      const dead = mic
      cur.micOn = true
      void recoverMic(dead).then(() => {
        if (current.value === cur && mic !== dead) void restart('mic-restored')
      })
      return
    }
    cur.micOn = !cur.micOn
    // 静音只是不出声：轨道仍在发静音帧，Cloudflare 不会回收它
    mic.enabled = cur.micOn
    void pushState(cur.callId)
  }

  async function toggleCam(): Promise<void> {
    const cur = current.value
    if (!cur || !session || cur.phase === 'reconnecting' || camBusy.value) return
    camBusy.value = true
    try {
      await toggleCamCore(cur, session)
    } finally {
      if (current.value === cur) camBusy.value = false
    }
  }

  async function toggleCamCore(cur: CurrentCall, s: RealtimeSession): Promise<void> {
    if (cur.camOn) {
      // 真的关掉摄像头（指示灯熄灭），发布的那条视频轨道换成黑画面占位。
      // 先把摄像头从状态里拿掉再等换源：这期间开始的重连会发布占位画面，而不是一个马上要停掉的摄像头
      stopTrack(cam)
      cam = null
      localVideo.value = null
      cur.camOn = false
      placeholder ??= placeholderVideo()
      await s.replaceTrack('Video', placeholder.track).catch(() => undefined)
      if (current.value === cur) void pushState(cur.callId)
      return
    }
    let track: MediaStreamTrack
    try {
      track = await getCamera(facing)
    } catch (e) {
      if (current.value === cur) {
        telemetry.count('camFailed')
        notify(mediaFailure(e) === 'denied' ? 'calls.camDenied' : 'calls.camFailed', 'warning')
      }
      return
    }
    if (current.value !== cur || session !== s) {
      stopTrack(track)
      return
    }
    stopTrack(cam)
    cam = track
    watchCapture(track, 'Video')
    localVideo.value = track
    cur.camOn = true
    try {
      // 语音通话里第一次开摄像头：新发布一条视频轨道；之后都是换源
      if (s.isPublished('Video')) await s.replaceTrack('Video', track)
      else await s.publish([{ kind: 'Video', track }])
    } catch (e) {
      // 连接问题会触发重连（或者通话已经收场）：重连后带着摄像头重新发布，这里不用管。
      // 连接还好好的却被拒绝（服务器不让发布、换源失败）：没人会再替它发布，撤回本地状态，
      // 否则自己这边显示摄像头开着、指示灯亮着，对方却一直看不到画面
      if (!restarting && session === s && current.value === cur) {
        logCall('开摄像头失败', e)
        stopTrack(track)
        if (cam === track) {
          cam = null
          localVideo.value = null
        }
        cur.camOn = false
        telemetry.count('camFailed')
        notify('calls.camFailed', 'warning')
        return
      }
    }
    if (current.value !== cur) return
    placeholder?.stop()
    placeholder = null
    void pushState(cur.callId)
  }

  /** 前后摄像头切换（手机） */
  async function flipCamera(): Promise<void> {
    const cur = current.value
    if (!cur || !session || !cur.camOn || cur.phase === 'reconnecting' || camBusy.value) return
    camBusy.value = true
    try {
      const next: Facing = facing === 'user' ? 'environment' : 'user'
      // 不少手机不能同时打开两个摄像头：先停旧的
      stopTrack(cam)
      cam = null
      let track: MediaStreamTrack | null = null
      try {
        track = await getCamera(next)
        if (current.value === cur) facing = next
      } catch {
        if (current.value !== cur) return
        try { track = await getCamera(facing) } catch { track = null }
      }
      if (current.value !== cur) {
        stopTrack(track)
        return
      }
      cam = track
      if (track) watchCapture(track, 'Video')
      localVideo.value = track
      if (track) {
        const s2 = session
        // 切换期间完成了一次重连、新会话里还没有视频发布：发布它；否则换源
        if (s2 && !s2.isPublished('Video')) await s2.publish([{ kind: 'Video', track }]).catch(() => undefined)
        else await s2?.replaceTrack('Video', track).catch(() => undefined)
      }
      else {
        // 两个摄像头都打不开：换成黑画面占位，标记为关闭
        telemetry.count('camFailed')
        cur.camOn = false
        placeholder ??= placeholderVideo()
        await session?.replaceTrack('Video', placeholder.track).catch(() => undefined)
        void pushState(cur.callId)
      }
    } finally {
      if (current.value === cur) camBusy.value = false
    }
  }

  async function toggleScreen(): Promise<void> {
    const cur = current.value
    if (!cur || !session || cur.phase === 'reconnecting' || pickingScreenFor === cur) return
    if (cur.screenOn) {
      await stopScreen()
      return
    }
    let track: MediaStreamTrack
    let sound: MediaStreamTrack | null
    pickingScreenFor = cur
    try {
      ({ video: track, audio: sound } = await getScreenShare())
    } catch (e) {
      // 用户在选择窗口里点了取消也是 NotAllowedError：不提示
      if (current.value === cur && mediaFailure(e) !== 'denied') notify('calls.screenFailed', 'warning')
      return
    } finally {
      if (pickingScreenFor === cur) pickingScreenFor = null
    }
    if (current.value !== cur || !session) {
      stopTrack(track)
      stopTrack(sound)
      return
    }
    screen = track
    screenAudio = sound
    localScreen.value = track
    cur.screenOn = true
    cur.screenAudioOn = !!sound
    // 用户点浏览器自带的停止共享
    track.addEventListener('ended', () => { if (screen === track) void stopScreen() })
    // 声音自己先没了（画面还在）：只撤声音那一条
    sound?.addEventListener('ended', () => { if (screenAudio === sound) void stopScreenAudio() })
    const quality = screenQuality.value
    // 采集本来就是最高帧率：默认的清晰档不用动它
    if (SCREEN_PROFILES[quality].fps < SCREEN_PROFILES.clear.fps) void setScreenFrameRate(track, SCREEN_PROFILES[quality].fps)
    const picture: PublishItem = { kind: 'Screen', track, quality }
    try {
      await session.publish(sound ? [picture, { kind: 'ScreenAudio', track: sound }] : [picture])
    } catch {
      // 被服务器拒绝（已回滚）：撤回本地状态；连接问题则由重连接手，重连后会带着屏幕重新发布
      if (session && !sessionLost && screen === track) {
        stopTrack(track)
        stopTrack(sound)
        screen = null
        screenAudio = null
        localScreen.value = null
        cur.screenOn = false
        cur.screenAudioOn = false
        notify('calls.screenFailed', 'warning')
      }
    }
  }

  /**
   * 选共享屏幕的画质。没在共享：记下来，下次共享用；正在共享：马上换，不重新选屏幕、不动声音和摄像头；
   * 正在重连：重连后按新选的发布。
   */
  async function setScreenQuality(quality: ScreenQuality): Promise<void> {
    if (screenQuality.value === quality) return
    screenQuality.value = quality
    saveScreenQuality(quality)
    const track = screen
    const s = session
    if (track && s) {
      try {
        await s.setScreenQuality(quality)
      } catch (e) {
        // 连接还好好的、共享也还在，却换不了：退回原来的档位，别让界面显示一个没生效的。
        // 连接断了的不算：重连后会按新选的重新发布
        if (session === s && !sessionLost && screen === track) {
          logCall('换共享画质失败', e)
          if (screenQuality.value !== quality) return
          screenQuality.value = workingQuality
          saveScreenQuality(workingQuality)
          notify('calls.screenQuality.failed', 'warning')
          return
        }
      }
    }
    workingQuality = quality
    // 等的时候又换了一档 / 停了共享：由后来的那次管
    if (track && screen === track && screenQuality.value === quality) await setScreenFrameRate(track, SCREEN_PROFILES[quality].fps)
  }

  async function stopScreen(): Promise<void> {
    const cur = current.value
    const track = screen
    const sound = screenAudio
    screen = null
    screenAudio = null
    localScreen.value = null
    if (cur) {
      cur.screenOn = false
      cur.screenAudioOn = false
    }
    stopTrack(track)
    stopTrack(sound)
    await session?.unpublish('Screen', 'ScreenAudio').catch(() => undefined)
  }

  async function stopScreenAudio(): Promise<void> {
    const cur = current.value
    const sound = screenAudio
    screenAudio = null
    if (cur) cur.screenAudioOn = false
    stopTrack(sound)
    await session?.unpublish('ScreenAudio').catch(() => undefined)
  }

  function participantLeft(participantId: string, reason: string): void {
    // 重连会顶掉自己的旧身份；它的离开事件可能比 join 响应先到。
    if (selfReplaced.delete(participantId)) return
    if (current.value?.participantId === participantId) {
      if (reason === 'replaced') finish('calls.replaced')
      else if (reason === 'ended') finish('calls.ended')
      else void restart(serverLeftReason(reason))
      return
    }
    dropRemote(participantId)
    syncSubscriptions()
  }

  // 关页面 / 刷新：告诉服务器我走了，不等 35 秒的心跳超时。
  // 手机上只有 pagehide 可靠；桌面 Chrome 导航离开时 pagehide 里发的 beacon 偶尔来不及送出，beforeunload 更早一步。两个都挂，只发一次。
  // beforeunload 可能被取消（网盘还有没传完的文件时会弹"确定离开？"）：那种情况只靠 pagehide，免得点了"留下"通话却已经挂了。
  const listeners = typeof window !== 'undefined' ? new window.AbortController() : null
  if (listeners) {
    const options = { signal: listeners.signal }
    let leftByUnload: string | null = null
    const leaveOnUnload = (event: Event): void => {
      const cur = current.value
      if (!cur || leftByUnload === cur.participantId) return
      if (event.type === 'beforeunload' && host.hasPendingUploads()) return
      leftByUnload = cur.participantId
      logCall(`页面关闭（${event.type}），离开通话`)
      telemetry.abortPending()
      // 我们自己发起的刷新 / 跳转（更新、旧分片、重新验证）记成对应的原因，别的才是 unload
      telemetry.left(pendingNavigation() ?? 'unload')
      uploadTelemetry(cur.callId, cur.participantId, true)
      callsApi.leaveBeacon(cur.callId, cur.participantId)
    }
    window.addEventListener('beforeunload', leaveOnUnload, options)
    window.addEventListener('pagehide', leaveOnUnload, options)
    // 从往返缓存里恢复的页面没有真的离开过：之后再关时还要能发
    window.addEventListener('pageshow', (e) => {
      if (!(e as PageTransitionEvent).persisted) return
      leftByUnload = null
      telemetry.left(null)
    }, options)
    document.addEventListener('visibilitychange', () => {
      if (current.value) telemetry.hidden(document.visibilityState === 'hidden')
      if (document.visibilityState === 'hidden') {
        hiddenAt = Date.now()
        mutedWhileHidden = false
        stalledWhileHidden = false
        return
      }
      const cur = current.value
      const away = hiddenAt ? Date.now() - hiddenAt : 0
      hiddenAt = 0
      if (!cur) return
      // 切回前台：唤醒锁在页面隐藏时会被系统收回
      void acquireWakeLock()
      // 在后台待太久、而且确实被暂停过（采集被系统静音、页面被冻结——占位画面也跟着停了）：发布的轨道多半已被
      // Cloudflare 回收，重新加入、重新发布。桌面切到别的标签页时采集和心跳都照常，只和服务器对一下
      const suspended = mutedWhileHidden || stalledWhileHidden || !!cam?.muted || !!mic?.muted
        || (lastBeat > 0 && Date.now() - lastBeat > Math.max(BACKGROUND_REPUBLISH_MS, host.heartbeatMs() + 15_000))
      stalledWhileHidden = false
      if (away >= BACKGROUND_REPUBLISH_MS && !restarting && suspended) {
        logCall(`在后台 ${Math.round(away / 1000)} 秒，重新发布`)
        void restart('background')
      } else {
        void reconcileCurrent()
      }
    }, options)
  }

  // ---------------------------------------------------------------- 质量统计

  function expectingVoice(): boolean {
    return others.value.some(p => p.micOn && p.tracks.some(t => t.kind === 'Audio'))
  }

  /** 排下一次采样。遥测：出什么错都吞掉 */
  function scheduleStats(every?: number): void {
    clearTimeout(statsTimer)
    statsTimer = undefined
    if (!current.value) return
    let wait = every ?? STATS_EVERY_MS
    if (every === undefined) {
      try {
        const d = session && typeof session.disconnected === 'function' ? session.disconnected() : null
        if (d && (d.publish || d.subscribe)) wait = STATS_DISCONNECTED_MS
        else if (document.visibilityState === 'hidden') wait = STATS_HIDDEN_MS
      } catch {
        // 按前台的间隔
      }
    }
    statsTimer = setTimeout(() => void statsTick(), wait)
  }

  async function statsTick(): Promise<void> {
    statsTimer = undefined
    const cur = current.value
    if (!cur) return
    const s = session
    // 新连接可能先收到声音，自己的发布请求仍在等待。两条路径独立计时。
    if (s && !statsBusy && typeof s.stats === 'function') {
      statsBusy = true
      try {
        const st = await s.stats()
        // 等统计期间收场了 / 换了连接：这份不要了
        if (session === s && current.value === cur) {
          const res = telemetry.stats.sample({
            at: Date.now(), session: s, ...st,
            micActive: !!mic && cur.micOn && mic.enabled && mic.readyState !== 'ended',
            localCamOn: !!cam && cur.camOn,
            remoteCamOn: others.value.some((p) => p.camOn),
            remoteVoiceActive: expectingVoice(),
          })
          telemetry.sampled()
          // 同时多人共享时不能把接收问题归到另一位发布者。只发一次建议，绝不代替用户换档。
          if (res.screenStruggling && document.visibilityState === 'visible' && !restarting && !repairOpen) {
            const screens = others.value.flatMap(p => p.tracks.filter(t => t.kind === 'Screen'))
            const only = screens.length === 1 ? screens[0] : undefined
            if (only && s.receivingScreen?.(res.screenStruggling, only.trackName)) {
              void import('@/realtime/connection').then(({ reportScreenReception }) => {
                if (current.value === cur && session === s) return reportScreenReception(cur.callId, cur.participantId, only.trackName)
              }).catch(() => undefined)
            }
          }
          // 重新发布和 ontrack 都可能早于首包。同一拍采到的音频包和解码帧一起上报。
          const audio = res.voicePackets && telemetry.mark('firstAudioPacketMs')
          const video = res.videoDecoded && telemetry.mark('firstVideoFrameMs')
          if (audio || video) uploadTelemetry(cur.callId, cur.participantId)
        }
      } catch {
        // 遥测出错不影响通话
      } finally {
        statsBusy = false
      }
    }
    if (current.value !== cur) return
    maybeFirstReport()
    if (!restarting && Date.now() - lastUploadAt >= REPORT_EVERY_MS) uploadTelemetry(cur.callId, cur.participantId)
    if (!statsTimer) scheduleStats()
  }

  /** 第一次接通完成（发布成功、收到对方第一个声音包）立刻报一次；迟迟没完成的，进入满 15 秒也报 */
  function maybeFirstReport(): void {
    const cur = current.value
    if (!cur || firstReported || restarting) return
    if (!(firstPublished && telemetry.hasFirstAudioPacket()) && telemetry.sinceEntered() < FIRST_REPORT_MS) return
    firstReported = true
    uploadTelemetry(cur.callId, cur.participantId)
  }

  /** 对方的声音开始播放了（CallAudio 的 playing） */
  function audioPlaying(): void {
    if (current.value) telemetry.mark('firstAudioPlayingMs')
  }

  /** 浏览器拦了自动播放 */
  function playbackBlocked(): void {
    if (current.value) telemetry.count('blocked')
  }

  function dispose(): void {
    listeners?.abort()
    finish(undefined, 'dispose')
  }

  return {
    enter, finish, dispose, reconcileCurrent, syncSubscriptions, participantLeft,
    ringIncoming, stopRingtone, markAnswered, toggleMic, toggleCam, flipCamera, toggleScreen, setScreenQuality, audioPlaying, playbackBlocked,
  }
}

export type CallController = ReturnType<typeof createCallController>
