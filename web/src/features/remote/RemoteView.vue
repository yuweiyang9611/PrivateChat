<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue'
import { onBeforeRouteLeave, useRouter } from 'vue-router'
import { useI18n } from 'vue-i18n'
import { ElMessage, ElMessageBox } from 'element-plus'
import { ArrowDown, Close, EditPen, FullScreen, Headset } from '@element-plus/icons-vue'
import { useFamilyStore } from '@/stores/family'
import { useRemoteStore } from '@/stores/remote'
import { RemoteClient, webCodecsSupported, type AudioState, type LineProblem, type LineState, type LinkState, type RemoteStats } from './RemoteClient'
import { realtimeSupported } from './RemoteRealtime'
import { audioSupported } from './RemoteAudio'
import {
  CUSTOM_FPS, CUSTOM_KBPS, CUSTOM_RESOLUTIONS, DesktopKind, DesktopReason, desktopKindName, desktopReasonName, Features, legacyQualityOf,
  normalizeVideoSettings, Quality, StatsFlags, StatusCode, VIDEO_MODE_KEYS, VIDEO_PRESETS, VideoMode,
  type MonitorInfo, type QualityPreset, type VideoSettings,
} from './protocol'
import { loadSavedLine, saveLine } from './savedLine'
import type { FastLineSuggestionReason } from './fastLineAdvisor'
import { formatKbps } from './format'
import { useRemoteInput } from './useRemoteInput'
import { useRemoteCursor } from './useRemoteCursor'
import { useViewerTelemetry } from './useViewerTelemetry'
import { requestedSessionRoute } from './viewerStartup'

const props = defineProps<{ id: string }>()
const { t, locale } = useI18n()
const router = useRouter()
const remote = useRemoteStore()
const family = useFamilyStore()

const root = ref<HTMLDivElement>()
const canvas = ref<HTMLCanvasElement>()
const stage = ref<HTMLDivElement>()
const textInput = ref<{ focus: () => void }>()
const notFound = ref(false)
const link = ref<LinkState>('connecting')
const video = ref<{ width: number; height: number; fps: number; monitor: number } | null>(null)
const monitors = ref<MonitorInfo[]>([])
const stats = ref<RemoteStats | null>(null)
const blocked = ref<{ code: number; message: string } | null>(null)
const unsupported = ref(!webCodecsSupported())
/** 这个窗口的控制连接被别的窗口 / 设备顶掉了（会话还在，在那边用着） */
const replaced = ref(false)
/**
 * 画质：记在这台设备上（现在用哪一档、自定义里选过什么），默认自动。
 * 对方的程序是老版本（0.8.5 及以前，VideoConfig 里没有 VideoSettings 功能位）时只认识流畅 / 清晰两档：工具栏上给它原来的两个按钮（quality）
 */
const VIDEO_KEY = 'remote.video'
const savedVideo = loadVideo()
const videoSettings = ref<VideoSettings>(savedVideo.current)
const customVideo = ref<VideoSettings>(savedVideo.custom)
/** 自定义那一行（分辨率、帧率、码率上限）开着 */
const customOpen = ref(false)
const quality = ref<QualityPreset>(Quality.Smooth)
/** 对方的远程协助程序支持哪些可选功能（声音、码率自动调）；老版本是 0 */
const features = ref(0)
/** 要不要听对方电脑的声音：记在这台设备上，默认开 */
const SOUND_KEY = 'remote.sound'
const sound = ref(loadSound())
const audioState = ref<AudioState>('off')
const session = computed(() => remote.sessions[props.id])
const targetDeviceId = computed(() => session.value?.targetDeviceId ?? null)
const state = computed(() => session.value?.state)
const secureDesktop = computed(() => blocked.value?.code === StatusCode.SecureDesktop)

/**
 * 画面和声音走哪条线路：快速（经 Cloudflare Realtime，不绕回家里的服务器）还是标准（经服务器中继）。
 * 按目标电脑（deviceId）记在这台设备上，默认快速。两条线路之间不自动换：快速线路出了问题只提示（lineProblem / lineSuggestion），
 * 要不要切到标准线路由用户决定。
 */
const fast = ref(loadFast(targetDeviceId.value))
/**
 * 这次从标准线路开始，只是因为上次在这台电脑上选了它（或旧全局兜底）。用户常常忘了以前切过，以为快速线路坏了，
 * 所以在线路按钮旁边说一句；在这个页面上自己选过一次就不再说
 */
const lineFromLastTime = ref(!fast.value)
let userChoseLine = false
let userChoicePersisted = true
let loadedLineForDevice: string | null = targetDeviceId.value
const line = ref<LineState>('relay')
const lineProblem = ref<LineProblem | null>(null)
/** 快速线路持续实际高丢包或卡顿时给出的一次性切线建议；null = 不显示 */
const lineSuggestion = ref<FastLineSuggestionReason | null>(null)
/** 本次会话里已展示过一次建议：忽略、切线或恢复后不再重复弹出 */
let lineSuggestionShown = false
/** 对方电脑在中继上已经静了几秒（RemoteClient 的 quiet 事件，≥ 5 才有）；0 = 没静 */
const peerQuiet = ref(0)
/** 已经排上去播放的声音（采样点数、最近的峰值）：端到端测试靠它确认真的解出了声音 */
const audioInfo = ref({ scheduled: 0, peak: 0 })
const fullscreen = ref(false)
const now = ref(Date.now())
let client: RemoteClient | null = null
let tick: number | undefined

let endingOnLeave = false
const { telemetryFor, reportTelemetry, finishSession } = useViewerTelemetry({
  isReplaced: () => replaced.value,
  isEnded: () => endingOnLeave || !session.value || !!session.value.endedAt,
})
const input = useRemoteInput({
  canvas, stage, textInput, session, replaced, secureDesktop, features, link,
  getClient: () => client,
  notify: (type, key) => toast(type, t(key)),
})
const {
  desktop, canOperate: control, canSas, maskText, textOpen, textValue,
  special, sendText, onPointerMove, onPointerDown, onPointerUp, onMouseUp, onWheel, onKeyDown, onKeyUp, releaseAll,
} = input
/** 鼠标指针这边自己画（对方 0.8.21 起）：控制时换成对方的指针形状，不用等一个来回；只看时叠在对方报的位置上 */
const remoteCursor = useRemoteCursor({ canvas, stage, controlling: control, features })
const { mode: cursorMode, cursorCss, overlay: cursorOverlay } = remoteCursor

function onCanvasPointerMove(e: PointerEvent): void {
  onPointerMove(e)
  remoteCursor.onPointerMove(e)
}

