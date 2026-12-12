import { ref } from 'vue'
import { isPageBusy } from './busy'

// 和 Service Worker 注册（update.ts，依赖插件的虚拟模块）分开放：这里的判断要能单独测

/** 新版本已下载、等待切换（或已被别的窗口切换，本页还在跑旧代码） */
export const needRefresh = ref(false)

let updateSW: ((reloadPage?: boolean) => Promise<void>) | null = null
/** 本窗口是否就是点了"立即更新"的那个 */
let applying = false

export function setUpdateSW(fn: ((reloadPage?: boolean) => Promise<void>) | null): void {
  updateSW = fn
}

/** 新 SW 接管了：点更新的窗口自己刷新（见 applyUpdate）；其它窗口只亮出提示，等用户自己点 */
export function onActivatedElsewhere(): void {
  if (!applying) needRefresh.value = true
}

/** 整页刷新的出口（测试里替换：jsdom 的 location 方法改不了） */
export const pageNavigation = {
  reload: (): void => window.location.reload(),
  assign: (url: string): void => window.location.assign(url),
}

function reloadPage(url?: string): void {
  if (url) pageNavigation.assign(url)
  else pageNavigation.reload()
}

/**
 * 切到新版本并刷新页面。刷新由本页自己做：插件只在"页面加载时已有 SW 控制"的情况下才刷新，
 * 首次访问后一直开着的页面、iOS 主屏 App 首次启动后的会话，点了更新都不会刷新，旧代码继续跑、懒加载分片却已被删。
 * 正在通话、远程协助、录音、上传时不刷新（提示条这时本该藏着，这里再挡一次：点下去和来电可能只差一瞬），
 * 保留"有新版本"，等忙完再说。返回是否真的开始刷新。
 */
export async function applyUpdate(url?: string): Promise<boolean> {
  if (isPageBusy()) {
    needRefresh.value = true
    return false
  }
  needRefresh.value = false
  applying = true
  const reg = await navigator.serviceWorker?.getRegistration()
  if (!reg?.waiting) {
    // 别的窗口已经切过去了（或者根本没有 SW）：本页还是旧代码，刷新即可
    reloadPage(url)
    return true
  }
  let reloading = false
  navigator.serviceWorker.addEventListener('controllerchange', () => {
    if (reloading) return
    // 等新 SW 接管的这一小会儿里接起了电话：不刷了，本页继续跑旧代码，提示留着
    if (isPageBusy()) {
      applying = false
      needRefresh.value = true
      return
    }
    reloading = true
    reloadPage(url)
  })
  await updateSW?.(true)
  return true
}
