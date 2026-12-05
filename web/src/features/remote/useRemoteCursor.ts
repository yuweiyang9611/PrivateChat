import { computed, onBeforeUnmount, ref, shallowRef, watch, type Ref } from 'vue'
import { Features, normalizePoint, type CursorFrame } from './protocol'
import {
  CURSOR_OFF, cssCursor, fitCursor, frameScale, LOCAL_IDLE_MS, MAX_CURSOR_PX, nextCursorState, overlayPlacement, shapeEntry, showOverlay,
  type CursorMode, type CursorShapeEntry, type CursorState,
} from './remoteCursor'

interface RemoteCursorOptions {
  canvas: Readonly<Ref<HTMLCanvasElement | undefined>>
  /** 画布外面那一层（position: relative）：叠的指针图按它定位 */
  stage: Readonly<Ref<HTMLDivElement | undefined>>
  /** 正在控制（能发键鼠） */
  controlling: Readonly<Ref<boolean>>
  /** 对方的功能位（VideoConfig）：带着 LocalCursor 才用 */
  features: Readonly<Ref<number>>
}

/** 存多少个形状、多少张缩好的图（超了扔最早的） */
const MAX_SHAPES = 128
const MAX_SCALED = 64

/**
 * 本地画指针接到页面上（规则见 remoteCursor.ts）：
 * - cursorCss：画布的 CSS cursor。正在控制、鼠标在画面里时是对方现在的指针形状（按画面显示的大小缩放，最大 128 像素）；
 *   对方指针藏着时（有的程序打字时会藏）用普通箭头，不跟着藏：弱网上一挪鼠标要等一个往返对方才重新显示，这期间这边连指针都看不到；
 * - overlay：叠在画面上的指针图（只看、鼠标不在画面上、这边的鼠标停了而对方的指针被挪走了）。
 */