/** 对方能说清暂停原因时显示对应提示。 */
const DESKTOP_HINTS: Partial<Record<number, string>> = {
  [DesktopReason.NotYet]: 'remote.viewer.desktopHints.notYet',
  [DesktopReason.CannotFollow]: 'remote.viewer.desktopHints.cannotFollow',
  [DesktopReason.LocalOff]: 'remote.viewer.desktopHints.localOff',
  [DesktopReason.ServerOff]: 'remote.viewer.desktopHints.serverOff',
  [DesktopReason.NeedsUacConsent]: 'remote.viewer.desktopHints.needsUacConsent',
  [DesktopReason.UnattendedUacOff]: 'remote.viewer.desktopHints.unattendedUacOff',
  [DesktopReason.LockNeedsPin]: 'remote.viewer.desktopHints.lockNeedsPin',
  [DesktopReason.LocalUser]: 'remote.viewer.desktopHints.localUser',
  [DesktopReason.SignIn]: 'remote.viewer.desktopHints.signIn',
  [DesktopReason.Unknown]: 'remote.viewer.desktopHints.unknown',
}
const pausedDesktop = computed(() => (desktop.value && !desktop.value.see ? desktop.value : null))
const pausedHint = computed(() => t(DESKTOP_HINTS[pausedDesktop.value?.reason ?? -1] ?? 'remote.viewer.secureDesktopHint'))
const targetDevice = computed(() => remote.devices.find((device) => device.id === session.value?.targetDeviceId))
const pausedInUserMode = computed(() => targetDevice.value?.online && targetDevice.value.agentMode === 'user')
const securePrompt = computed(() => desktop.value?.kind === DesktopKind.SecurePrompt && desktop.value.see && !secureDesktop.value)
/** 对方电脑在锁屏上、这边能看（PIN、免同意名单的远程）。 */
const lockScreen = computed(() => desktop.value?.kind === DesktopKind.LockScreen && desktop.value.see && !secureDesktop.value)
/** 安全界面、锁屏上的标签：能看不能操作时说为什么（电脑前有人在用 / 只能看）。 */
const secureLabelHint = computed(() => {
  if (!desktop.value || desktop.value.operate) return ''
  if (desktop.value.reason === DesktopReason.LocalUser) return t('remote.viewer.desktopHints.localUser')
  return securePrompt.value ? t('remote.viewer.securePromptHint') : t('remote.viewer.lockScreenHint')
})
const primary = computed(() => monitors.value.find(m => m.primary))
const secondsLeft = computed(() => (session.value ? Math.max(0, Math.ceil((new Date(session.value.expiresAt).getTime() - now.value) / 1000)) : 0))
const ownerName = computed(() => (session.value ? family.nameOf(session.value.deviceOwnerId) : ''))
const endReason = computed(() => {
  const r = session.value?.endReason
  return r && ['declined', 'timeout', 'controller', 'agent', 'stopped', 'revoked', 'disconnected', 'replaced'].includes(r) ? t(`remote.reasons.${r}`) : t('remote.viewer.ended')
})
/** 对方的程序能传声音，这个浏览器也放得了 */
const canSound = computed(() => (features.value & Features.Audio) !== 0 && audioSupported() && audioState.value !== 'unsupported')
const soundLabel = computed(() => {
  if (!canSound.value || !sound.value) return t('remote.viewer.soundOff')
  return audioState.value === 'blocked' ? t('remote.viewer.soundBlocked') : t('remote.viewer.soundOn')
})
const soundTitle = computed(() => {
  if (!video.value) return ''
  if ((features.value & Features.Audio) === 0) return t('remote.viewer.soundNeedsUpdate')
  if (!audioSupported() || audioState.value === 'unsupported') return t('remote.viewer.soundUnsupported')
  return ''
})
/** 对方的程序和这个浏览器都能走快速线路（服务器没配 Cloudflare Realtime 时对方不会声明支持） */
const canFast = computed(() => (features.value & Features.Realtime) !== 0 && realtimeSupported())
/**
 * "对方电脑暂时没有响应"：只是提示，不挡操作。暂停 / 安全桌面、截屏失败、等对方连上来、重连中这些遮罩说得更准，那时不摆
 * （那些状态下要么对方自己说了原因，要么这边已经知道断了）
 */
const showQuiet = computed(() => peerQuiet.value > 0 && state.value === 'Active' && !replaced.value && !unsupported.value
  && !secureDesktop.value && !blocked.value && link.value === 'streaming')
/**
 * 快速线路持续实际高丢包或卡顿时克制展示一次的切线建议：不挡画面操作，也不干扰失败重试、权限暂停、截屏失败或断线重连。
 */
const showLineSuggestion = computed(() => lineSuggestion.value !== null && state.value === 'Active' && !replaced.value && !unsupported.value
  && !secureDesktop.value && !blocked.value && !pausedDesktop.value && link.value === 'streaming' && !!video.value
  && line.value === 'realtime' && canFast.value && fast.value)
const lineSuggestionText = computed(() => (
  lineSuggestion.value === 'loss' ? t('remote.viewer.lineSuggestLoss')
    : lineSuggestion.value === 'stutter' ? t('remote.viewer.lineSuggestStutter') : ''
))
/**
 * 告诉用户画面糊是因为网络：自动画质因为网速降了分辨率，或者码率被压到了档位上限的四成以下而且不到 2 Mbps
 * （上限高的档位，5 Mbps 也够看清楚了，不算慢）
 */
