// 共享屏幕的画质档位：用户手动选，不随网络自动换。单独一个文件：单测把 media.ts / RealtimeSession 换成假的时，这里照用真的。

export type ScreenQuality = 'weak' | 'smooth' | 'clear'
export interface ScreenProfile { width: number; height: number; fps: number; bitrate: number }

/** 下拉框里从省流量到清楚 */
export const SCREEN_QUALITIES: readonly ScreenQuality[] = ['weak', 'smooth', 'clear']
export const DEFAULT_SCREEN_QUALITY: ScreenQuality = 'clear'
export const SCREEN_PROFILES: Record<ScreenQuality, ScreenProfile> = {
  weak: { width: 960, height: 540, fps: 10, bitrate: 500_000 },
  smooth: { width: 1280, height: 720, fps: 15, bitrate: 1_000_000 },
  clear: { width: 1920, height: 1080, fps: 30, bitrate: 2_500_000 },
}

/** 这个浏览器上次选的档位（和远程协助的线路一样，跟着设备走，不分账号） */
const QUALITY_KEY = 'calls.screenQuality'

export function loadScreenQuality(): ScreenQuality {
  try {
    const saved = localStorage.getItem(QUALITY_KEY)
    return SCREEN_QUALITIES.find((q) => q === saved) ?? DEFAULT_SCREEN_QUALITY
  } catch {
    return DEFAULT_SCREEN_QUALITY
  }
}

/** 存不了（隐私模式等）就算了：这次照用，下次回到默认 */
export function saveScreenQuality(quality: ScreenQuality): void {
  try {
    localStorage.setItem(QUALITY_KEY, quality)
  } catch {
    // 忽略
  }
}

/** scaleResolutionDownTo 在 TypeScript 的类型定义里还没有 */
export type ScreenEncoding = RTCRtpEncodingParameters & { scaleResolutionDownTo?: { maxWidth: number; maxHeight: number } }

/**
 * 发送端的限制。只缩小、不放大，比例不变，横屏竖屏都按长边 / 短边算：
 * - scaleResolutionDownTo：新的 Chrome / Edge 认，被共享的窗口中途变大变小也一直不超；
 * - scaleResolutionDownBy：别的浏览器用，按设置时的画面大小算；前一项生效时浏览器自己会忽略它。
 * 不用采集约束限分辨率：浏览器按宽高约束屏幕画面时可能裁掉边。
 */
export function screenEncoding(quality: ScreenQuality, source: { width?: number; height?: number } = {}): ScreenEncoding {
  const p = SCREEN_PROFILES[quality]
  const long = Math.max(source.width ?? 0, source.height ?? 0)
  const short = Math.min(source.width ?? 0, source.height ?? 0)
  return {
    maxBitrate: p.bitrate,
    maxFramerate: p.fps,
    scaleResolutionDownBy: Math.max(1, long / p.width, short / p.height),
    scaleResolutionDownTo: { maxWidth: p.width, maxHeight: p.height },
  }
}
