import { onMounted, onScopeDispose } from 'vue'
import { telemetryApi } from './telemetryApi'
import { requestTimeInDocument } from './viewerStartup'
import { ViewerTelemetry, viewerEnvironment } from './viewerTelemetry'
import { measureKeyExchange } from './keyExchange'

const TELEMETRY_EVERY_MS = 60_000
const TELEMETRY_SAVED_KEY = 'remote.telemetry.'

interface TelemetrySession {
  sessionId: string
  data: ViewerTelemetry
  off: boolean
  sentRevision: number
  sentSeconds: number
}

// 只留当前文档最近一次拆掉的控制页。复用同一份累计，不把组件重建算成刷新，禁用存储时也能接上。
let detached: TelemetrySession | null = null

function clearSaved(id: string): void {
  try {
    sessionStorage.removeItem(TELEMETRY_SAVED_KEY + id)
  } catch {
    // 浏览器禁用了存储
  }
}

interface ViewerTelemetryOptions {
  isReplaced(): boolean
  isEnded(): boolean
}

/**
 * 这次远程里控制端这边的遥测（看到的帧率、卡住几次……，docs/DESIGN.md"远程协助遥测"）：跨重连、接手留着，
 * 每 60 秒报一次，结束、离开页面时报最后那份（final），关页面、刷新时会话还在就再报一份中途的。
 * 中途汇总同时存到 sessionStorage，刷新（包括没收到 pagehide 的情况）回来接着记。
 * 被别的窗口 / 设备接手了就不再报（那边报它自己看到的）。服务器明确不收（老版本、过了时间）就这次远程不再报。
 */
export function useViewerTelemetry({ isReplaced, isEnded }: ViewerTelemetryOptions) {
  let telemetry: TelemetrySession | null = null
  let timer: number | undefined

  function telemetryFor(id: string): ViewerTelemetry {
    if (telemetry?.sessionId === id) return telemetry.data
    finishSession()
    const requestedAt = requestTimeInDocument(window.history.state, id, performance.timeOrigin)
    if (detached?.sessionId === id) {
      telemetry = detached
    } else {
      let data: ViewerTelemetry | null = null
      try {
        const saved = sessionStorage.getItem(TELEMETRY_SAVED_KEY + id)
        if (saved) data = ViewerTelemetry.restore(JSON.parse(saved))
      } catch {
        // 无痕窗口等存不了、存的东西坏了：从头记
      }
      if (!data) {
        data = new ViewerTelemetry()
        data.startup.requested(requestedAt)
      }
      telemetry = { sessionId: id, data, off: false, sentRevision: -1, sentSeconds: -1 }
    }
    detached = null
    clearSaved(id)
    // 这个浏览器到服务器用的密钥交换：量一次就行，第一份报告（60 秒后）之前早量完了
    void measureKeyExchange()
    // 浏览器报的网络情况（只有 Chromium 系有 navigator.connection）
    telemetry.data.networkInfo(connection())
    return telemetry.data
  }

  /**
   * 报一份汇总。final：结束、离开、换成下一次远程时由 finishSession 报一次，随后释放这份遥测。
   * beacon：用 sendBeacon（最后那份、关页面 / 刷新时那份），页面没了也送得出去；关页面时那份没有新东西也报（时长还在涨）。
   * 别的中途那份没有新东西就不报
   */
  function reportTelemetry(final: boolean, beacon = final): void {
    const tel = telemetry
    if (isReplaced() || !tel || !tel.data.started) return
    const now = performance.now()
    if (!final) {
      try {
        sessionStorage.setItem(TELEMETRY_SAVED_KEY + tel.sessionId, JSON.stringify(tel.data.save(now)))
      } catch {
        // 禁用存储或配额用尽不影响上报
      }
    }
    if (tel.off) return
    // 画面静止或页面在后台时，时长会增长，revision 却可能不变。
    const body = tel.data.snapshot(now, viewerEnvironment(), final)
    if (!beacon && !final && tel.data.revision === tel.sentRevision && body.seconds === tel.sentSeconds) return
    tel.sentRevision = tel.data.revision
    tel.sentSeconds = body.seconds
    void telemetryApi.viewer(tel.sessionId, body, beacon).then((ok) => {
      if (!ok) tel.off = true
    })
  }

  /** 刷新、关标签页时，会话还在就只报中途汇总。 */
  function onPageHide(): void {
    if (isEnded()) finishSession()
    else reportTelemetry(false, true)
  }

  function finishSession(): void {
    reportTelemetry(true)
    if (telemetry) clearSaved(telemetry.sessionId)
    telemetry = null
  }

  /** 网络变了 / 断网了：记到正在进行的这次远程上 */
  const onNetworkChange = () => { if (!isReplaced()) telemetry?.data.networkEvent('change') }
  const onOffline = () => { if (!isReplaced()) telemetry?.data.networkEvent('offline') }

  onMounted(() => {
    window.addEventListener('offline', onOffline)
    connection()?.addEventListener?.('change', onNetworkChange)
    window.addEventListener('pagehide', onPageHide)
    timer = window.setInterval(() => reportTelemetry(false), TELEMETRY_EVERY_MS)
  })

  // 组件的 beforeUnmount 先关客户端，让它把最后一段播放时长也记进去。
  onScopeDispose(() => {
    window.clearInterval(timer)
    window.removeEventListener('pagehide', onPageHide)
    window.removeEventListener('offline', onOffline)
    connection()?.removeEventListener?.('change', onNetworkChange)
    if (telemetry && !isEnded()) {
      // 组件重建不是会话结束。真正切页时路由守卫已经发起结束，走下面的 finishSession。
      reportTelemetry(false, true)
      detached = telemetry
      telemetry = null
    } else finishSession()
  })

  return { telemetryFor, reportTelemetry, finishSession }
}

interface NetworkInformationLike extends EventTarget {
  effectiveType?: string
  downlink?: number
  rtt?: number
}

/** navigator.connection（Chromium 系才有；Firefox、Safari 没有就是 undefined） */
function connection(): NetworkInformationLike | undefined {
  return (navigator as Navigator & { connection?: NetworkInformationLike }).connection
}