const slow = computed(() => {
  const s = stats.value
  if (!s) return false
  return (s.flags & StatsFlags.LoweredForNetwork) !== 0 || (s.target > 0 && s.max > 0 && s.target < s.max * 0.4 && s.target < 2000)
})
/** 对方电脑采集、编码跟不上（软件编码，电脑慢的话分辨率高、帧率高就忙不过来）：告诉用户卡是因为那边的电脑 */
const busy = computed(() => !!stats.value && (stats.value.flags & (StatsFlags.CpuBound | StatsFlags.LoweredForCpu)) !== 0)
const busyText = computed(() => t((stats.value?.flags ?? 0) & StatsFlags.LoweredForCpu ? 'remote.viewer.busyLowered' : 'remote.viewer.busy'))
const busyTitle = computed(() => {
  const s = stats.value
  if (!s) return t('remote.viewer.busyTitleShort')
  // 只是之前忙不过来、已经降了分辨率（这一会儿跟得上）：不报现在每帧花多久——降了以后变少了，报出来像是不忙
  if ((s.flags & StatsFlags.CpuBound) === 0 && (s.flags & StatsFlags.LoweredForCpu) !== 0) return t('remote.viewer.busyLoweredTitle')
  const total = s.captureMs + s.encodeMs
  if (total <= 0) return t('remote.viewer.busyTitleShort')
  // 对方按每秒几帧出：设的帧率；这边请它少发过的话按请的（和它判断忙不忙用的是同一个数）
  const configured = video.value?.fps || 30
  const fps = s.fpsCap > 0 ? Math.min(s.fpsCap, configured) : configured
  const most = Math.floor(1000 / total)
  const cost = { ms: ms(total), capture: ms(s.captureMs), encode: ms(s.encodeMs) }
  // 按每帧花的时间算，每秒出不到这么多帧：说最多出几帧。还出得到（一帧的时间用掉八成五就算忙不过来）就说一帧的时间快用完了，
  // 不报一个比现在的帧率还高的数
  if (most < fps) return t('remote.viewer.busyTitle', { ...cost, fps: Math.max(1, most) })
  return t('remote.viewer.busyTitleTight', { ...cost, fps, interval: Math.round(1000 / fps) })
})
const oldAgent = computed(() => !!video.value && (features.value & Features.AdaptiveBitrate) === 0)
const statsText = computed(() => {
  if (!video.value || !stats.value) return ''
  const text = `${video.value.width}×${video.value.height} · ${stats.value.decoded} fps · ${formatKbps(stats.value.kbps)} · ${stats.value.rtt} ms`
  return line.value === 'realtime' ? `${text} · ${t('remote.viewer.lineFastActive')}` : text
})
/** 鼠标停在统计上时：对方电脑每帧采集、编码花多久（0.8.6 起），码率现在定在多少、最高多少 */
const statsTitle = computed(() => {
  const s = stats.value
  if (!s) return undefined
  const rate = { target: formatKbps(s.target), max: formatKbps(s.max) }
  if (s.captureMs > 0 || s.encodeMs > 0) return t('remote.viewer.statsTitle', { capture: ms(s.captureMs), encode: ms(s.encodeMs), ...rate })
  return s.max > 0 ? t('remote.viewer.statsTitleRate', rate) : undefined
})
/** 老版本的被控端只认识流畅 / 清晰两档：给它显示原来的两个按钮。还没收到 VideoConfig 时按新版本算 */
const legacyQuality = computed(() => !!video.value && (features.value & Features.VideoSettings) === 0)
const videoKey = computed(() => VIDEO_MODE_KEYS[videoSettings.value.mode])
const videoItems = computed(() => [
  { key: 'auto', name: t('remote.viewer.videoModes.auto'), detail: t('remote.viewer.videoAutoDetail') },
  ...(['smooth', 'clear', 'original'] as const).map((key) => ({ key, name: t(`remote.viewer.videoModes.${key}`), detail: videoDetail(VIDEO_PRESETS[key]) })),
  { key: 'custom', name: t('remote.viewer.videoCustomItem'), detail: videoDetail(customVideo.value) },
])

/** 毫秒数：保留一位小数，整数不带 .0 */
function ms(n: number): string {
  return String(Math.round(n * 10) / 10)
}

function resKey(w: number, h: number): string {
  return `${w}x${h}`
}

function videoDetail(s: VideoSettings): string {
  const res = s.maxWidth && s.maxHeight ? `${s.maxWidth}×${s.maxHeight}` : t('remote.viewer.videoNative')
  return t('remote.viewer.videoDetail', { res, fps: s.fps, kbps: formatKbps(s.maxKbps) })
}

function loadVideo(): { current: VideoSettings; custom: VideoSettings } {
  try {
    return normalizeVideoSettings(JSON.parse(localStorage.getItem(VIDEO_KEY) ?? 'null'))
  } catch {
    return normalizeVideoSettings(null)
  }
}

function loadFast(deviceId: string | null): boolean {
  return loadSavedLine(deviceId) !== 'relay'
}

function syncSavedLine(force = false): void {
  const deviceId = targetDeviceId.value
  if (!deviceId) return
  if (!force && (userChoseLine || loadedLineForDevice === deviceId)) return
  if (force && userChoseLine && !userChoicePersisted) return
  const next = loadFast(deviceId)
  const changed = next !== fast.value
  fast.value = next
  loadedLineForDevice = deviceId
  if (!userChoseLine || changed) lineFromLastTime.value = !next
}

function loadSound(): boolean {
  try {
    return localStorage.getItem(SOUND_KEY) !== '0'
  } catch {
    return true
  }
}

/** 全屏时提示要放在全屏元素里面，否则看不见 */
function toast(type: 'success' | 'warning' | 'error', message: string): void {
  ElMessage({ type, message, appendTo: fullscreen.value ? root.value : undefined })
}

onMounted(async () => {
  void family.load()
  if (!remote.devices.length) void remote.load().catch(() => undefined)
  tick = window.setInterval(() => (now.value = Date.now()), 1000)
  document.addEventListener('fullscreenchange', onFullscreenChange)
  try {
    await remote.get(props.id)
  } catch {
    notFound.value = true
  }
})

onBeforeUnmount(() => {
  window.clearInterval(tick)
  document.removeEventListener('fullscreenchange', onFullscreenChange)
  stopClient()
  if (document.fullscreenElement) void document.exitFullscreen().catch(() => undefined)
})

// 在应用里离开这个页面（返回、点导航）就结束远程，别让对方电脑上的红条再挂 30 秒；刷新页面则会接着连。
// 已经在别的窗口 / 设备上接着用了的不结束
onBeforeRouteLeave(() => {
  if (session.value && !session.value.endedAt && !replaced.value) {
    endingOnLeave = true
    void remote.end(props.id).catch(() => undefined)
  }
})

// "再试一次"换成了新会话（同一个组件，参数变了）：清掉上一次的画面状态
watch(() => props.id, (id, old) => {
  if (id === old) return
  stopClient()
  finishSession()
  endingOnLeave = false
  notFound.value = false
  replaced.value = false
  link.value = 'connecting'
  video.value = null
  features.value = 0
  audioState.value = 'off'
  line.value = 'relay'
  lineProblem.value = null
  lineSuggestion.value = null
  lineSuggestionShown = false
  userChoseLine = false
  userChoicePersisted = true
  loadedLineForDevice = targetDeviceId.value
  fast.value = loadFast(targetDeviceId.value)
  lineFromLastTime.value = !fast.value
  peerQuiet.value = 0
  monitors.value = []
  stats.value = null
  blocked.value = null
  input.resetDesktop()
  remoteCursor.reset()
  textOpen.value = false
  customOpen.value = false
  void remote.get(id).catch(() => (notFound.value = true))
})

watch(targetDeviceId, () => {
  syncSavedLine()
})

