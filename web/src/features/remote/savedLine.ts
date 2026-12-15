/**
 * 浏览器按目标电脑（deviceId）记着的远程线路偏好。
 * 远控页面用它决定从哪条线路开始；创建会话时也随请求带给服务器，再转告被控端
 * （让它不用自己先问一次"快速线路能不能用"），入口和页面始终读同一份偏好。
 *
 * 旧版整个浏览器共用的 `remote.transport` 仅保留为只读兜底：某台电脑还没单独存过时沿用它，
 * 手动切换写入时只写按 deviceId 分开存的映射，不再改写旧全局键。
 */
export const LEGACY_LINE_KEY = 'remote.transport'
export const DEVICE_LINES_KEY = 'remote.transport.devices'

export type SavedLine = 'relay' | 'realtime'

function isSavedLine(value: unknown): value is SavedLine {
  return value === 'relay' || value === 'realtime'
}

function normalizeDeviceId(deviceId: string | null | undefined): string {
  return typeof deviceId === 'string' ? deviceId.trim() : ''
}

function readDeviceLines(): Record<string, SavedLine> {
  const result: Record<string, SavedLine> = Object.create(null)
  try {
    const raw = localStorage.getItem(DEVICE_LINES_KEY)
    if (!raw) return result
    const parsed: unknown = JSON.parse(raw)
    if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed)) return result
    for (const [key, value] of Object.entries(parsed)) {
      if (key && isSavedLine(value)) result[key] = value
    }
  } catch {
    // 读不了或内容损坏：回退到旧全局键 / 默认值
  }
  return result
}

function readLegacyLine(): SavedLine {
  try {
    return localStorage.getItem(LEGACY_LINE_KEY) === 'relay' ? 'relay' : 'realtime'
  } catch {
    return 'realtime'
  }
}

export function loadSavedLine(deviceId?: string | null): SavedLine {
  const id = normalizeDeviceId(deviceId)
  if (id) {
    const map = readDeviceLines()
    if (Object.prototype.hasOwnProperty.call(map, id)) return map[id]!
  }
  return readLegacyLine()
}

/** 存不了（隐私模式、配额满或缺少目标设备 ID）就返回 false：这次照用，不改动旧全局键 */
export function saveLine(deviceId: string | null | undefined, line: SavedLine): boolean {
  const id = normalizeDeviceId(deviceId)
  if (!id) return false
  try {
    const map = readDeviceLines()
    map[id] = line
    localStorage.setItem(DEVICE_LINES_KEY, JSON.stringify(map))
    return true
  } catch {
    return false
  }
}
