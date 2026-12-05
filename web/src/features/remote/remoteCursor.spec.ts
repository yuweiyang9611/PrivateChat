import { describe, expect, it } from 'vitest'
import { normalizePoint, type CursorPositionFrame } from './protocol'
import {
  CURSOR_OFF, cssCursor, fitCursor, frameScale, MAX_CURSOR_PX, nextCursorState, overlayPlacement, pngDataUrl, shapeEntry, showOverlay,
} from './remoteCursor'

const position = (p: Partial<CursorPositionFrame> = {}): CursorPositionFrame => ({
  type: 'cursorPosition', id: 7, x: 960, y: 540, frameWidth: 1920, frameHeight: 1080, visible: true, inVideo: false, ...p,
})

describe('本地画指针', () => {
  it('位置帧决定状态：画在画面里就不自己画', () => {
    expect(CURSOR_OFF.mode).toBe('off')
    expect(nextCursorState(position())).toEqual({ mode: 'local', position: position() })
    expect(nextCursorState(position({ visible: false }))).toEqual({ mode: 'local', position: position({ visible: false }) })
    expect(nextCursorState(position({ inVideo: true, id: 0 }))).toEqual({ mode: 'video', position: null })
  })

  it('PNG 转成 data: URL，形状按帧里的几何存', () => {
    const png = new Uint8Array([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a])
    expect(pngDataUrl(png)).toBe('data:image/png;base64,iVBORw0KGgo=')
    // 很大的图分段转，不撑爆调用栈
    const big = new Uint8Array(200_000).fill(65)
    expect(pngDataUrl(big)).toBe(`data:image/png;base64,${btoa('A'.repeat(200_000))}`)
    expect(shapeEntry({ type: 'cursorShape', id: 3, hotX: 1, hotY: 2, width: 12, height: 19, png }))
      .toEqual({ id: 3, url: 'data:image/png;base64,iVBORw0KGgo=', width: 12, height: 19, hotX: 1, hotY: 2 })
  })

  it('CSS cursor：图、热点（取整），用不了时退回系统指针', () => {
    expect(cssCursor('data:image/png;base64,AAAA', 3.4, 7.6)).toBe('url("data:image/png;base64,AAAA") 3 8, auto')
  })

  it('按画面显示的大小缩放：最少一半，CSS cursor 最大 128，热点跟着缩、留在图里', () => {
    const arrow = { width: 32, height: 32, hotX: 0, hotY: 0 }
    expect(fitCursor(arrow, 1)).toEqual({ width: 32, height: 32, hotX: 0, hotY: 0, scale: 1 })
    expect(fitCursor({ ...arrow, hotX: 16, hotY: 31 }, 0.75)).toEqual({ width: 24, height: 24, hotX: 12, hotY: 23, scale: 0.75 })
    expect(fitCursor(arrow, 0.2).width).toBe(16) // 太小看不清：最少一半
    expect(fitCursor(arrow, 2)).toMatchObject({ width: 64, height: 64 })
    const huge = fitCursor({ width: 96, height: 48, hotX: 95, hotY: 47 }, 2, MAX_CURSOR_PX)
    expect(huge).toEqual({ width: 128, height: 64, hotX: 127, hotY: 63, scale: 128 / 96 })
    // 叠的图不受 128 的限制
    expect(fitCursor({ width: 96, height: 48, hotX: 0, hotY: 0 }, 2).width).toBe(192)
    expect(fitCursor(arrow, Number.NaN).scale).toBe(1)
  })

  it('1 个画面像素在页面上多大：按 object-fit: contain 算', () => {
    // 1000×500 的框里显示 1920×1080 的画布：一个画布像素 = 500 / 1080 个 CSS 像素
    const box = { left: 0, top: 0, width: 1000, height: 500 }
    expect(frameScale(box, 1920, 1080, 1920)).toBeCloseTo(500 / 1080, 6)
    // 位置帧说的画面比画布小（快速线路上画布跟着收到的画面走）：按画面算
    expect(frameScale(box, 1920, 1080, 960)).toBeCloseTo(1000 / 1080, 6)
    expect(frameScale({ ...box, width: 0 }, 1920, 1080, 1920)).toBe(1)
  })

  it('叠的图放在对方报的位置上：换算和鼠标输入是同一套', () => {
    const box = { left: 10, top: 40, width: 1000, height: 500 }
    const shape = { id: 7, url: 'x', width: 32, height: 32, hotX: 4, hotY: 2 }
    const place = overlayPlacement(position({ x: 480, y: 270 }), shape, box, 1920, 1080)!
    // 热点在页面上的位置换回画面坐标，就是对方报的 (480, 270) / (1920, 1080)
    const back = normalizePoint(place.hotX, place.hotY, box, 1920, 1080)!
    expect(back.x).toBeCloseTo(0.25, 6)
    expect(back.y).toBeCloseTo(0.25, 6)
    // 指针缩到一半（最少一半），图的左上角 = 热点 - 缩过的热点偏移
    expect(place.width).toBe(16)
    expect(place.left).toBeCloseTo(place.hotX - 2, 6)
    expect(place.top).toBeCloseTo(place.hotY - 1, 6)
    expect(overlayPlacement(position({ frameWidth: 0 }), shape, box, 1920, 1080)).toBeNull()
  })

  it('什么时候叠出对方报的位置', () => {
    // 只看、鼠标不在画面上：叠
    expect(showOverlay({ controlling: false, hovering: true, idle: false, distance: 0 })).toBe(true)
    expect(showOverlay({ controlling: true, hovering: false, idle: false, distance: 0 })).toBe(true)
    // 正在控制、这边刚动过：指针就是 CSS cursor，不叠
    expect(showOverlay({ controlling: true, hovering: true, idle: false, distance: 500 })).toBe(false)
    // 停下来了：对方的指针还在这边的鼠标那儿就不叠（同一个），被挪走了就叠
    expect(showOverlay({ controlling: true, hovering: true, idle: true, distance: 2 })).toBe(false)
    expect(showOverlay({ controlling: true, hovering: true, idle: true, distance: 40 })).toBe(true)
    expect(showOverlay({ controlling: true, hovering: true, idle: true, distance: Infinity })).toBe(true)
  })
})