watch([state, canvas], async ([s]) => {
  if (s === 'Active' && !client && !unsupported.value && !replaced.value) {
    await nextTick()
    // 等待期间可能已经被另一次触发启动过（挂载时 state 和 canvas 先后变化）
    if (client || state.value !== 'Active' || !canvas.value || unsupported.value || replaced.value) return
    startClient()
  } else if (s === 'Ended') {
    stopClient()
    finishSession()
  }
}, { immediate: true })

function startClient(): void {
  if (!canvas.value) return
  syncSavedLine()
  audioState.value = 'off'
  audioInfo.value = { scheduled: 0, peak: 0 }
  line.value = 'relay'
  lineProblem.value = null
  lineSuggestion.value = null
  peerQuiet.value = 0
  input.resetDesktop()
  remoteCursor.reset()
  const data = telemetryFor(props.id)
  data.lineStarted(fast.value)
  function noteDesktop() {
    data.desktopChanged(performance.now(), secureDesktop.value, pausedDesktop.value?.reason,
      !secureDesktop.value && desktop.value?.see ? desktop.value.kind : null)
  }
  const c = new RemoteClient(props.id, canvas.value, {
    state: (s) => {
      link.value = s
      if (s === 'streaming' || s === 'waiting-agent') {
        input.resetDesktop()
      }
    },
    config: (v) => {
      video.value = v
      features.value = v.features
      // 知道对方能传声音了：按这台设备上记的选择打开（只在状态要变的时候说）
      if (sound.value && canSound.value && audioState.value === 'off') c.setAudio(true)
    },
    monitors: (m) => (monitors.value = m),
    stats: (s) => {
      stats.value = s
      audioInfo.value = c.audioProgress
    },
    status: (code, message) => {
      if (client !== c) return
      if (code === StatusCode.Unsupported) {
        toast('warning', message)
        return
      }
      if (code === StatusCode.SecureDesktop) {
        input.cancelInput()
      } else if (secureDesktop.value) {
        if (code !== StatusCode.Ok) return
        // 两条线路共用 canvas。恢复显示前清掉上次的画面，等新画面到达后再展示。
        const surface = canvas.value
        surface?.getContext('2d')?.clearRect(0, 0, surface.width, surface.height)
      }
      blocked.value = code === StatusCode.Ok ? null : { code, message }
      noteDesktop()
    },
    // 对方说在哪种界面上、为什么停了：暂停的遮罩照旧跟着状态（Status）走，这里只换上它说的原因
    desktop: (d) => {
      if (client !== c) return
      input.updateDesktop(d)
      noteDesktop()
    },
    desktopSeen: (epoch) => {
      if (client === c) input.desktopSeen(epoch)
    },
    clipboard: (text) => {
      if (client === c) input.receiveClipboard(text)
    },
    cursor: (f) => {
      if (client === c) remoteCursor.onFrame(f)
    },
    ended: (why) => {
      if (client !== c) return
      client = null
      input.clearPendingInput()
      if (why === 'replaced') {
        // 在别的窗口 / 设备上接着用了：把这边看到的先报上去，之后由那边报
        reportTelemetry(false, true)
        replaced.value = true
      }
      void remote.get(props.id).catch(() => undefined)
    },
    unsupported: () => (unsupported.value = true),
    audio: (s) => (audioState.value = s),
    line: (s, problem) => {
      line.value = s
      // 快速线路接不上、中途断了：不自动换线路，把原因摆在画面上，由用户决定要不要切到标准线路
      lineProblem.value = problem ?? null
    },
    // 只提示，不做别的（不重连、不换线路）：恢复以后自己接着来
    quiet: (seconds) => {
      if (client === c) peerQuiet.value = seconds
    },
    lineSuggestion: (reason) => {
      if (client !== c) return
      if (!reason) {
        lineSuggestion.value = null
        return
      }
      if (lineSuggestionShown) return
      lineSuggestionShown = true
      lineSuggestion.value = reason
    },
  }, data)
  client = c
  // 画质按这台设备上记着的来：先交给它记着，对方连上来就发（老版本的程序按最接近的那一档）
  quality.value = legacyQualityOf(videoSettings.value)
  c.setVideo(videoSettings.value)
  // 选的是快速线路的话，等对方的程序报上来支持就去接（只用这条线路）
  c.setTransport(fast.value)
  c.connect()
  void nextTick(() => stage.value?.focus())
}

function stopClient(): void {
  if (!client) return
  client.close()
  client = null
  lineSuggestion.value = null
  peerQuiet.value = 0
  input.clearPendingInput()
  remoteCursor.reset()
}

/** 在这个窗口接着用（把别处的控制连接顶掉） */
function takeOver(): void {
  replaced.value = false
  link.value = 'connecting'
  syncSavedLine(true)
  if (state.value === 'Active' && !client) startClient()
}

async function end(): Promise<void> {
  try {
    await remote.end(props.id)
  } catch (e) {
    toast('error', (e as Error).message)
  }
}

async function again(): Promise<void> {
  const requestedAt = performance.now()
  const s = session.value
  if (!s) return
  let pin: string | undefined
  if (s.consent === 'Unattended') {
    // 上一次是凭 PIN 进来的（电脑前多半没人点同意）：再要一次 PIN
    try {
      pin = (await ElMessageBox.prompt(t('remote.pinPrompt'), t('remote.pinTitle'), {
        inputType: 'password',
        inputPattern: /^\d{6,12}$/,
        inputErrorMessage: '6 到 12 位数字',
        confirmButtonText: t('remote.control'),
        cancelButtonText: t('common.cancel'),
        appendTo: fullscreen.value ? root.value : undefined,
      })).value
    } catch {
      return
    }
  }
  try {
    const next = await remote.start(s.targetDeviceId, s.mode, pin)
    await router.replace(requestedSessionRoute(next.id, requestedAt))
  } catch (e) {
    toast('error', (e as Error).message)
  }
}

/** 老版本的程序：两档里选一档。不记到这台设备上（记着的还是在新版本上选的），只记在这次远程里 */
function setQuality(q: QualityPreset): void {
  quality.value = q
  // 对方中途升级成新版本的话，菜单上显示的和它用着的一致（它会把这一档对到流畅 / 清晰）
  videoSettings.value = { ...(q === Quality.Sharp ? VIDEO_PRESETS.clear : VIDEO_PRESETS.smooth) }
  client?.setQuality(q)
}

function sameVideo(a: VideoSettings, b: VideoSettings): boolean {
  return a.mode === b.mode && a.maxWidth === b.maxWidth && a.maxHeight === b.maxHeight && a.fps === b.fps && a.maxKbps === b.maxKbps
}

