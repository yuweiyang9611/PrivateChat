import type { DesktopState } from './protocol'

/** 只把已经画到画布上的新画面算作看过。每次换对端都重新开始。 */
export class DesktopSeenTracker {
  private epoch: number | null = null
  private sent = false
  private fresh: { timestamp: number; arrival: number } | null = null
  private relayTimestamp: number | null = null

  private readonly acknowledge: (epoch: number) => void

  constructor(acknowledge: (epoch: number) => void) {
    this.acknowledge = acknowledge
  }

  reset(): void {
    this.epoch = null
    this.sent = false
    this.fresh = null
    this.relayTimestamp = null
  }

  desktop(frame: DesktopState, now: number): void {
    if (frame.epoch !== this.epoch) {
      this.reset()
      this.epoch = frame.epoch
    }
    if (!frame.see || !frame.fresh) {
      this.fresh = null
      return
    }
    this.fresh ??= { timestamp: frame.fromTimestamp, arrival: now }
    if (this.relayTimestamp !== null) this.relayPaint(this.relayTimestamp)
  }

  relayPaint(timestamp: number): void {
    this.relayTimestamp = timestamp
    if (this.fresh && ((timestamp - this.fresh.timestamp) >>> 0) < 0x80000000) this.seen()
  }

  fastPaint(received: number, rtt: number): void {
    if (this.fresh && received >= this.fresh.arrival + 300 + Math.max(0, rtt)) this.seen()
  }

  private seen(): void {
    if (this.sent || this.epoch === null) return
    this.sent = true
    this.acknowledge(this.epoch)
  }
}
