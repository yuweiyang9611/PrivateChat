import { registerSW } from 'virtual:pwa-register'
import { needRefresh, onActivatedElsewhere, setUpdateSW } from './updateFlow'

export { applyUpdate, needRefresh } from './updateFlow'

const CHECK_INTERVAL_MS = 60 * 60 * 1000
const MIN_CHECK_GAP_MS = 10 * 60 * 1000

/**
 * 注册 Service Worker（prompt 模式）：新版本下载完不自动接管，避免用户正在录音、上传时被整页刷新；
 * 底部提示"有新版本"，点了才切换。每小时、以及从后台切回前台时检查一次更新。
 */
export function initPwa(): void {
  if (typeof window === 'undefined' || !('serviceWorker' in navigator)) return
  setUpdateSW(registerSW({
    immediate: true,
    onNeedRefresh() {
      needRefresh.value = true
    },
    // 新 SW 接管了：插件默认会把所有窗口都强制刷新（另一个窗口可能正在录音 / 上传）
    onNeedReload: onActivatedElsewhere,
    onRegisteredSW(_url, reg) {
      if (!reg) return
      let lastCheck = Date.now()
      const check = (): void => {
        if (!navigator.onLine || document.visibilityState !== 'visible') return
        if (Date.now() - lastCheck < MIN_CHECK_GAP_MS) return
        lastCheck = Date.now()
        reg.update().catch(() => {
          // 离线或服务器不可达，下次再查
        })
      }
      window.setInterval(() => {
        lastCheck = 0
        check()
      }, CHECK_INTERVAL_MS)
      document.addEventListener('visibilitychange', check)
    },
  }))
}
