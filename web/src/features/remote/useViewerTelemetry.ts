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
  sentFinal: boolean
}

interface ViewerTelemetryOptions {
  isReplaced(): boolean
  isEnded(): boolean
}

/**
 * 这次远程里控制端这边的遥测（看到的帧率、卡住几次……，docs/DESIGN.md"远程协助遥测"）：跨重连、接手留着，
 * 每 60 秒报一次，结束、离开页面时报最后那份（final），关页面、刷新时会话还在就再报一份中途的（服务器按会话覆盖）。
 * 刷新页面接着同一次远程时，关页面前存到 sessionStorage 里、回来接着记。
 * 被别的窗口 / 设备接手了就不再报（那边报它自己看到的）。服务器明确不收（老版本、过了时间）就这次远程不再报。
 */
export function useViewerTelemetry({ isReplaced, isEnded }: ViewerTelemetryOptions) {
  let telemetry: TelemetrySession | null = null
  let timer: number | undefined

  function telemetryFor(id: string): ViewerTelemetry {
    if (telemetry?.sessionId === id) return telemetry.data
    reportTelemetry(true)
    let data: ViewerTelemetry | null = null
    try {
      const saved = sessionStorage.getItem(TELEMETRY_SAVED_KEY + id)
      sessionStorage.removeItem(TELEMETRY_SAVED_KEY + id)
      if (saved) data = ViewerTelemetry.restore(JSON.parse(saved))
    } catch {
      // 无痕窗口等存不了、存的东西坏了：从头记
    }
    // 这个浏览器到服务器用的密钥交换：量一次就行，第一份报告（60 秒后）之前早量完了
    void measureKeyExchange()
    // 浏览器报的网络情况（只有 Chromium 系有 navigator.connection）
    const networkNow = connection()
    telemetry = { sessionId: id, data: data ?? new ViewerTelemetry(), off: false, sentRevision: -1, sentFinal: false }
    telemetry.data.startup.requested(requestTimeInDocument(window.history.state, id, performance.timeOrigin))
    telemetry.data.networkInfo(networkNow)
    return telemetry.data
  }

  /**
   * 报一份汇总。final：这次远程在这边结束了（结束、离开、换成下一次远程）的最后那份，已经报过、之后也没变就不再报。
   * beacon：用 sendBeacon（最后那份、关页面 / 刷新时那份），页面没了也送得出去；关页面时那份没有新东西也报（时长还在涨）。
   * 别的中途那份没有新东西就不报
   */
  function reportTelemetry(final: boolean, beacon = final): void {
    const tel = telemetry
    if (isReplaced() || !tel || tel.off || !tel.data.started) return
    if (tel.data.revision === tel.sentRevision && (final ? tel.sentFinal : !beacon)) return
    tel.sentRevision = tel.data.revision
    tel.sentFinal = final
    const body = tel.data.snapshot(performance.now(), viewerEnvironment(), final)
    void telemetryApi.viewer(tel.sessionId, body, beacon).then((ok) => {
      if (!ok) tel.off = true
    })
  }

  /**
   * 关页面（或刷新）：会话还没结束的话只报一份中途的（刷新回来接着记，最后那份等结束时再报），再存下来；已经结束了才报最后那份。
   * 会话还在时不报 final：服务器收到 final 以后不再收秒数没它多的中途那份（刷新回来没读到存的数、从头记的话就全丢了）
   */
  function onPageHide(): void {
    if (isReplaced()) return
    const ended = isEnded()
    reportTelemetry(ended, true)
    const tel = telemetry
    if (!tel || ended) return
    try {
      sessionStorage.setItem(TELEMETRY_SAVED_KEY + tel.sessionId, JSON.stringify(tel.data.save(performance.now())))
    } catch {
      // 存不了：刷新回来从头记
    }
  }

  function finishSession(): void {
    reportTelemetry(true)
    telemetry = null
  }

  /** 网络变了 / 断网了：记到正在进行的这次远程上 */
  const onNetworkChange = () => telemetry?.data.networkEvent('change')
  const onOffline = () => telemetry?.data.networkEvent('offline')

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
    finishSession()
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
