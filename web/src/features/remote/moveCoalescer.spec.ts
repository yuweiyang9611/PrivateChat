import { beforeEach, describe, expect, it } from 'vitest'
import { MoveCoalescer, type MoveScheduler, type Point } from './moveCoalescer'

/** 手动推进的"下一帧"：run() 跑一次排着的回调 */
class Frames implements MoveScheduler {
  time = 0
  private next = 1
  private queued = new Map<number, () => void>()
  request(cb: () => void): number {
    const handle = this.next++
    this.queued.set(handle, cb)
    return handle
  }
  cancel(handle: number): void {
    this.queued.delete(handle)
  }
  now(): number {
    return this.time
  }
  get pending(): number {
    return this.queued.size
  }
  /** 过 ms 毫秒后跑这一帧 */
  run(ms: number): void {
    this.time += ms
    const callbacks = [...this.queued.values()]
    this.queued.clear()
    for (const cb of callbacks) cb()
  }
}

describe('鼠标移动合并着发', () => {
  let frames: Frames
  let sent: Point[]
  let moves: MoveCoalescer
  beforeEach(() => {
    frames = new Frames()
    sent = []
    moves = new MoveCoalescer((p) => sent.push(p), frames, 16)
  })

  it('一帧里动了好几下只发最后一个', () => {
    moves.push({ x: 0.1, y: 0.1 })
    moves.push({ x: 0.2, y: 0.2 })
    moves.push({ x: 0.3, y: 0.3 })
    expect(sent).toEqual([])
    expect(frames.pending).toBe(1)
    frames.run(16)
    expect(sent).toEqual([{ x: 0.3, y: 0.3 }])
    frames.run(16)
    expect(sent).toHaveLength(1) // 没新的就不发
  })

  it('高刷屏上一帧不到 16 ms：等到够了再发，中间的只留最新的', () => {
    moves.push({ x: 0.1, y: 0.1 })
    frames.run(7)
    expect(sent).toEqual([{ x: 0.1, y: 0.1 }])
    moves.push({ x: 0.2, y: 0.2 })
    frames.run(7)
    expect(sent).toHaveLength(1)
    moves.push({ x: 0.25, y: 0.25 })
    frames.run(7)
    expect(sent).toHaveLength(1)
    frames.run(7) // 离上一个已经 21 ms
    expect(sent).toEqual([{ x: 0.1, y: 0.1 }, { x: 0.25, y: 0.25 }])
  })

  it('点击、按键之前先把还没发的移动发出去，顺序不乱；排着的那一帧取消掉', () => {
    const order: string[] = []
    const ordered = new MoveCoalescer((p) => order.push(`move ${p.x}`), frames, 16)
    ordered.push({ x: 0.5, y: 0.5 })
    ordered.flush()
    order.push('button down')
    expect(order).toEqual(['move 0.5', 'button down'])
    expect(frames.pending).toBe(0)
    frames.run(16)
    expect(order).toEqual(['move 0.5', 'button down']) // 不会再发一次
    ordered.flush() // 没有待发的：什么都不做
    expect(order).toHaveLength(2)
  })

  it('断开、换界面时扔掉还没发的', () => {
    moves.push({ x: 0.9, y: 0.9 })
    expect(moves.hasPending).toBe(true)
    moves.clear()
    expect(moves.hasPending).toBe(false)
    frames.run(16)
    moves.flush()
    expect(sent).toEqual([])
  })
})
