import { effectScope, watch, type EffectScope } from 'vue'
import type { Router } from 'vue-router'
import { ElMessage } from 'element-plus'
import { i18n } from '@/i18n'
import { isPageBusy, usePageBusy } from './busy'
import { applyUpdate, needRefresh } from './updateFlow'
import { reportClientEvent } from '@/telemetry/clientEvents'

/** 上次因为分片打不开而自动刷新的时间（sessionStorage，只管本标签页） */
export const STALE_RELOAD_KEY = 'pc.staleChunkReloadAt'
/** 这么久之内刚自动刷新过还是打不开：不是旧页面的问题（服务器缺文件、Access 会话过期之类），别再刷，交给用户点 */
export const STALE_RELOAD_COOLDOWN_MS = 2 * 60 * 1000
/** 忙完之后稍等再刷：挂断时 leave 请求在 current 清空之后才发出，立刻刷新会把它掐掉 */
export const AFTER_BUSY_DELAY_MS = 3000

/** 各浏览器动态 import 失败时的报错 */
const CHUNK_ERROR = /Failed to fetch dynamically imported module|error loading dynamically imported module|Importing a module script failed|Unable to preload CSS|Loading (CSS )?chunk .* failed/i

export function isChunkLoadError(err: unknown): boolean {
  const message = err instanceof Error ? err.message : typeof err === 'string' ? err : ''
  return CHUNK_ERROR.test(message)
}

let reloading = false
let waitScope: EffectScope | null = null
let waitTimer: ReturnType<typeof setTimeout> | undefined

function recentlyReloaded(): boolean {
  try {
    return Date.now() - Number(sessionStorage.getItem(STALE_RELOAD_KEY) ?? 0) < STALE_RELOAD_COOLDOWN_MS
  } catch {
    // 隐私模式下 sessionStorage 不可用：记不住，就当刚刷过，宁可让用户自己点也不能来回刷
    return true
  }
}

function reloadOnce(url?: string): void {
  if (reloading) return
  if (recentlyReloaded()) {
    // 刷过一次还是不行：亮出更新提示，让用户自己决定（点了会先切换到等待中的新版本）
    needRefresh.value = true
    reportClientEvent('pwa', 'stale-cooldown')
    return
  }
  reloading = true
  reportClientEvent('pwa', 'stale-reload')
  try {
    sessionStorage.setItem(STALE_RELOAD_KEY, String(Date.now()))
  } catch {
    // 上面已经判过不可用的情况
  }
  // 走 applyUpdate：有等待中的新 SW 时先让它接管再刷，否则刷新拿到的还是旧的应用壳
  void applyUpdate(url, 'stale-chunk').then((started) => {
    if (!started) reloading = false
  })
}

/** 忙完了再刷新一次；等的过程中只挂一个监听 */
function reloadWhenIdle(): void {
  if (waitScope) return
  const scope = effectScope(true)
  waitScope = scope
  scope.run(() => {
    const busy = usePageBusy()
    watch(busy, (b) => {
      clearTimeout(waitTimer)
      if (b) return
      waitTimer = setTimeout(() => {
        if (isPageBusy()) return
        stopWaiting()
        reloadOnce()
      }, AFTER_BUSY_DELAY_MS)
    }, { immediate: true })
  })
}

function stopWaiting(): void {
  clearTimeout(waitTimer)
  waitScope?.stop()
  waitScope = null
}

/**
 * 旧页面打不开新分片：别的窗口已经切到新版本、旧缓存被清掉，或者服务器已经换成新版本，这个还开着的页面再进懒加载页面就会失败。
 * 不忙就整页刷新一次（带上要去的地址）；正忙就不打断，提示一句，忙完自动刷新。
 */
export function handleStaleChunk(url?: string): void {
  if (reloading) return
  if (!isPageBusy()) {
    reloadOnce(url)
    return
  }
  needRefresh.value = true
  reportClientEvent('pwa', 'stale-busy')
  ElMessage({ message: i18n.global.t('session.updateAfterBusy'), type: 'info', duration: 6000, grouping: true, showClose: true })
  reloadWhenIdle()
}

/** 挂在应用启动处：动态 import 失败的两个出口 */
export function installStaleChunkHandlers(router: Router): void {
  // Vite 的预加载包装：分片或它的依赖加载失败时发出。不拦默认行为，错误照常抛给路由，
  // 路由那边能带上要去的地址；这里延后一拍，让路由先处理，非路由的懒加载（异步组件）由这里兜底
  window.addEventListener('vite:preloadError', () => {
    setTimeout(() => handleStaleChunk(), 0)
  })
  router.onError((err, to) => {
    if (isChunkLoadError(err)) handleStaleChunk(to.fullPath)
  })
}

/** 测试用：清掉模块里的状态 */
export function resetStaleChunkForTest(): void {
  reloading = false
  stopWaiting()
}