export function useRemoteCursor({ canvas, stage, controlling, features }: RemoteCursorOptions) {
  const state = shallowRef<CursorState>(CURSOR_OFF)
  const shapes = new Map<number, CursorShapeEntry>()
  const shapesVersion = ref(0)
  /** 画布在页面上的大小变了（窗口缩放、全屏） */
  const layoutVersion = ref(0)
  /** 这边的鼠标在画面里（画布上、不在黑边上） */
  const hovering = ref(false)
  /** 这边的鼠标停了 LOCAL_IDLE_MS 以上 */
  const idle = ref(true)
  /** 这边的鼠标最后在页面上的哪儿 */
  const localPoint = shallowRef<{ x: number; y: number } | null>(null)
  let idleTimer: number | undefined
  const scaled = new Map<string, string>()
  const scaling = new Set<string>()
  const scaledVersion = ref(0)

  const enabled = computed(() => (features.value & Features.LocalCursor) !== 0)
  const mode = computed<CursorMode>(() => (enabled.value ? state.value.mode : 'off'))
  const position = computed(() => (mode.value === 'local' ? state.value.position : null))
  const shape = computed(() => {
    void shapesVersion.value
    const p = position.value
    return p ? shapes.get(p.id) ?? null : null
  })

  function geometry() {
    const c = canvas.value
    const s = stage.value
    if (!c || !s) return null
    const r = c.getBoundingClientRect()
    const base = s.getBoundingClientRect()
    return { box: { left: r.left - base.left, top: r.top - base.top, width: r.width, height: r.height }, base, width: c.width, height: c.height }
  }

  const cursorCss = computed<string | undefined>(() => {
    const p = position.value
    if (!p || !controlling.value || !hovering.value) return undefined
    if (!p.visible) return 'default'
    const entry = shape.value
    if (!entry) return undefined
    void layoutVersion.value
    void scaledVersion.value
    const g = geometry()
    const fit = fitCursor(entry, g ? frameScale(g.box, g.width, g.height, p.frameWidth) : 1, MAX_CURSOR_PX)
    if (fit.width === entry.width && fit.height === entry.height) return cssCursor(entry.url, entry.hotX, entry.hotY)
    const key = `${entry.id}@${fit.width}x${fit.height}`
    const url = scaled.get(key)
    if (url) return cssCursor(url, fit.hotX, fit.hotY)
    void scale(entry, fit.width, fit.height, key)
    // 缩好之前先用原图（比 128 大的浏览器不认，退回系统指针）
    return cssCursor(entry.url, entry.hotX, entry.hotY)
  })

  const overlay = computed(() => {
    const p = position.value
    if (!p?.visible) return null
    // 这边刚动过：指针就是这边的 CSS cursor（先判断这个：鼠标一直在动时不用每次都量位置）
    if (controlling.value && hovering.value && !idle.value) return null
    const entry = shape.value
    if (!entry) return null
    void layoutVersion.value
    const g = geometry()
    if (!g) return null
    const place = overlayPlacement(p, entry, g.box, g.width, g.height)
    if (!place) return null
    const local = localPoint.value
    const distance = local ? Math.hypot(local.x - g.base.left - place.hotX, local.y - g.base.top - place.hotY) : Infinity
    if (!showOverlay({ controlling: controlling.value, hovering: hovering.value, idle: idle.value, distance })) return null
    return { url: entry.url, left: place.left, top: place.top, width: place.width, height: place.height }
  })

  /** CSS cursor 用的图按画面显示的大小缩好（浏览器把 CSS cursor 的图按原始像素画，不会帮着缩放） */
  async function scale(entry: CursorShapeEntry, width: number, height: number, key: string): Promise<void> {
    if (scaling.has(key)) return
    scaling.add(key)
    try {
      const img = new Image()
      img.src = entry.url
      await img.decode()
      const surface = document.createElement('canvas')
      surface.width = width
      surface.height = height
      const ctx = surface.getContext('2d')
      if (!ctx) return
      ctx.imageSmoothingEnabled = true
      ctx.imageSmoothingQuality = 'high'
      ctx.drawImage(img, 0, 0, width, height)
      if (scaled.size >= MAX_SCALED) scaled.delete(scaled.keys().next().value!)
      scaled.set(key, surface.toDataURL('image/png'))
      scaledVersion.value++
    } catch {
      // 缩不了就一直用原图
    } finally {
      scaling.delete(key)
    }
  }

  /** RemoteClient 交过来的一帧；null = 对端换了连接，之前的都作废 */
  function onFrame(f: CursorFrame | null): void {
    if (!f) {
      reset()
      return
    }
    if (f.type === 'cursorShape') {
      if (!shapes.has(f.id) && shapes.size >= MAX_SHAPES) shapes.delete(shapes.keys().next().value!)
      shapes.set(f.id, shapeEntry(f))
      shapesVersion.value++
      return
    }
    state.value = nextCursorState(f)
  }

  function reset(): void {
    state.value = CURSOR_OFF
    shapes.clear()
    scaled.clear()
    shapesVersion.value++
  }

  function onPointerMove(e: PointerEvent): void {
    const c = canvas.value
    hovering.value = !!c && normalizePoint(e.clientX, e.clientY, c.getBoundingClientRect(), c.width, c.height) !== null
    localPoint.value = { x: e.clientX, y: e.clientY }
    idle.value = false
    window.clearTimeout(idleTimer)
    idleTimer = window.setTimeout(() => (idle.value = true), LOCAL_IDLE_MS)
  }

  function onPointerLeave(): void {
    hovering.value = false
    localPoint.value = null
  }

  watch(canvas, (c, _, onCleanup) => {
    if (!c || typeof ResizeObserver === 'undefined') return
    const observer = new ResizeObserver(() => layoutVersion.value++)
    observer.observe(c)
    onCleanup(() => observer.disconnect())
  }, { immediate: true })

  onBeforeUnmount(() => window.clearTimeout(idleTimer))

  return { mode, cursorCss, overlay, onFrame, reset, onPointerMove, onPointerLeave }
}
