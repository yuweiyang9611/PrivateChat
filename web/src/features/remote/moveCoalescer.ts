/**
 * 鼠标移动合并着发：一帧（requestAnimationFrame）最多发一个、两个之间至少隔 minIntervalMs（高刷屏上一秒也不超过 60 个），
 * 只发最新的那个位置。点击、滚轮、按键之前先 {@link flush}，把还没发的移动先发出去：对方电脑上先移到那儿再点，顺序不乱。
 * 弱网上（往对方电脑那个方向丢包）每个包都要排队重传，少发一点就少堵一点。
 */
export interface Point { x: number; y: number }

export interface MoveScheduler {
  request(cb: () => void): number
  cancel(handle: number): void
  now(): number
}

const browserScheduler: MoveScheduler = {
  request: (cb) => requestAnimationFrame(cb),
  cancel: (handle) => cancelAnimationFrame(handle),
  now: () => performance.now(),
}

export class MoveCoalescer {
  private pending: Point | null = null
  private handle = 0
  private lastSentAt = -Infinity
  private readonly send: (p: Point) => void
  private readonly scheduler: MoveScheduler
  private readonly minIntervalMs: number

  constructor(send: (p: Point) => void, scheduler: MoveScheduler = browserScheduler, minIntervalMs = 16) {
    this.send = send
    this.scheduler = scheduler
    this.minIntervalMs = minIntervalMs
  }

  /** 记下最新的位置；还没排上就排到下一帧 */
  push(p: Point): void {
    this.pending = p
    if (!this.handle) this.handle = this.scheduler.request(this.onFrame)
  }

  /** 马上把还没发的那个发出去（没有就什么都不做） */
  flush(): void {
    this.cancelFrame()
    const p = this.pending
    this.pending = null
    if (!p) return
    this.lastSentAt = this.scheduler.now()
    this.send(p)
  }

  /** 扔掉还没发的（断开、换界面） */
  clear(): void {
    this.cancelFrame()
    this.pending = null
  }

  get hasPending(): boolean {
    return this.pending !== null
  }

  private readonly onFrame = (): void => {
    this.handle = 0
    if (!this.pending) return
    // 离上一个还不到 minIntervalMs（高刷屏一帧只有 7 ms）：再等一帧
    if (this.scheduler.now() - this.lastSentAt < this.minIntervalMs) {
      this.handle = this.scheduler.request(this.onFrame)
      return
    }
    this.flush()
  }

  private cancelFrame(): void {
    if (this.handle) this.scheduler.cancel(this.handle)
    this.handle = 0
  }
}