/** 换画质：马上告诉对方，并记在这台设备上 */
function applyVideo(s: VideoSettings): void {
  const changed = !sameVideo(s, videoSettings.value)
  videoSettings.value = s
  // 老版本的两个按钮跟着这次发出去的 SetQuality 走：还没收到 VideoConfig 时在菜单里选过，对方原来是老版本的话，按钮上亮的就是它用着的那档
  quality.value = legacyQualityOf(s)
  try {
    localStorage.setItem(VIDEO_KEY, JSON.stringify({ current: s, custom: customVideo.value }))
  } catch {
    // 无痕窗口等存不了：这次会话里照样生效
  }
  if (changed) client?.setVideo(s)
}

/** 画质菜单：几个固定档直接换；自定义…换成自定义里选的，并打开那一行 */
function pickVideo(command: string): void {
  if (command === 'custom') {
    applyVideo({ ...customVideo.value })
    customOpen.value = true
    // 焦点回到画面：不然菜单收起后焦点落在画质按钮上，接着按的键到不了对方电脑（方向键、回车还会把菜单再打开）
    stage.value?.focus()
    return
  }
  const preset = VIDEO_PRESETS[command as keyof typeof VIDEO_PRESETS]
  if (!preset) return
  applyVideo({ ...preset })
  customOpen.value = false
  stage.value?.focus()
}

/** 自定义那一行里改了一项：马上按自定义用上 */
function setCustom(patch: Partial<Omit<VideoSettings, 'mode'>>): void {
  customVideo.value = { ...customVideo.value, ...patch, mode: VideoMode.Custom }
  applyVideo({ ...customVideo.value })
  refocusAfterSelect()
}

/**
 * 下拉框里选完一项，焦点回到画面。el-select 发出选中的值之后才把焦点放回它自己的输入框，这里马上 focus 会被它盖掉，
 * 所以等下一拍。不然接着按的方向键、回车被下拉框接走：打开菜单、换成别的选项，键也到不了对方电脑
 */
function refocusAfterSelect(): void {
  void nextTick(() => stage.value?.focus())
}

function setCustomRes(key: string): void {
  const r = CUSTOM_RESOLUTIONS.find(([w, h]) => resKey(w, h) === key)
  if (r) setCustom({ maxWidth: r[0], maxHeight: r[1] })
}

function closeCustom(): void {
  customOpen.value = false
  stage.value?.focus()
}

/** source：在菜单里选的（menu），还是在"没接上 / 暂停 / 卡顿建议"的提示上点的"用标准线路"（overlay）——遥测分开记 */
function setFast(value: boolean, source: 'menu' | 'overlay' = 'menu'): void {
  // 快速线路不可用时（旧被控端、浏览器不支持 WebRTC、或服务端关闭快速线路）不得把用户偏好误覆盖成标准线路
  const fastAvailable = canFast.value || line.value !== 'relay'
  const serverOff = lineProblem.value?.kind?.code === 'serverOff'
  if (!fastAvailable) return
  if (value !== fast.value) telemetryFor(props.id).lineChosen(value, source)
  fast.value = value
  lineFromLastTime.value = false
  lineSuggestion.value = null
  userChoseLine = true
  // 无痕窗口等存不了也没关系：这次会话里照样生效；服务端未开启快速线路时只切本次会话，不覆盖偏好
  if (value || !serverOff) {
    userChoicePersisted = saveLine(targetDeviceId.value, value ? 'realtime' : 'relay')
  } else {
    userChoicePersisted = false
  }
  client?.setTransport(value)
  stage.value?.focus()
}

function dismissLineSuggestion(): void {
  lineSuggestionShown = true
  lineSuggestion.value = null
  client?.dismissLineSuggestion?.()
  stage.value?.focus()
}

/**
 * 快速线路出问题时摆在画面上的那句话：上次的原因 + 现在在做什么（等着第几次重试 / 正在重试 / 停下来了）。
 * 原因按种类翻译成界面的语言；没有种类的照原文。
 */
const lineProblemText = computed(() => {
  const p = lineProblem.value
  if (!p) return ''
  // setup、agent 这两种的原文是服务器 / 对方电脑给的中文，比通用的那句具体：中文界面照原文，别的语言用通用的
  const original = !p.kind || ((p.kind.code === 'setup' || p.kind.code === 'agent') && locale.value.startsWith('zh'))
  const reason = original ? p.reason : t(`remote.viewer.lineReasons.${p.kind!.code}`, { seconds: p.kind!.seconds ?? 0 })
  const key = { waiting: 'lineProblemWaiting', trying: 'lineProblemTrying', manual: 'lineProblemManual', stopped: 'lineProblemStopped' }[p.phase]
  return t(`remote.viewer.${key}`, { reason, n: p.attempt, max: p.max })
})
/** 自动重试用完停下来了：不再是"正在接" */
const lineStopped = computed(() => lineProblem.value?.phase === 'stopped')
/** "重试"只在点了有用时给：等着下一次自动重试（跳过等待）、或者已经停下来；正在接的时候点了没反应，不摆 */
const canRetryFast = computed(() => lineProblem.value?.phase === 'waiting' || lineProblem.value?.phase === 'stopped')

/** 跳过自动重试的等待，或在尝试用尽后再试一轮 */
function retryFast(): void {
  client?.retryRealtime()
  stage.value?.focus()
}

function selectMonitor(index: number): void {
  client?.selectMonitor(index)
  refocusAfterSelect()
}

function toggleSound(): void {
  // 浏览器还不让出声（刷新页面后直接进来的）：这一下点击就是它要的"用户操作"，不是要关声音
  if (sound.value && audioState.value === 'blocked') {
    client?.resumeAudio()
    return
  }
  sound.value = !sound.value
  try {
    localStorage.setItem(SOUND_KEY, sound.value ? '1' : '0')
  } catch {
    // 无痕窗口等存不了：这次会话里照样生效
  }
  client?.setAudio(sound.value && canSound.value)
  client?.resumeAudio()
  stage.value?.focus()
}

async function toggleFullscreen(): Promise<void> {
  if (document.fullscreenElement) {
    await document.exitFullscreen().catch(() => undefined)
    return
  }
  await root.value?.requestFullscreen().catch(() => undefined)
  // 全屏时锁住键盘：Esc、Alt+Tab、Win 也能发给对方（只有 Chromium 支持）
  const keyboard = (navigator as Navigator & { keyboard?: { lock?: () => Promise<void> } }).keyboard
  await keyboard?.lock?.().catch(() => undefined)
  stage.value?.focus()
}

function onFullscreenChange(): void {
  fullscreen.value = !!document.fullscreenElement
  if (!fullscreen.value) (navigator as Navigator & { keyboard?: { unlock?: () => void } }).keyboard?.unlock?.()
}
</script>

