/**
 * 本地画指针（被控端 0.8.21 起、这个页面在 ViewerHello 里说了 LocalCursor 时）：对方电脑不再把指针画进画面，
 * 而是发指针的形状（PNG）和位置（Cursor 帧），这边自己画——
 * - 正在控制、鼠标在画面上：画面的 CSS cursor 换成对方现在的指针形状，这边一动指针就跟着动（不用等一个来回）；
 * - 只看、鼠标不在画面上、或者这边的鼠标停了一会儿（对方电脑前的人在动鼠标）：在对方报的位置上叠一张指针的图。
 * 这里是不碰 DOM 的部分（单元测试测的）；接到页面上的在 useRemoteCursor.ts。
 */
import { denormalizePoint, type Box, type CursorPositionFrame, type CursorShapeFrame } from './protocol'

/** 浏览器的 CSS cursor 图最大 128×128（再大整个不认）；太小了看不清，最少缩到原来的一半 */
export const MAX_CURSOR_PX = 128
export const MIN_CURSOR_SCALE = 0.5
/** 这边的鼠标停了这么久，就把对方报的位置也画出来（可能是对方电脑前的人在动） */
export const LOCAL_IDLE_MS = 500
/** 叠的图离这边的鼠标这么近（CSS 像素）就不画了：就是同一个指针，叠上去只会让半透明的阴影变深 */
export const SAME_SPOT_PX = 3

/** 存着的一个形状：PNG 的 data: URL 和它的几何（形状像素） */
export interface CursorShapeEntry { id: number; url: string; width: number; height: number; hotX: number; hotY: number }

/** 对方现在的指针。off：对方不发 Cursor 帧（老版本），或者还没发；video：对方说指针在画面里 */
export type CursorMode = 'off' | 'video' | 'local'
export interface CursorState { mode: CursorMode; position: CursorPositionFrame | null }

export const CURSOR_OFF: CursorState = { mode: 'off', position: null }

/** 收到一帧位置之后的状态 */
export function nextCursorState(position: CursorPositionFrame): CursorState {
  return position.inVideo ? { mode: 'video', position: null } : { mode: 'local', position }
}

export function pngDataUrl(png: Uint8Array): string {
  let binary = ''
  // 分段转：一次展开整个数组，大图时会撑爆调用栈
  for (let i = 0; i < png.length; i += 0x8000) binary += String.fromCharCode(...png.subarray(i, i + 0x8000))
  return `data:image/png;base64,${btoa(binary)}`
}

export function shapeEntry(f: CursorShapeFrame): CursorShapeEntry {
  return { id: f.id, url: pngDataUrl(f.png), width: f.width, height: f.height, hotX: f.hotX, hotY: f.hotY }
}

/** CSS cursor 的值：图 + 热点，后面跟 auto（图用不了时退回系统的指针） */
export function cssCursor(url: string, hotX: number, hotY: number): string {
  return `url("${url}") ${Math.round(hotX)} ${Math.round(hotY)}, auto`
}

/**
 * 形状在页面上画多大：scale 是 1 个画面像素在页面上多少 CSS 像素（形状像素和画面像素一样大）。
 * 最少缩到一半（太小看不清）；cap 给了的话，长边不超过它（CSS cursor 的上限）。热点跟着缩，留在图里
 */
export function fitCursor(shape: Pick<CursorShapeEntry, 'width' | 'height' | 'hotX' | 'hotY'>, scale: number, cap = Infinity):
  { width: number; height: number; hotX: number; hotY: number; scale: number } {
  let s = Math.max(Number.isFinite(scale) && scale > 0 ? scale : 1, MIN_CURSOR_SCALE)
  const longest = Math.max(shape.width, shape.height)
  if (longest * s > cap) s = cap / longest
  const width = Math.max(1, Math.min(cap, Math.round(shape.width * s)))
  const height = Math.max(1, Math.min(cap, Math.round(shape.height * s)))
  return {
    width, height, scale: s,
    hotX: Math.min(width - 1, Math.max(0, Math.round(shape.hotX * s))),
    hotY: Math.min(height - 1, Math.max(0, Math.round(shape.hotY * s))),
  }
}

/** 画布按 object-fit: contain 显示时，1 个画面像素（frameWidth 那一幅）是多少 CSS 像素 */
export function frameScale(box: Box, canvasWidth: number, canvasHeight: number, frameWidth: number): number {
  const p = denormalizePoint(0, 0, box, canvasWidth, canvasHeight)
  if (!p || frameWidth <= 0) return 1
  return (canvasWidth * p.scale) / frameWidth
}

/**
 * 叠在画面上的指针图放在哪（相对 box 所在的坐标系，和 box 同一个原点）、多大。
 * 坐标换算和鼠标输入用的是同一套（{@link denormalizePoint} 是 normalizePoint 反过来）：位置先按 frameWidth × frameHeight 归一，再放到画布显示的区域上
 */
export function overlayPlacement(position: CursorPositionFrame, shape: CursorShapeEntry, box: Box, canvasWidth: number, canvasHeight: number):
  { left: number; top: number; width: number; height: number; hotX: number; hotY: number } | null {
  if (position.frameWidth <= 0 || position.frameHeight <= 0) return null
  const p = denormalizePoint(position.x / position.frameWidth, position.y / position.frameHeight, box, canvasWidth, canvasHeight)
  if (!p) return null
  const fit = fitCursor(shape, (canvasWidth * p.scale) / position.frameWidth)
  return { left: p.x - fit.hotX, top: p.y - fit.hotY, width: fit.width, height: fit.height, hotX: p.x, hotY: p.y }
}

/** 这边要不要把对方报的位置叠出来 */
export function showOverlay(o: {
  /** 正在控制（能发键鼠） */
  controlling: boolean
  /** 这边的鼠标在画面上（画布里、不在黑边上） */
  hovering: boolean
  /** 这边的鼠标停了 LOCAL_IDLE_MS 以上 */
  idle: boolean
  /** 叠的图的热点离这边的鼠标多远（CSS 像素）；不知道时 Infinity */
  distance: number
}): boolean {
  if (!o.controlling || !o.hovering) return true
  // 这边刚动过：指针就是这边的 CSS cursor，不叠（叠的那张一定落后一个来回）
  if (!o.idle) return false
  // 停下来了：对方的指针要是被别人挪走了就叠出来；还在原地就是同一个指针
  return o.distance > SAME_SPOT_PX
}
