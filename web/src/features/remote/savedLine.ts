/**
 * 浏览器记着的远程线路偏好（整个浏览器一个值，不分被控电脑）。远控页面用它决定从哪条线路开始；
 * 创建会话时也随请求带给服务器，再转告被控端（让它不用自己先问一次"快速线路能不能用"）。
 *
 * 只有明确存了 'relay' 才算标准线路，其余（没存过、读不了 localStorage）都从快速线路开始。
 */
const LINE_KEY = 'remote.transport'

export type SavedLine = 'relay' | 'realtime'

export function loadSavedLine(): SavedLine {
  try {
    return localStorage.getItem(LINE_KEY) === 'relay' ? 'relay' : 'realtime'
  } catch {
    return 'realtime'
  }
}

/** 存不了（隐私模式等）就算了：这次照用，下次回到默认 */
export function saveLine(line: SavedLine): void {
  try {
    localStorage.setItem(LINE_KEY, line)
  } catch {
    // 忽略
  }
}