<template>
  <div ref="root" class="fixed inset-0 z-[2000] flex flex-col bg-black text-white" data-testid="remote-view">
    <!-- 工具栏 -->
    <header class="flex shrink-0 flex-wrap items-center gap-2 px-3 py-2" style="background: #1c1a19">
      <div class="min-w-0 text-sm" :class="securePrompt || lockScreen ? 'flex basis-full flex-wrap items-center gap-y-1' : 'flex-1 truncate'">
        <span class="font-medium">{{ session?.deviceName }}</span>
        <span v-if="session?.mode === 'View'" class="ml-2 rounded px-1.5 py-0.5 text-xs" style="background: #3a3530">{{ t('remote.viewer.viewOnly') }}</span>
        <span
          v-if="securePrompt" class="ml-2 rounded bg-amber-100 px-2 py-1 text-xs text-amber-950" role="status" data-testid="remote-secure-prompt"
          :data-desktop-reason="desktopReasonName(desktop!.reason)"
        >
          {{ t(desktop!.uac ? 'remote.viewer.securePrompt' : 'remote.viewer.secureScreen') }}<template v-if="secureLabelHint"> · {{ secureLabelHint }}</template>
        </span>
        <span
          v-if="lockScreen" class="ml-2 rounded bg-violet-100 px-2 py-1 text-xs text-violet-950" role="status" data-testid="remote-lock-screen"
          :data-desktop-reason="desktopReasonName(desktop!.reason)"
        >
          {{ t('remote.viewer.lockScreen') }}<template v-if="secureLabelHint"> · {{ secureLabelHint }}</template>
        </span>
        <el-button v-if="(securePrompt || lockScreen) && canSas" size="small" data-testid="secure-prompt-sas" @click="special('ctrlAltDel')">Ctrl+Alt+Del</el-button>
        <button v-if="securePrompt && primary && video && primary.index !== video.monitor" type="button" class="ml-2 text-xs underline" data-testid="remote-primary" @click="selectMonitor(primary.index)">
          {{ t('remote.viewer.securePromptPrimary') }}
        </button>
        <template v-if="!secureDesktop">
          <span
            v-if="statsText" class="ml-2 text-xs text-gray-400" :data-line="line" :title="statsTitle"
            :data-capture-ms="stats?.captureMs" :data-encode-ms="stats?.encodeMs" :data-flags="stats?.flags" data-testid="remote-stats"
          >{{ statsText }}</span>
          <span v-if="slow" class="ml-2 rounded px-1.5 py-0.5 text-xs" style="background: #5c4514; color: #ffd98a" :title="t('remote.viewer.slowTitle', { target: formatKbps(stats!.target), max: formatKbps(stats!.max) })" data-testid="remote-slow">{{ t('remote.viewer.slow') }}</span>
          <span v-else-if="oldAgent" class="ml-2 rounded px-1.5 py-0.5 text-xs" style="background: #3a3530" :title="t('remote.viewer.oldAgentTitle')" data-testid="remote-old-agent">{{ t('remote.viewer.oldAgent') }}</span>
          <span v-if="busy" class="ml-2 rounded px-1.5 py-0.5 text-xs" style="background: #5c4514; color: #ffd98a" :title="busyTitle" data-testid="remote-busy">{{ busyText }}</span>
        </template>
      </div>
      <template v-if="state === 'Active' && !replaced && !secureDesktop">
        <!-- 老版本的程序只认识两档 -->
        <el-radio-group v-if="legacyQuality" :model-value="quality" size="small" @update:model-value="(q) => setQuality(q as QualityPreset)">
          <el-radio-button :value="Quality.Smooth" data-testid="remote-quality-smooth">{{ t('remote.viewer.smooth') }}</el-radio-button>
          <el-radio-button :value="Quality.Sharp" data-testid="remote-quality-sharp">{{ t('remote.viewer.sharp') }}</el-radio-button>
        </el-radio-group>
        <el-dropdown v-else trigger="click" :teleported="false" @command="pickVideo">
          <el-button size="small" :title="t('remote.viewer.videoTitle')" data-testid="remote-video">{{ t('remote.viewer.video', { name: t(`remote.viewer.videoModes.${videoKey}`) }) }}<el-icon class="ml-1"><ArrowDown /></el-icon></el-button>
          <template #dropdown>
            <el-dropdown-menu>
              <el-dropdown-item v-for="item in videoItems" :key="item.key" :command="item.key" :divided="item.key === 'custom'" :data-testid="`remote-video-${item.key}`">
                <div class="flex flex-col py-0.5 leading-tight">
                  <span :style="item.key === videoKey ? 'color: var(--el-color-primary); font-weight: 500' : undefined">{{ item.name }}</span>
                  <span class="text-xs" style="color: var(--el-text-color-secondary)">{{ item.detail }}</span>
                </div>
              </el-dropdown-item>
            </el-dropdown-menu>
          </template>
        </el-dropdown>
        <el-radio-group v-if="canFast" :model-value="fast" size="small" :title="t('remote.viewer.lineTitle')" @update:model-value="(v) => setFast(v as boolean)">
          <el-radio-button :value="true" data-testid="remote-line-fast">{{ line === 'connecting' && !lineStopped ? t('remote.viewer.lineConnecting') : t('remote.viewer.lineFast') }}</el-radio-button>
          <el-radio-button :value="false" data-testid="remote-line-standard">{{ t('remote.viewer.lineStandard') }}</el-radio-button>
        </el-radio-group>
        <span
          v-if="canFast && !fast && lineFromLastTime" class="text-xs text-gray-400" :title="t('remote.viewer.lineRememberedTitle')"
          data-testid="remote-line-remembered"
        >{{ t('remote.viewer.lineRemembered') }}</span>
        <!-- 全屏时弹层要留在全屏元素里面，不能挂到 body 上 -->
        <el-select v-if="monitors.length > 1" :model-value="video?.monitor" size="small" class="!w-36" :teleported="false" data-testid="remote-monitor" @update:model-value="selectMonitor">
          <el-option v-for="m in monitors" :key="m.index" :value="m.index" :label="`${t('remote.viewer.monitor', { n: m.index + 1 })} ${m.width}×${m.height}`" />
        </el-select>
        <template v-if="control">
          <el-dropdown trigger="click" :teleported="false" @command="special">
            <el-button size="small">{{ t('remote.viewer.keys') }}<el-icon class="ml-1"><ArrowDown /></el-icon></el-button>
            <template #dropdown>
              <el-dropdown-menu>
                <el-dropdown-item v-if="canSas" command="ctrlAltDel" data-testid="remote-sas">Ctrl+Alt+Del</el-dropdown-item>
                <el-dropdown-item command="win">{{ t('remote.viewer.win') }}</el-dropdown-item>
                <el-dropdown-item command="taskManager">{{ t('remote.viewer.taskManager') }}</el-dropdown-item>
                <el-dropdown-item command="altTab">{{ t('remote.viewer.altTab') }}</el-dropdown-item>
                <el-dropdown-item command="printScreen">{{ t('remote.viewer.printScreen') }}</el-dropdown-item>
              </el-dropdown-menu>
            </template>
          </el-dropdown>
          <el-button size="small" :icon="EditPen" data-testid="remote-type" @click="textOpen = !textOpen">{{ t('remote.viewer.typeText') }}</el-button>
        </template>
      </template>
      <el-button v-if="state === 'Active' && !replaced && video" size="small" :icon="Headset" :type="sound && canSound ? 'primary' : 'default'" :disabled="!canSound" :title="soundTitle" :data-audio="audioState" :data-scheduled="audioInfo.scheduled" :data-peak="audioInfo.peak.toFixed(3)" data-testid="remote-sound" @click="toggleSound">{{ soundLabel }}</el-button>
      <el-button v-if="state === 'Active' && !replaced && (!secureDesktop || fullscreen)" size="small" :icon="FullScreen" @click="toggleFullscreen">{{ fullscreen ? t('remote.viewer.exitFullscreen') : t('remote.viewer.fullscreen') }}</el-button>
      <el-button v-if="session && !session.endedAt" size="small" type="danger" :icon="Close" data-testid="remote-end" @click="end">{{ t('remote.viewer.end') }}</el-button>
    </header>

    <div v-if="textOpen && control" class="flex shrink-0 gap-2 px-3 py-2" style="background: #26231f">
      <!-- 锁屏上多半是在输密码：这边屏幕上不显示出来 -->
      <el-input
        ref="textInput" v-model="textValue" :type="maskText ? 'password' : 'text'"
        :placeholder="t(maskText ? 'remote.viewer.typePasswordPlaceholder' : 'remote.viewer.typePlaceholder')" data-testid="remote-text" @keydown.enter="sendText"
      />
      <el-button type="primary" data-testid="remote-text-send" @click="sendText()">{{ t('remote.viewer.send') }}</el-button>
    </div>

    <!-- 自定义画质：改一项马上用上 -->
    <div
      v-if="customOpen && state === 'Active' && !replaced && !secureDesktop && !legacyQuality"
      class="flex shrink-0 flex-wrap items-center gap-x-3 gap-y-2 px-3 py-2 text-xs" style="background: #26231f" data-testid="remote-video-custom-row"
    >
      <div class="flex items-center gap-1.5">
        <span class="text-gray-300">{{ t('remote.viewer.videoRes') }}</span>
        <el-select
          :model-value="resKey(customVideo.maxWidth, customVideo.maxHeight)" size="small" class="!w-28" :teleported="false" data-testid="remote-video-res"
          @update:model-value="(v) => setCustomRes(String(v))"
        >
          <el-option v-for="[w, h] in CUSTOM_RESOLUTIONS" :key="resKey(w, h)" :value="resKey(w, h)" :label="w && h ? `${w}×${h}` : t('remote.viewer.videoResNative')" />
        </el-select>
      </div>
      <div class="flex items-center gap-1.5">
        <span class="text-gray-300">{{ t('remote.viewer.videoFps') }}</span>
        <el-select :model-value="customVideo.fps" size="small" class="!w-20" :teleported="false" data-testid="remote-video-fps" @update:model-value="(v) => setCustom({ fps: Number(v) })">
          <el-option v-for="f in CUSTOM_FPS" :key="f" :value="f" :label="t('remote.viewer.videoFpsOption', { n: f })" />
        </el-select>
      </div>
      <div class="flex items-center gap-1.5">
        <span class="text-gray-300">{{ t('remote.viewer.videoKbps') }}</span>
        <el-select :model-value="customVideo.maxKbps" size="small" class="!w-24" :teleported="false" data-testid="remote-video-kbps" @update:model-value="(v) => setCustom({ maxKbps: Number(v) })">
          <el-option v-for="k in CUSTOM_KBPS" :key="k" :value="k" :label="`${k / 1000} Mbps`" />
        </el-select>
      </div>
      <span class="min-w-[12rem] flex-1 text-gray-400">{{ t('remote.viewer.videoCustomHint') }}</span>
      <el-button size="small" data-testid="remote-video-custom-close" @click="closeCustom">{{ t('remote.viewer.videoCustomClose') }}</el-button>
    </div>

    <!-- 画面 -->
    <div
      ref="stage"
      class="relative min-h-0 flex-1 outline-none"
      tabindex="0"
      data-testid="remote-stage"
      @keydown="onKeyDown"
      @keyup="onKeyUp"
      @focusout="releaseAll"
    >
      <canvas
        v-show="state === 'Active' && !replaced && !secureDesktop"
        ref="canvas"
        class="h-full w-full"
        :style="{ objectFit: 'contain', touchAction: control ? 'none' : 'auto', cursor: cursorCss }"
        :data-local-cursor="cursorMode"
        data-testid="remote-canvas"
        @pointermove="onCanvasPointerMove"
        @pointerleave="remoteCursor.onPointerLeave"
        @pointerdown="onPointerDown"
        @pointerup="onPointerUp"
        @pointercancel="onPointerUp"
        @mouseup="onMouseUp"
        @auxclick.prevent
        @wheel="onWheel"
        @contextmenu.prevent
      />
      <!-- 对方报的指针位置（只看、鼠标不在画面上、或者对方电脑前的人在动鼠标时） -->
      <img
        v-if="cursorOverlay && state === 'Active' && !replaced && !secureDesktop"
        :src="cursorOverlay.url"
        alt=""
        aria-hidden="true"
        draggable="false"
        class="pointer-events-none absolute left-0 top-0 max-w-none select-none"
        :style="{ width: `${cursorOverlay.width}px`, height: `${cursorOverlay.height}px`, transform: `translate(${cursorOverlay.left}px, ${cursorOverlay.top}px)` }"
        data-testid="remote-cursor"
      />

      <div v-if="notFound" class="absolute inset-0 flex flex-col items-center justify-center gap-4 p-6 text-center">
        <div>{{ t('remote.viewer.ended') }}</div>
        <el-button @click="router.push('/devices')">{{ t('remote.viewer.back') }}</el-button>
      </div>
      <div v-else-if="state === 'Pending'" class="absolute inset-0 flex flex-col items-center justify-center gap-3 p-6 text-center" data-testid="remote-pending">
        <div class="text-lg">{{ t('remote.viewer.waiting') }}</div>
        <div class="text-sm text-gray-400">{{ ownerName }} · {{ t('remote.viewer.secondsLeft', { n: secondsLeft }) }}</div>
        <el-button round @click="end">{{ t('common.cancel') }}</el-button>
      </div>
      <div v-else-if="state === 'Ended'" class="absolute inset-0 flex flex-col items-center justify-center gap-4 p-6 text-center" data-testid="remote-ended">
        <div class="text-lg" data-testid="remote-end-reason">{{ endReason }}</div>
        <div class="flex gap-2">
          <el-button round @click="router.push('/devices')">{{ t('remote.viewer.back') }}</el-button>
          <el-button round type="primary" @click="again">{{ t('remote.viewer.again') }}</el-button>
        </div>
      </div>
      <div v-else-if="state === 'Active' && replaced" class="absolute inset-0 flex flex-col items-center justify-center gap-4 p-6 text-center" data-testid="remote-replaced">
        <div class="text-lg">{{ t('remote.viewer.replaced') }}</div>
        <el-button round type="primary" data-testid="remote-take-over" @click="takeOver">{{ t('remote.viewer.takeOver') }}</el-button>
      </div>
      <template v-else-if="state === 'Active'">
        <div v-if="unsupported" class="absolute inset-0 flex items-center justify-center p-6 text-center">{{ t('remote.viewer.unsupported') }}</div>
        <div
          v-else-if="secureDesktop"
          class="absolute inset-0 flex flex-col items-center justify-center gap-2 p-6 text-center"
          role="status"
          data-testid="remote-blocked"
          :data-desktop-kind="pausedDesktop ? desktopKindName(pausedDesktop.kind) : undefined"
          :data-desktop-reason="pausedDesktop ? desktopReasonName(pausedDesktop.reason) : undefined"
        >
          <div class="text-lg">{{ t('remote.viewer.secureDesktop') }}</div>
          <div class="max-w-md text-sm text-gray-300" data-testid="remote-blocked-hint">{{ pausedHint }}</div>
          <el-button v-if="canFast && fast" size="small" data-testid="remote-paused-standard" @click="setFast(false, 'overlay')">{{ t('remote.viewer.lineUseStandard') }}</el-button>
          <div v-if="pausedInUserMode && targetDevice?.agentFeatures?.includes('serviceSwitching')" class="max-w-md text-sm text-gray-300" data-testid="remote-blocked-switching">
            {{ t('remote.viewer.serviceSwitching') }}
          </div>
          <div v-else-if="pausedInUserMode" class="max-w-md text-sm text-gray-300" data-testid="remote-blocked-user-mode">
            {{ t('remote.viewer.userModePaused') }}
            <div v-if="targetDevice?.agentFeatures?.includes('serviceSwitch')" data-testid="remote-blocked-service-switch">
              {{ t('remote.viewer.serviceSwitchHint') }}
            </div>
          </div>
        </div>
        <div v-else-if="blocked" class="absolute inset-x-0 top-0 p-3 text-center text-sm" style="background: rgba(217, 48, 37, 0.85)" data-testid="remote-blocked">
          {{ t('remote.viewer.captureFailed', { msg: blocked.message }) }}
        </div>
        <div
          v-else-if="link !== 'streaming' || !video" class="pointer-events-none absolute inset-0 flex items-center justify-center text-sm text-gray-300"
          :class="{ 'pt-16': showQuiet }" data-testid="remote-link"
        >
          {{ link === 'reconnecting' ? t('remote.viewer.reconnecting') : link === 'waiting-agent' ? t('remote.viewer.waitingAgent') : t('remote.viewer.connecting') }}
        </div>
        <!-- 选的是快速线路，但它还没接上 / 出了问题：这期间没有画面（不拿标准线路的顶上），在这里说明并给出手动切换的入口 -->
        <!-- "对方暂时没响应"的提示条压在顶上：这时把中间的内容往下让，两句话不叠在一起 -->
        <div v-else-if="line === 'connecting'" class="pointer-events-none absolute inset-0 flex flex-col items-center justify-center gap-3 p-6 text-center text-sm"
          :class="{ 'pt-16': showQuiet }" style="background: rgba(0, 0, 0, 0.55)" data-testid="remote-line-wait">
          <div v-if="lineProblem" :data-retrying="lineProblem.retrying" :data-phase="lineProblem.phase" :data-attempt="lineProblem.attempt" data-testid="remote-line-problem">{{ lineProblemText }}</div>
          <div v-else class="text-gray-300">{{ t('remote.viewer.lineConnecting') }}</div>
          <div class="pointer-events-auto flex gap-2">
            <el-button v-if="canRetryFast" round size="small" data-testid="remote-line-retry" @click="retryFast">{{ t('remote.viewer.lineRetry') }}</el-button>
            <el-button round size="small" type="primary" data-testid="remote-line-use-standard" @click="setFast(false, 'overlay')">{{ t('remote.viewer.lineUseStandard') }}</el-button>
          </div>
        </div>
      </template>
      <!-- 对方电脑那边网络断了时中继还挂着（服务器 90 秒后才判断开），画面只是不动：说一声，不挡操作，也不替用户做什么 -->
      <div
        v-if="showQuiet" class="pointer-events-none absolute inset-x-0 top-3 z-10 flex justify-center px-3"
        role="status" :data-seconds="peerQuiet" data-testid="remote-peer-quiet"
      >
        <div class="max-w-xl rounded px-3 py-1.5 text-center text-sm" style="background: rgba(92, 69, 20, 0.92); color: #ffe2a8">
          {{ t('remote.viewer.peerQuiet', { n: peerQuiet }) }}
        </div>
      </div>
      <!-- 快速线路持续实际高丢包或卡顿时克制提示一次：不自动换线、不挡操作，可手动切到标准线路或忽略，恢复后消失 -->
      <div
        v-if="showLineSuggestion" class="pointer-events-none absolute inset-x-0 top-3 z-10 flex justify-center px-3"
        role="status" :data-reason="lineSuggestion" data-testid="remote-line-suggest"
      >
        <div class="pointer-events-auto flex max-w-2xl flex-wrap items-center justify-center gap-2 rounded px-3 py-1.5 text-sm shadow" style="background: rgba(92, 69, 20, 0.94); color: #ffe2a8">
          <span data-testid="remote-line-suggest-text">{{ lineSuggestionText }}</span>
          <el-button round size="small" type="primary" data-testid="remote-line-suggest-standard" @click="setFast(false, 'overlay')">{{ t('remote.viewer.lineUseStandard') }}</el-button>
          <el-button round size="small" text style="color: #ffe2a8" data-testid="remote-line-suggest-dismiss" @click="dismissLineSuggestion">{{ t('remote.viewer.lineSuggestDismiss') }}</el-button>
        </div>
      </div>
    </div>
  </div>
</template>
